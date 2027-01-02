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
        private readonly Dictionary<string, HashSet<CancellationTokenSource>> _activeWorkers = new Dictionary<string, HashSet<CancellationTokenSource>>();
        internal int GraphicsMemoryMB { get; set; }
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
                    if (File.Exists(SafePath.Child(directory, ".bundled-update.json")))
                        throw new InvalidDataException("Bundled adapter update is incomplete. Restart YARG with the matching build to recover it.");
                    var manifest = ReadManifest(directory);
                    if (results.Any(p => p.Id == manifest.Id)) throw new InvalidDataException("Duplicate plugin id: " + manifest.Id);
                    results.Add(manifest);
                }
                catch (Exception ex) { diagnostic?.Invoke(Path.GetFileName(directory) + ": " + ex.Message); }
            }
            return results;
        }
        private static PluginManifest ReadManifest(string directory)
        {
            var file = SafePath.Child(directory, "plugin.json", true);
            if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("Manifest is too large.");
            var contents = File.ReadAllText(file);
            var manifest = JsonConvert.DeserializeObject<PluginManifest>(contents)
                ?? throw new InvalidDataException("Empty plugin manifest.");
            manifest.Directory = directory;
            manifest.Validate();
            manifest.Digest = SafePath.Hash(contents + SafePath.FileHash(SafePath.Child(directory, manifest.EntryPoint, true)));
            return manifest;
        }

        private static readonly string[] AdapterFiles = { "LICENSE", "worker.cjs", "plugin.json" };

        private sealed class BundledUpdate
        {
            public string PreviousVersion;
            public string PreviousDigest;
            public string TargetDigest;
            public Dictionary<string, string> PreviousFiles;
        }

        private static bool KnownBundledPredecessor(PluginManifest bundled, string version, string digest) =>
            version != null && digest != null &&
            System.Version.TryParse(version, out var previous) && previous < System.Version.Parse(bundled.Version) &&
            (bundled.CompatibleRevisions.Any(entry => entry.Version == version && entry.Digest == digest) ||
                // The original official adapter can be upgraded, but its jobs are not declared compatible.
                (version == "0.1.0" && digest == "0ab0d8922671a601e7c52e23beac8fddfe2908b2455aecaf617403ea69f60504") ||
                // Recognize intermediate official performance builds for installation migration only.
                (version == "0.4.0" && new[]
                {
                    "36613d8d99d01ad1d8a8b860de561f39fde4293e1c709b7490316ffb5659e0c0",
                    "46d5b4902568051d5047b87ac38c6260ae7e1c749dabe0bf5180b3dc06a6c7fe",
                    "08a921042e2b80f20f5ee9e3ed891097c4f548b641ffb6dba2b3a014eb97fe08",
                    "04dad3f1682ca2343af0049f2ecddd6c707a757994d6001a180efacff55bcef0"
                }.Contains(digest)));

        private static string AdapterFileHash(string directory, string name)
        {
            var file = SafePath.Child(directory, name);
            if (Directory.Exists(file)) throw new InvalidDataException("Adapter file is a directory: " + name);
            return File.Exists(file) ? SafePath.FileHash(file) : null;
        }

        // Only called before creating the import queue. Never overwrite an unknown/custom adapter.
        // A receipt written before the first replacement permits recovery after a partial update.
        internal string SyncBundledAutochart(string bundledDirectory)
        {
            if (!Directory.Exists(bundledDirectory)) return null;
            var bundled = ReadManifest(bundledDirectory);
            if (bundled.Id != "org.yarg.autochart" || bundled.EntryPoint != "worker.cjs")
                throw new InvalidDataException("Unexpected bundled Autochart identity.");
            var hashes = AdapterFiles.ToDictionary(name => name,
                name => SafePath.FileHash(SafePath.Child(bundledDirectory, name, true)));
            Directory.CreateDirectory(_settings.PluginRoot);
            var destination = SafePath.Child(_settings.PluginRoot, "Autochart");
            if (Path.GetFullPath(bundledDirectory) == destination) return null;
            Directory.CreateDirectory(destination);
            var receipt = SafePath.Child(destination, ".bundled-update.json");
            var existing = AdapterFiles.ToDictionary(name => name, name => AdapterFileHash(destination, name));
            BundledUpdate update;
            if (File.Exists(receipt))
            {
                if (new FileInfo(receipt).Length > 1024 * 1024)
                    throw new InvalidDataException("Autochart update receipt is too large.");
                update = JsonConvert.DeserializeObject<BundledUpdate>(File.ReadAllText(receipt));
                if (update == null || update.TargetDigest != bundled.Digest || update.PreviousFiles == null ||
                    update.PreviousFiles.Count != AdapterFiles.Length ||
                    AdapterFiles.Any(name => !update.PreviousFiles.ContainsKey(name)) ||
                    (update.PreviousDigest == null
                        ? update.PreviousVersion != null || update.PreviousFiles.Values.Any(hash => hash != null)
                        : !KnownBundledPredecessor(bundled, update.PreviousVersion, update.PreviousDigest)) ||
                    AdapterFiles.Any(name => existing[name] != update.PreviousFiles[name] && existing[name] != hashes[name]))
                    throw new InvalidDataException("Interrupted Autochart update does not match the installed and bundled files. No files were replaced.");
            }
            else
            {
                PluginManifest installed = null;
                if (existing["plugin.json"] != null || existing["worker.cjs"] != null)
                {
                    installed = ReadManifest(destination);
                    if (installed.Digest == bundled.Digest) return null;
                    if (installed.Id != bundled.Id || installed.EntryPoint != bundled.EntryPoint)
                        return "Custom Autochart directory preserved; the bundled adapter was not installed.";
                    if (System.Version.Parse(installed.Version) > System.Version.Parse(bundled.Version))
                        return null;
                    if (!KnownBundledPredecessor(bundled, installed.Version, installed.Digest))
                        return "Installed Autochart " + installed.Version + " differs from known bundled releases. Custom adapter preserved.";
                }
                else if (existing["LICENSE"] != null)
                    return "Incomplete custom Autochart directory preserved.";
                update = new BundledUpdate
                {
                    PreviousVersion = installed?.Version,
                    PreviousDigest = installed?.Digest,
                    PreviousFiles = existing,
                    TargetDigest = bundled.Digest
                };
                SafePath.AtomicJson(receipt, update);
            }

            foreach (var name in AdapterFiles)
            {
                if (existing[name] == hashes[name]) continue;
                var target = SafePath.Child(destination, name);
                var temp = SafePath.Child(destination, ".bundled-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.Copy(SafePath.Child(bundledDirectory, name, true), temp);
                    if (SafePath.FileHash(temp) != hashes[name])
                        throw new InvalidDataException("Bundled adapter changed during update.");
                    if (File.Exists(target)) File.Replace(temp, target, null);
                    else File.Move(temp, target);
                }
                finally { File.Delete(temp); }
            }
            if (ReadManifest(destination).Digest != bundled.Digest ||
                AdapterFiles.Any(name => AdapterFileHash(destination, name) != hashes[name]))
                throw new InvalidDataException("Could not verify the updated Autochart adapter.");
            File.Delete(receipt);
            // Trust remains digest-specific; do not transfer consent to new executable code.
            return update.PreviousVersion == null ? null :
                "Autochart updated from " + update.PreviousVersion + " to " + bundled.Version +
                ". Runtime and models retained. Enable the updated adapter in Manage charting plugins.";
        }

        public bool IsDisabled(PluginManifest plugin)
        {
            lock (_settings.TrustedPlugins)
                return _settings.DisabledPlugins.Contains(plugin.Id);
        }

        public bool IsTrusted(PluginManifest plugin)
        {
            lock (_settings.TrustedPlugins)
                return !_settings.DisabledPlugins.Contains(plugin.Id) &&
                    _settings.TrustedPlugins.TryGetValue(plugin.Id, out var digest) && digest == plugin.Digest;
        }

        public void TrustForGeneration(PluginManifest plugin)
        {
            lock (_settings.TrustedPlugins)
            {
                if (IsDisabled(plugin))
                    throw new InvalidOperationException("Plugin is disabled. Enable it in Manage charting plugins.");
                _settings.TrustedPlugins[plugin.Id] = plugin.Digest;
            }
        }

        public void SetTrust(PluginManifest plugin, bool enabled)
        {
            lock (_settings.TrustedPlugins)
            {
                if (enabled)
                {
                    _settings.DisabledPlugins.Remove(plugin.Id);
                    _settings.TrustedPlugins[plugin.Id] = plugin.Digest;
                }
                else
                {
                    _settings.DisabledPlugins.Add(plugin.Id);
                    _settings.TrustedPlugins.Remove(plugin.Id);
                    if (_activeWorkers.TryGetValue(plugin.Id, out var active))
                        foreach (var worker in active.ToArray()) worker.Cancel();
                }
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
            Action<string, double> progress, CancellationToken token, Action onCpuOnly = null)
        {
            if (plugin.Id == "org.yarg.autochart" && GraphicsMemoryMB > 0)
                parameters["graphicsMemoryMB"] = GraphicsMemoryMB;
            // A repair or update must not replace files while inference is using them.
            await _modelOperations.WaitAsync(token);
            try { return await Invoke(plugin, "generate", parameters, progress, token, onCpuOnly); }
            finally { _modelOperations.Release(); }
        }

        public async Task<JObject> Invoke(PluginManifest plugin, string method, JObject parameters,
            Action<string, double> progress, CancellationToken token, Action onCpuOnly = null)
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
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (_settings.TrustedPlugins)
            {
                if (!IsTrusted(plugin)) throw new InvalidOperationException("Plugin is disabled or untrusted.");
                if (!_activeWorkers.TryGetValue(plugin.Id, out var active))
                    _activeWorkers[plugin.Id] = active = new HashSet<CancellationTokenSource>();
                active.Add(cancellation);
            }
            try
            {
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
                            case "progress":
                                if (message["remainingDevice"]?.Type == JTokenType.String && (string)message["remainingDevice"] == "cpu")
                                    onCpuOnly?.Invoke();
                                progress?.Invoke((string)message["stage"] ?? "generation", Math.Max(0, Math.Min(1, (double?)message["fraction"] ?? 0)));
                                break;
                            case "result": result = message["result"] as JObject ?? throw new InvalidDataException("Invalid result."); terminal = true; break;
                            case "error": error = (string)message["message"] ?? "Plugin failed."; terminal = true; break;
                            default: throw new InvalidDataException("Unknown worker response type.");
                        }
                    }, cancellation.Token, method == "generate" ? 7200 : 3600, background: true, limitCpu: method == "generate");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && cancellation.IsCancellationRequested)
            {
                throw new InvalidOperationException("Plugin was disabled during execution.");
            }
            finally
            {
                lock (_settings.TrustedPlugins)
                {
                    var active = _activeWorkers[plugin.Id];
                    active.Remove(cancellation);
                    if (active.Count == 0) _activeWorkers.Remove(plugin.Id);
                }
            }
            if (cancellation.IsCancellationRequested && !token.IsCancellationRequested)
                throw new InvalidOperationException("Plugin was disabled during execution.");
            if (error != null) throw new InvalidOperationException(error);
            return result ?? throw new InvalidDataException("Worker exited without a result.");
        }
    }
}
