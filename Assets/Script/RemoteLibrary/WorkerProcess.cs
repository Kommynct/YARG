using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

namespace YARG.RemoteLibrary
{
    // 0 = menu/unrestricted, 1 = protect gameplay, 2 = moderate, 3 = healthy headroom.
    // Main-thread sampling is allocation-free; worker threads only read the published level.
    internal sealed class GameplayCpuBudget
    {
        private int _level, _healthy;
        private double _elapsed;
        private int _frames, _late;
        internal int Level => Volatile.Read(ref _level);

        internal void SetGameplay(bool active)
        {
            _elapsed = 0;
            _frames = _late = _healthy = 0;
            Volatile.Write(ref _level, active ? 1 : 0);
        }

        internal void Observe(double seconds)
        {
            if (Level == 0 || seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return;
            _elapsed += seconds;
            _frames++;
            if (seconds > 0.018) _late++;
            if (_elapsed < 0.5) return;
            // Hysteresis: tighten on one poor window, relax only after four good windows.
            bool slow = _elapsed / _frames > 1.0 / 60 + 0.0002 || _late * 10 > _frames;
            if (slow)
            {
                Volatile.Write(ref _level, Math.Max(1, Level - 1));
                _healthy = 0;
            }
            else if (++_healthy >= 4)
            {
                Volatile.Write(ref _level, Math.Min(3, Level + 1));
                _healthy = 0;
            }
            _elapsed = 0;
            _frames = _late = 0;
        }

        internal static int[] Allocate(int[][] cores, int level, bool media)
        {
            int n = cores.Length;
            if (n == 0) return Array.Empty<int>();
            int reserve = n == 1 ? 0 : Math.Max(1, n / 4);
            int chart = n - reserve;
            if (level == 0)
                return (media && reserve > 0 ? cores.Take(reserve) : cores.Skip(media ? 0 : reserve)).SelectMany(c => c).ToArray();
            int count = Math.Min(chart, level == 1 ? 1 : level == 2 ? 2 : Math.Max(2, n / 4));
            // Reserve physical cores, not independent SMT siblings. At minimum budget
            // both classes share one core rather than competing with the game on two.
            if (media)
                return cores[level == 1 || n <= count ? n - 1 : n - count - 1];
            return cores.Skip(n - count).SelectMany(c => c).ToArray();
        }
    }

    /// <summary>Crash boundary, not a privilege sandbox. Only run explicitly trusted executables.</summary>
    public static class WorkerProcess
    {
        private const int PipeBufferSize = 8192;
        internal static readonly GameplayCpuBudget FrameBudget = new GameplayCpuBudget();
        private static readonly Lazy<int[][]> LinuxCores = new Lazy<int[][]>(ReadLinuxCores);

