using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

namespace YARG.RemoteLibrary
{
    /// <summary>Crash boundary, not a privilege sandbox. Only run explicitly trusted executables.</summary>
    public static class WorkerProcess
    {
        public static async Task<string> Run(string executable, IEnumerable<string> arguments, string directory,
            string input, Action<string> onLine, CancellationToken token, int timeoutSeconds = 7200,
            IDictionary<string, string> environment = null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var argumentList = arguments.ToArray();
            bool processGroup = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux)
                && File.Exists("/usr/bin/setsid");
            if (processGroup)
            {
                argumentList = new[] { "--wait", executable }.Concat(argumentList).ToArray();
                executable = "/usr/bin/setsid";
            }
            var info = new ProcessStartInfo(executable)
            {
                Arguments = string.Join(" ", argumentList.Select(Quote)),
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // Do not propagate common authentication secrets to third-party workers.
            foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN", "OPENAI_API_KEY", "YOUTUBE_COOKIE", "HTTP_COOKIE" })
                info.EnvironmentVariables.Remove(name);
            if (environment != null) foreach (var entry in environment) info.EnvironmentVariables[entry.Key] = entry.Value;
            using var process = new Process { StartInfo = info };
            if (!process.Start()) throw new IOException("Could not start worker.");
            using var registration = deadline.Token.Register(() => Kill(process, processGroup));
            var stderr = ReadLines(process.StandardError, null, deadline.Token);
            var stdout = ReadLines(process.StandardOutput, onLine, deadline.Token);
            _ = stdout.ContinueWith(t => Kill(process, processGroup), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _ = stderr.ContinueWith(t => Kill(process, processGroup), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try
            {
                if (input != null) await process.StandardInput.WriteLineAsync(input);
                process.StandardInput.Close();
                await Task.WhenAll(stdout, stderr);
                await Task.Run(() => process.WaitForExit(), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0) throw new IOException("Worker failed (exit " + process.ExitCode + "): " + stderr.Result);
                return stdout.Result;
            }
            catch
            {
                Kill(process, processGroup);
                if (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                    throw new TimeoutException("Worker exceeded its time limit.");
                token.ThrowIfCancellationRequested();
                throw;
            }
        }

        private static async Task<string> ReadLines(StreamReader reader, Action<string> onLine, CancellationToken token)
        {
            var tail = new StringBuilder();
            var line = new StringBuilder();
            var bytes = new byte[4096];
            var buffer = new char[4096];
            var decoder = Encoding.UTF8.GetDecoder();
            int byteCount;
            while ((byteCount = await reader.BaseStream.ReadAsync(bytes, 0, bytes.Length, token)) != 0)
            {
                int count = decoder.GetChars(bytes, 0, byteCount, buffer, 0);
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        var text = line.ToString().TrimEnd('\r');
                        onLine?.Invoke(text);
                        tail.AppendLine(text);
                        if (tail.Length > 32768) tail.Remove(0, tail.Length - 16384);
                        line.Clear();
                    }
                    else if (line.Length < 1024 * 1024) line.Append(buffer[i]);
                    else throw new InvalidDataException("Worker message exceeded 1 MiB.");
                }
            }
            if (line.Length > 0) { onLine?.Invoke(line.ToString()); tail.Append(line); }
            return tail.ToString();
        }

        private static void Kill(Process process, bool processGroup)
        {
            try
            {
                if (process.HasExited) return;
                if (processGroup)
                {
                    using var killer = Process.Start(new ProcessStartInfo("/bin/kill", "-KILL -- -" + process.Id)
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true });
                    killer?.WaitForExit(1000);
                }
                // Available in modern .NET; Unity/Mono may only expose Kill(). Worker must terminate its children too.
                var treeKill = typeof(Process).GetMethod("Kill", new[] { typeof(bool) });
                if (treeKill != null) treeKill.Invoke(process, new object[] { true });
                else process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.Reflection.TargetInvocationException) { }
        }
        public static string ResolveExecutable(string configured)
        {
            if (string.IsNullOrWhiteSpace(configured)) throw new FileNotFoundException("An executable path is required.");
            if (Path.IsPathRooted(configured) || configured.IndexOf(Path.DirectorySeparatorChar) >= 0 || configured.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            {
                var full = Path.GetFullPath(configured);
                if (File.Exists(full)) return full;
                throw new FileNotFoundException("Configured executable was not found.", full);
            }
            var suffixes = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
                ? new[] { "" }.Concat((Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.COM").Split(';'))
                : new[] { "" };
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                foreach (var suffix in suffixes)
                {
                    var candidate = Path.Combine(directory, configured + suffix);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }
            throw new FileNotFoundException("Executable was not found on PATH. Configure its full path.", configured);
        }

        public static string Quote(string argument)
        {
            if (argument.IndexOf('\0') >= 0 || argument.IndexOf('\n') >= 0 || argument.IndexOf('\r') >= 0)
                throw new ArgumentException("Invalid process argument.");
            // ProcessStartInfo argument escaping, never shell evaluation.
            return "\"" + System.Text.RegularExpressions.Regex.Replace(argument, "(\\\\*)\"", "$1$1\\\"")
                .TrimEnd('\\') + new string('\\', argument.Length - argument.TrimEnd('\\').Length) +
                new string('\\', argument.Length - argument.TrimEnd('\\').Length) + "\"";
        }
    }
}
