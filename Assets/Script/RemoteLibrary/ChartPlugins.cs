using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public sealed class ChartPlugins
    {
        private readonly RemoteLibrarySettings _settings;
        public ChartPlugins(RemoteLibrarySettings settings) { _settings = settings; }
        public IReadOnlyList<PluginManifest> Discover(Action<string> diagnostic = null)
        {
            var results = new List<PluginManifest>();
            Directory.CreateDirectory(_settings.PluginRoot);
            SafePath.RejectLinks(_settings.PluginRoot);
            foreach (var directory in Directory.GetDirectories(_settings.PluginRoot).OrderBy(p => p))
            {
                try
                {
                    var file = SafePath.Child(directory, "plugin.json", true);
                    if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("Manifest is too large.");
                    var manifest = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(file))
                        ?? throw new InvalidDataException("Empty plugin manifest.");
                    manifest.Directory = directory;
                    manifest.Validate();
                    manifest.Digest = SafePath.Hash(File.ReadAllText(file) + SafePath.FileHash(SafePath.Child(directory, manifest.EntryPoint, true)));
                    if (results.Any(p => p.Id == manifest.Id)) throw new InvalidDataException("Duplicate plugin id: " + manifest.Id);
                    results.Add(manifest);
                }
                catch (Exception ex) { diagnostic?.Invoke(Path.GetFileName(directory) + ": " + ex.Message); }
            }
            return results;
        }
        public bool IsTrusted(PluginManifest plugin) => _settings.TrustedPlugins.TryGetValue(plugin.Id, out var digest) && digest == plugin.Digest;

        public async Task<JObject> Invoke(PluginManifest plugin, string method, JObject parameters,
            Action<string, double> progress, CancellationToken token)
        {
            if (!IsTrusted(plugin)) throw new InvalidOperationException("Plugin is disabled. Review and trust its code in plugin management first.");
            // Re-read discovery immediately before launch; an update invalidates consent.
            var current = Discover().SingleOrDefault(p => p.Id == plugin.Id);
            if (current == null || current.Digest != plugin.Digest) throw new InvalidDataException("Plugin changed since discovery.");
            var id = Guid.NewGuid().ToString("N");
            JObject result = null;
            string error = null;
            bool terminal = false;
            var entry = SafePath.Child(plugin.Directory, plugin.EntryPoint, true);
            var executable = entry.EndsWith(".cjs", StringComparison.Ordinal) || entry.EndsWith(".mjs", StringComparison.Ordinal)
                ? _settings.NodePath : entry;
            var args = executable == entry ? Array.Empty<string>() : new[] { entry };
            await WorkerProcess.Run(executable, args, plugin.Directory,
                new JObject { ["protocolVersion"] = 1, ["id"] = id, ["method"] = method, ["params"] = parameters }.ToString(Formatting.None),
                line =>
                {
                    var message = JObject.Parse(line);
                    if ((string)message["id"] != id || (int?)message["protocolVersion"] != 1)
                        throw new InvalidDataException("Worker response identity/version mismatch.");
                    if (terminal) throw new InvalidDataException("Worker emitted data after terminal response.");
                    switch ((string)message["type"])
                    {
                        case "progress": progress?.Invoke((string)message["stage"] ?? "generation", Math.Max(0, Math.Min(1, (double?)message["fraction"] ?? 0))); break;
                        case "result": result = message["result"] as JObject ?? throw new InvalidDataException("Invalid result."); terminal = true; break;
                        case "error": error = (string)message["message"] ?? "Plugin failed."; terminal = true; break;
                        default: throw new InvalidDataException("Unknown worker response type.");
                    }
                }, token, method == "generate" ? 7200 : 3600);
            if (error != null) throw new InvalidOperationException(error);
            return result ?? throw new InvalidDataException("Worker exited without a result.");
        }
    }
}