        public static async Task<string> Run(string executable, IEnumerable<string> arguments, string directory,
            string input, Action<string> onLine, CancellationToken token, int timeoutSeconds = 7200,
            IDictionary<string, string> environment = null, bool background = false, bool limitCpu = false,
            Action<string> onErrorLine = null, bool mediaWorker = false, Action<byte[], int> onAudioFrames = null,
            int audioFrameSize = 0, Func<Stream, CancellationToken, Task<string>> readOutput = null)
        {
            if (onAudioFrames != null && (audioFrameSize <= 0 || audioFrameSize > PipeBufferSize))
                throw new ArgumentOutOfRangeException(nameof(audioFrameSize));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var argumentList = arguments.ToArray();
            executable = ResolveExecutable(executable);
            int initialBudget = FrameBudget.Level;
            bool adaptiveAffinity = false;
            if (background && RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (limitCpu && FindHostTool("taskset") is { } taskset &&
                    GetBackgroundCpus(mediaWorker, initialBudget) is { } cpus)
                {
                    adaptiveAffinity = true;
                    argumentList = new[] { "--cpu-list", string.Join(",", cpus), executable }.Concat(argumentList).ToArray();
                    executable = taskset;
                }
                if (FindHostTool("nice") is { } nice)
                {
                    argumentList = new[] { "-n", "12", executable }.Concat(argumentList).ToArray();
                    executable = nice;
                }
                if (FindHostTool("ionice") is { } ionice)
                {
                    argumentList = new[] { "-t", "-c", "3", executable }.Concat(argumentList).ToArray();
                    executable = ionice;
                }
            }
            string setsid = FindLinuxSetsid();
            bool processGroup = setsid != null;
            if (processGroup)
            {
                argumentList = new[] { "--wait", executable }.Concat(argumentList).ToArray();
                executable = setsid;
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
            // AppImage's bundled libraries are incompatible with some host runtimes.
            // The bundled FFmpeg launcher adds its codec library path when invoked.
            RestoreHostEnvironment(info, "LD_LIBRARY_PATH", "YARG_APPIMAGE_HOST_LIBRARY_PATH");
            RestoreHostEnvironment(info, "LD_PRELOAD", "YARG_APPIMAGE_HOST_PRELOAD");
            // Do not propagate common authentication secrets to third-party workers.
            foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN", "OPENAI_API_KEY", "YOUTUBE_COOKIE", "HTTP_COOKIE" })
                info.EnvironmentVariables.Remove(name);
            if (environment != null) foreach (var entry in environment) info.EnvironmentVariables[entry.Key] = entry.Value;
            using var process = new Process { StartInfo = info };
            deadline.Token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException("Could not start worker.");
            if (background && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            using var registration = deadline.Token.Register(() => Kill(process, processGroup));
            using var affinityCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var affinity = adaptiveAffinity && processGroup
                ? Task.Run(() => AdaptAffinity(process, mediaWorker, initialBudget, affinityCancellation.Token))
                : Task.CompletedTask;
            var stderr = ReadLines(process.StandardError, onErrorLine, deadline.Token);
            var stdout = readOutput != null
                ? readOutput(process.StandardOutput.BaseStream, deadline.Token)
                : onAudioFrames == null
                ? ReadLines(process.StandardOutput, onLine, deadline.Token)
                : ReadAudioFrames(process.StandardOutput.BaseStream, audioFrameSize, onAudioFrames, deadline.Token);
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
            finally
            {
                affinityCancellation.Cancel();
                await affinity;
            }
        }

        internal static void RestoreHostEnvironment(ProcessStartInfo info, string name, string savedName)
        {
            var saved = Environment.GetEnvironmentVariable(savedName);
            if (saved == null) return;
            if (saved.Length == 0) info.EnvironmentVariables.Remove(name);
            else info.EnvironmentVariables[name] = saved;
        }

        private static async Task<string> ReadAudioFrames(Stream stream, int frameSize, Action<byte[], int> onFrames,
            CancellationToken token)
        {
            var buffer = new byte[PipeBufferSize];
            int remaining = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, remaining, buffer.Length - remaining, token)) != 0)
            {
                token.ThrowIfCancellationRequested();
                int available = remaining + read;
                int aligned = available - available % frameSize;
                if (aligned > 0) onFrames(buffer, aligned);
                remaining = available - aligned;
                if (remaining > 0) Buffer.BlockCopy(buffer, aligned, buffer, 0, remaining);
            }
            if (remaining != 0) throw new InvalidDataException("The preview ended with an incomplete audio frame.");
            return "";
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
                int start = 0;
                while (start < count)
                {
                    int newline = Array.IndexOf(buffer, '\n', start, count - start);
                    int end = newline < 0 ? count : newline;
                    int length = end - start;
                    if (line.Length + length > 1024 * 1024)
                        throw new InvalidDataException("Worker message exceeded 1 MiB.");
                    line.Append(buffer, start, length);
                    if (newline < 0) break;

                    while (line.Length > 0 && line[line.Length - 1] == '\r')
                        line.Length--;
                    var text = line.ToString();
                    onLine?.Invoke(text);
                    tail.AppendLine(text);
                    if (tail.Length > 32768) tail.Remove(0, tail.Length - 16384);
                    line.Clear();
                    start = newline + 1;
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
                if (processGroup) KillLinuxProcessGroup(-process.Id, 9);
                // Available in modern .NET; Unity/Mono may only expose Kill(). Worker must terminate its children too.
                var treeKill = typeof(Process).GetMethod("Kill", new[] { typeof(bool) });
                if (treeKill != null) treeKill.Invoke(process, new object[] { true });
                else process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.Reflection.TargetInvocationException) { }
        }
        [DllImport("libc.so.6", EntryPoint = "kill")]
        private static extern int KillLinuxProcessGroup(int groupId, int signal);

