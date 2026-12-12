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
        private readonly SemaphoreSlim _modelOperations = new SemaphoreSlim(1, 1);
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
                    var contents = File.ReadAllText(file);
                    var manifest = JsonConvert.DeserializeObject<PluginManifest>(contents)
                        ?? throw new InvalidDataException("Empty plugin manifest.");
                    manifest.Directory = directory;
                    manifest.Validate();
                    manifest.Digest = SafePath.Hash(contents + SafePath.FileHash(SafePath.Child(directory, manifest.EntryPoint, true)));
                    if (results.Any(p => p.Id == manifest.Id)) throw new InvalidDataException("Duplicate plugin id: " + manifest.Id);
                    results.Add(manifest);
                }
                catch (Exception ex) { diagnostic?.Invoke(Path.GetFileName(directory) + ": " + ex.Message); }
            }
            return results;
        }
        public bool IsTrusted(PluginManifest plugin)
        {
            lock (_settings.TrustedPlugins)
                return _settings.TrustedPlugins.TryGetValue(plugin.Id, out var digest) && digest == plugin.Digest;
        }

        public void SetTrust(PluginManifest plugin, bool enabled)
        {
            lock (_settings.TrustedPlugins)
            {
                if (enabled) _settings.TrustedPlugins[plugin.Id] = plugin.Digest;
                else _settings.TrustedPlugins.Remove(plugin.Id);
            }
        }

        private static string LicenseKey(PluginManifest plugin, ChartModel model) => plugin.Id + "\n" + model.License;
        public bool HasModelConsent(PluginManifest plugin, ChartModel model)
        {
            lock (_settings.AcceptedModelLicenses)
                return _settings.AcceptedModelLicenses.Contains(LicenseKey(plugin, model));
        }
        public void AcceptModelLicense(PluginManifest plugin, ChartModel model)
        {
            lock (_settings.AcceptedModelLicenses)
                _settings.AcceptedModelLicenses.Add(LicenseKey(plugin, model));
        }

        public async Task<JObject> ManageModels(PluginManifest plugin, string method, ChartModel model,
            Action<string, double> progress, CancellationToken token)
        {
            await _modelOperations.WaitAsync(token);
            try
            {
                var parameters = new JObject
                {
                    ["modelRoot"] = _settings.ModelRoot,
                    ["modelId"] = model?.Id,
                    ["modelRevision"] = model?.Revision,
                    ["licenseAccepted"] = model != null && HasModelConsent(plugin, model),
                };
                if (method == "ensureModel")
                {
                    progress?.Invoke("Checking charting model", 0);
                    var listed = await Invoke(plugin, "listModels", parameters, null, token);
                    if (listed["models"] is JArray models && models.Any(entry =>
                        (string)entry["id"] == model.Id && (string)entry["revision"] == model.Revision && (bool?)entry["installed"] == true))
                        return listed;
                    if ((bool?)parameters["licenseAccepted"] != true)
                        throw new InvalidOperationException("Accept the model license before installing " + model.Label + ".");
                    method = "installModel";
                }
                var result = await Invoke(plugin, method, parameters, progress, token);
                if (method == "installModel" && (bool?)result["installed"] != true)
                    throw new InvalidDataException("The plugin could not confirm model installation.");
                return result;
            }
            finally { _modelOperations.Release(); }
        }

        public async Task<JObject> InvokeGeneration(PluginManifest plugin, JObject parameters,
            Action<string, double> progress, CancellationToken token)
        {
            // A repair or update must not replace files while inference is using them.
            await _modelOperations.WaitAsync(token);
            try { return await Invoke(plugin, "generate", parameters, progress, token); }
            finally { _modelOperations.Release(); }
        }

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
                }, token, method == "generate" ? 7200 : 3600, background: true, limitCpu: method == "generate");
            if (error != null) throw new InvalidOperationException(error);
            return result ?? throw new InvalidDataException("Worker exited without a result.");
        }
    }
}