        private static string FindLinuxSetsid()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;
            return FindHostTool("setsid");
        }

        private static string FindHostTool(string name)
        {
            var standard = "/usr/bin/" + name;
            if (File.Exists(standard)) return standard;
            try { return ResolveExecutable(name); }
            catch (FileNotFoundException) { return null; }
        }

        private static int[] ParseCpuList(string value) => value.Trim().Split(',').SelectMany(part =>
        {
            var bounds = part.Split('-');
            var first = int.Parse(bounds[0]);
            var last = int.Parse(bounds[bounds.Length - 1]);
            return Enumerable.Range(first, last - first + 1);
        }).ToArray();

        private static int[][] ReadLinuxCores()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return Array.Empty<int[]>();
            try
            {
                const string field = "Cpus_allowed_list:";
                var line = File.ReadLines("/proc/self/status").FirstOrDefault(value => value.StartsWith(field, StringComparison.Ordinal));
                if (line == null) return Array.Empty<int[]>();
                var allowed = ParseCpuList(line.Substring(field.Length));
                var available = new HashSet<int>(allowed);
                var cores = new List<int[]>();
                foreach (int cpu in allowed)
                {
                    if (!available.Contains(cpu)) continue;
                    int[] siblings;
                    try
                    {
                        siblings = ParseCpuList(File.ReadAllText("/sys/devices/system/cpu/cpu" + cpu + "/topology/thread_siblings_list"))
                            .Where(available.Contains).ToArray();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                    { siblings = new[] { cpu }; }
                    if (siblings.Length == 0) siblings = new[] { cpu };
                    foreach (int sibling in siblings) available.Remove(sibling);
                    cores.Add(siblings);
                }
                return cores.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
            { return Array.Empty<int[]>(); }
        }

        private static int[] GetBackgroundCpus(bool mediaWorker, int level)
        {
            var cpus = GameplayCpuBudget.Allocate(LinuxCores.Value, level, mediaWorker);
            return cpus.Length == 0 ? null : cpus;
        }

        [DllImport("libc.so.6", EntryPoint = "getpgid")]
        private static extern int GetProcessGroup(int pid);
        [DllImport("libc.so.6", EntryPoint = "sched_setaffinity")]
        private static extern int SetAffinity(int tid, UIntPtr size, byte[] mask);

        private static async Task AdaptAffinity(Process process, bool mediaWorker, int initial, CancellationToken token)
        {
            // A process started by setsid owns a dedicated process group. Never modify
            // the game process or an unrelated group; newly created threads inherit the mask.
            int current = initial;
            int refresh = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(250, token);
                    if (process.HasExited) return;
                    int level = FrameBudget.Level;
                    bool changed = level != current;
                    if (!changed && (level == 0 || ++refresh < 8)) continue;
                    refresh = 0;
                    int group = process.Id;
                    if (GetProcessGroup(group) != group) continue;
                    var cpus = GetBackgroundCpus(mediaWorker, level);
                    if (cpus == null) return;
                    int length = Math.Max(128, ((cpus.Max() / 8 + IntPtr.Size) / IntPtr.Size) * IntPtr.Size);
                    var mask = new byte[length];
                    foreach (int cpu in cpus) mask[cpu / 8] |= (byte)(1 << (cpu % 8));
                    foreach (var directory in Directory.EnumerateDirectories("/proc"))
                    {
                        if (token.IsCancellationRequested || process.HasExited) return;
                        if (!int.TryParse(Path.GetFileName(directory), out int pid) || GetProcessGroup(pid) != group) continue;
                        try
                        {
                            foreach (var task in Directory.EnumerateDirectories(Path.Combine(directory, "task")))
                            {
                                if (int.TryParse(Path.GetFileName(task), out int tid) && GetProcessGroup(tid) == group)
                                    SetAffinity(tid, (UIntPtr)mask.Length, mask);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    current = level;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                EntryPointNotFoundException or DllNotFoundException) { }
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
