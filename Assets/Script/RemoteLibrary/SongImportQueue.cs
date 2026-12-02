using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public enum ImportStage { Queued, Metadata, Acquisition, Preparation, Generation, Packaging, Registration, Completed, Failed, Cancelled, Interrupted }
    public sealed class ImportJob
    {
        public string Id = Guid.NewGuid().ToString("N");
        public RemoteTrack Track;
        public GenerationOptions Options;
        public string PluginVersion;
        public string ModelRevision;
        public string Fingerprint;
        public ImportStage Stage;
        public double Progress;
        public string Detail = "";
        public string Error = "";
        public string SongDirectory;
        public Dictionary<string, string> Files;
    }

    public static class ChartValidation
    {
        public static void Validate(string file, GenerationOptions options)
        {
            if (new FileInfo(file).Length > 32 * 1024 * 1024) throw new InvalidDataException("Chart exceeds 32 MiB.");
            var chart = File.ReadAllText(file);
            if (!Regex.IsMatch(chart, @"\[Song\]\s*\{[^}]*\bResolution\s*=\s*[1-9]\d*", RegexOptions.Singleline) ||
                !Regex.IsMatch(chart, @"\[SyncTrack\]\s*\{[^}]*\b0\s*=\s*B\s+[1-9]\d*", RegexOptions.Singleline))
                throw new InvalidDataException("Chart is missing resolution or starting tempo.");
            foreach (var instrument in options.Instruments)
            {
                var suffix = instrument switch
                {
                    "five-fret-guitar" => "Single", "five-fret-bass" => "DoubleBass",
                    "five-fret-rhythm" => "DoubleRhythm", "drums" => "Drums",
                    _ => throw new InvalidDataException("Unknown chart instrument: " + instrument)
                };
                foreach (var difficulty in options.Difficulties)
                {
                    if (!new[] { "easy", "medium", "hard", "expert" }.Contains(difficulty)) throw new InvalidDataException("Invalid difficulty.");
                    var section = char.ToUpperInvariant(difficulty[0]) + difficulty.Substring(1) + suffix;
                    var match = Regex.Match(chart, @"\[" + section + @"\]\s*\{(?<notes>[^}]*)\}", RegexOptions.Singleline);
                    if (!match.Success || !Regex.IsMatch(match.Groups["notes"].Value, @"(?m)^\s*\d+\s*=\s*N\s+[0-7]\s+\d+\s*$"))
                        throw new InvalidDataException("Chart contains no playable notes for " + section);
                    foreach (var line in match.Groups["notes"].Value.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                        if (!Regex.IsMatch(line, @"^\d+\s*=\s*(N\s+[0-7]\s+\d+|S\s+\d+\s+\d+|E\s+\""[^\""\r\n]*\""|E\s+\S+)\s*$"))
                            throw new InvalidDataException("Malformed chart event: " + line);
                }
            }
            // Do not let a worker redirect the song's audio at an external file.
            if (Regex.IsMatch(chart, @"(?im)^\s*(MusicStream|GuitarStream|BassStream|RhythmStream|DrumStream)\s*=\s*\""(?!song\.ogg\""|\"")[^\""\r\n]+"))
                throw new InvalidDataException("Chart refers to audio outside the packaged song.");
        }
    }

    /// <summary>Single bounded inference worker; metadata search runs independently. Events are delivered on worker threads.</summary>
    public sealed class SongImportQueue
    {
        private readonly RemoteLibrarySettings _settings;
        private readonly ChartPlugins _plugins;
        private readonly IMediaAcquisition _acquisition;
        private readonly MediaPreparation _preparation;
        private readonly Action<string, GenerationOptions> _validateChart;
        private readonly object _gate = new object();
        private readonly List<ImportJob> _jobs = new List<ImportJob>();
        private readonly Dictionary<string, CancellationTokenSource> _cancellations = new Dictionary<string, CancellationTokenSource>();
        private bool _running;
        private const int Capacity = 32;
        public event Action Changed;
        public Task Recovery { get; }
        public string SongsRoot { get; private set; }
        private const string PendingChart = "chart.pending";
        private string JobsRoot => Path.Combine(_settings.StorageRoot, "Jobs");
        public SongImportQueue(RemoteLibrarySettings settings, ChartPlugins plugins, IMediaAcquisition acquisition,
            Action<string, GenerationOptions> validateChart = null)
        {
            _settings = settings; _plugins = plugins; _acquisition = acquisition;
            _preparation = new MediaPreparation(settings); _validateChart = validateChart;
            Directory.CreateDirectory(settings.StorageRoot);
            SafePath.RejectLinks(settings.StorageRoot);
            Directory.CreateDirectory(JobsRoot);
            SafePath.RejectLinks(JobsRoot);
            SetSharedSongFolder(settings.SharedSongFolder);
            Recovery = Directory.EnumerateFiles(JobsRoot, "*.json").Any() ? Task.Run(Recover) : Task.CompletedTask;
            _ = Recovery.ContinueWith(task => Changed?.Invoke(), TaskScheduler.Default);
        }
        public void SetSharedSongFolder(string folder)
        {
            // Capture this path separately for each job, so changing it only affects new imports.
            var songs = string.IsNullOrWhiteSpace(folder)
                ? SafePath.Child(_settings.StorageRoot, "Songs")
                : SafePath.Child(folder, Path.Combine("RemoteSongs", "Songs"));
            Directory.CreateDirectory(songs);
            lock (_gate)
            {
                _settings.SharedSongFolder = folder;
                SongsRoot = songs;
            }
        }

        public ImportJob[] Snapshot()
        {
            lock (_gate) return JsonConvert.DeserializeObject<ImportJob[]>(JsonConvert.SerializeObject(_jobs));
        }
        public static string Fingerprint(RemoteTrack track, GenerationOptions options, PluginManifest plugin, ChartModel model) =>
            SafePath.Hash(track.Identity + "\n" + plugin.Id + "\n" + plugin.Version + "\n" + plugin.Digest + "\n" + model.Id + "\n" + model.Revision + "\n" + JsonConvert.SerializeObject(options));
        public ImportJob Enqueue(RemoteTrack track)
        {
            track.Validate();
            if (!Recovery.IsCompleted) throw new InvalidOperationException("Cached imports are being verified. Wait for recovery to finish.");
            var plugin = _plugins.Discover().SingleOrDefault(p => p.Id == _settings.Generation.PluginId)
                ?? throw new InvalidOperationException("Selected chart plugin is not installed.");
            if (!_plugins.IsTrusted(plugin)) throw new InvalidOperationException("Selected chart plugin has not been trusted.");
            var model = plugin.Models.SingleOrDefault(m => m.Id == _settings.Generation.ModelId)
                ?? throw new InvalidOperationException("Selected model is unavailable.");
            var options = JsonConvert.DeserializeObject<GenerationOptions>(JsonConvert.SerializeObject(_settings.Generation));
            if (options.Instruments.Length == 0 || options.Difficulties.Length == 0 ||
                options.Instruments.Any(i => !model.Instruments.Contains(i)) || options.Difficulties.Any(d => !model.Difficulties.Contains(d)) ||
                !model.InputFormats.Contains("audio/ogg")) throw new InvalidOperationException("Model does not support the requested chart.");
            var fingerprint = Fingerprint(track, options, plugin, model);
            lock (_gate)
            {
                var existing = _jobs.LastOrDefault(j => j.Track.Identity == track.Identity);
                if (existing != null)
                {
                    if (existing.Fingerprint == fingerprint) return existing;
                    throw new InvalidOperationException("This video already has an import with different chart settings. Remove its managed import before regenerating.");
                }
                if (_jobs.Count(j => j.Stage == ImportStage.Queued || IsActive(j.Stage)) >= Capacity)
                    throw new InvalidOperationException("Import queue is full (32 jobs).");
                var job = new ImportJob { Track = track, Options = options, Fingerprint = fingerprint,
                    PluginVersion = plugin.Version, ModelRevision = model.Revision, Stage = ImportStage.Queued };
                job.SongDirectory = SafePath.Child(SongsRoot, SafePath.Hash(track.Identity));
                _jobs.Add(job); Save(job);
                if (!_running) { _running = true; _ = Task.Run(ProcessQueue); }
                Changed?.Invoke(); return job;
            }
        }
        public void Cancel(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (_cancellations.TryGetValue(id, out var cancellation)) cancellation.Cancel();
                else if (job.Stage == ImportStage.Queued) { job.Stage = ImportStage.Cancelled; Save(job); }
            }
            Changed?.Invoke();
        }
        public void Retry(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage != ImportStage.Failed && job.Stage != ImportStage.Cancelled && job.Stage != ImportStage.Interrupted) return;
                if (_jobs.Count(j => j.Stage == ImportStage.Queued || IsActive(j.Stage)) >= Capacity) throw new InvalidOperationException("Import queue is full.");
                job.Stage = ImportStage.Queued; job.Error = ""; Save(job);
                if (!_running) { _running = true; _ = Task.Run(ProcessQueue); }
            }
            Changed?.Invoke();
        }
        public void MarkRegistered(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage != ImportStage.Registration) return;
                job.Stage = ImportStage.Completed; Save(job);
            }
            Changed?.Invoke();
        }
        public void MarkRegistrationFailed(string id, string message)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage != ImportStage.Registration) return;
                job.Error = message; job.Stage = ImportStage.Failed; Save(job);
            }
            Changed?.Invoke();
        }
        public void Remove(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (IsActive(job.Stage) || job.Stage == ImportStage.Queued) throw new InvalidOperationException("Cancel the import before removal.");
                var target = SongTarget(job);
                if (Directory.Exists(target))
                {
                    var marker = SafePath.Child(target, "metadata.json", true);
                    var metadata = JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(marker));
                    if (metadata?.Id != job.Id || metadata.Track?.Identity != job.Track.Identity)
                        throw new InvalidDataException("Refusing to remove an unowned song folder.");
                    RejectTreeLinks(target); Directory.Delete(target, true);
                }
                var workspace = SafePath.Child(JobsRoot, job.Id);
                if (Directory.Exists(workspace)) { RejectTreeLinks(workspace); Directory.Delete(workspace, true); }
                RemoveIncoming(SafePath.Child(Path.GetDirectoryName(target), ".incoming-" + job.Id), job);
                File.Delete(SafePath.Child(JobsRoot, job.Id + ".json"));
                _jobs.Remove(job);
            }
            Changed?.Invoke();
        }
        private async Task ProcessQueue()
        {
            while (true)
            {
                ImportJob job; CancellationTokenSource cancel;
                lock (_gate)
                {
                    job = _jobs.FirstOrDefault(j => j.Stage == ImportStage.Queued);
                    if (job == null) { _running = false; return; }
                    cancel = new CancellationTokenSource(); _cancellations[job.Id] = cancel;
                    job.Stage = ImportStage.Metadata; Save(job);
                }
                try { await Process(job, cancel.Token); }
                catch (OperationCanceledException) { Transition(job, ImportStage.Cancelled); }
                catch (Exception ex) { lock (_gate) job.Error = ex.Message; Transition(job, ImportStage.Failed); }
                finally { lock (_gate) _cancellations.Remove(job.Id); cancel.Dispose(); Changed?.Invoke(); }
            }
        }
        private async Task Process(ImportJob job, CancellationToken token)
        {
            job.Track.Validate();
            var plugin = _plugins.Discover().Single(p => p.Id == job.Options.PluginId);
            var model = plugin.Models.Single(m => m.Id == job.Options.ModelId);
            if (Fingerprint(job.Track, job.Options, plugin, model) != job.Fingerprint)
                throw new InvalidOperationException("Plugin/model/settings changed; enqueue a new import.");
            var target = SongTarget(job);
            if (Directory.Exists(target))
            {
                FinishSharedPublication(target, job);
                VerifyCompleted(target, job.Fingerprint);
                job.SongDirectory = target; Transition(job, ImportStage.Registration); return;
            }
            var workspace = SafePath.Child(JobsRoot, job.Id);
            Directory.CreateDirectory(workspace); SafePath.RejectLinks(workspace);
            var package = SafePath.Child(workspace, "package");
            if (Directory.Exists(package)) { RejectTreeLinks(package); Directory.Delete(package, true); }
            Directory.CreateDirectory(package);
            Transition(job, ImportStage.Acquisition);
            var video = await _acquisition.Acquire(job.Track, workspace, (s, p) => Report(job, p), token);
            Transition(job, ImportStage.Preparation);
            var media = await _preparation.Prepare(video, package, token, (s, p) => Report(job, p, s));
            Transition(job, ImportStage.Generation);
            var result = await _plugins.Invoke(plugin, "generate", new JObject
            {
                ["audioPath"] = Path.Combine(package, "song.ogg"), ["outputDirectory"] = package,
                ["modelRoot"] = _settings.ModelRoot, ["modelId"] = model.Id,
                ["modelRevision"] = model.Revision, ["ffmpegPath"] = _settings.FfmpegPath, ["options"] = JObject.FromObject(job.Options), ["track"] = JObject.FromObject(job.Track)
            }, (s, p) => Report(job, p, s), token);
            var chart = SafePath.Child(package, (string)result["chartPath"] ?? "", true);
            ChartValidation.Validate(chart, job.Options); _validateChart?.Invoke(chart, job.Options);
            if (Path.GetFileName(chart) != "notes.chart") File.Copy(chart, SafePath.Child(package, "notes.chart"), true);
            Transition(job, ImportStage.Packaging);
            token.ThrowIfCancellationRequested();
            File.WriteAllText(SafePath.Child(package, "song.ini"),
                "[song]\nname = " + Ini(job.Track.Title) + "\nartist = " + Ini(string.IsNullOrWhiteSpace(job.Track.Artist) ? "Unknown Artist" : job.Track.Artist) + "\nalbum = " + Ini(job.Track.Album) +
                "\ncharter = Generated by " + Ini(plugin.Id) + "\nsource = yarg_remote\nsong_length = " + (long)(media.DurationSeconds * 1000) +
                "\nvideo = video.webm\nvideo_start_time = " + media.VideoStartMilliseconds + "\nvideo_end_time = " + media.VideoEndMilliseconds + "\nvideo_loop = false\n");
            job.Files = new[] { "song.ini", "notes.chart", "song.ogg", "video.webm", "album.jpg" }
                .ToDictionary(name => name, name => SafePath.FileHash(SafePath.Child(package, name, true)));
            job.SongDirectory = target;
            SafePath.AtomicJson(SafePath.Child(package, "metadata.json"), job);
            VerifyCompleted(package, job.Fingerprint);
            token.ThrowIfCancellationRequested();
            if (Path.GetDirectoryName(target) == Path.GetFullPath(Path.Combine(_settings.StorageRoot, "Songs")))
                Directory.Move(package, target);
            else
                PublishSharedPackage(package, target, job, token);
            try { RejectTreeLinks(workspace); Directory.Delete(workspace, true); }
            catch (IOException) { /* Retain removable scratch if a tool still holds a handle. */ }
            Transition(job, ImportStage.Registration);
        }
        private string SongTarget(ImportJob job)
        {
            var name = SafePath.Hash(job.Track.Identity);
            var legacy = SafePath.Child(Path.Combine(_settings.StorageRoot, "Songs"), name);
            if (string.IsNullOrEmpty(job.SongDirectory) || job.SongDirectory == legacy) return legacy;
            var current = SafePath.Child(SongsRoot, name);
            if (job.SongDirectory == current) return current;

            // Recovered destinations are limited to the exact managed hierarchy and require
            // a matching journal marker before an existing directory can be touched.
            var songs = Path.GetDirectoryName(job.SongDirectory);
            var managed = Path.GetDirectoryName(songs);
            if (Path.GetFileName(songs) != "Songs" || Path.GetFileName(managed) != "RemoteSongs" ||
                job.SongDirectory != SafePath.Child(Path.GetDirectoryName(managed), Path.Combine("RemoteSongs", "Songs", name)))
                throw new InvalidDataException("Invalid managed export path in import journal.");
            if (Directory.Exists(job.SongDirectory))
            {
                var marker = ReadMarker(job.SongDirectory);
                if (marker?.Id != job.Id || marker.Track?.Identity != job.Track.Identity)
                    throw new InvalidDataException("Export directory belongs to a different import.");
            }
            return job.SongDirectory;
        }

        private static ImportJob ReadMarker(string directory) =>
            JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(SafePath.Child(directory, "metadata.json", true)));

        private static void PublishSharedPackage(string package, string target, ImportJob job, CancellationToken token)
        {
            // All data is prepared privately. The destination may be on another filesystem.
            // A pending chart filename keeps the transfer invisible as a song to scanners.
            var incoming = SafePath.Child(Path.GetDirectoryName(target), ".incoming-" + job.Id);
            RemoveIncoming(incoming, job);
            Directory.CreateDirectory(incoming);
            try
            {
                File.Copy(SafePath.Child(package, "metadata.json", true), SafePath.Child(incoming, "metadata.json"));
                foreach (var name in job.Files.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    File.Copy(SafePath.Child(package, name, true),
                        SafePath.Child(incoming, name == "notes.chart" ? PendingChart : name));
                }
                token.ThrowIfCancellationRequested();
                Directory.Move(incoming, target);
                FinishSharedPublication(target, job);
            }
            finally
            {
                RemoveIncoming(incoming, job);
            }
        }

        private static void RemoveIncoming(string incoming, ImportJob job)
        {
            if (!Directory.Exists(incoming)) return;
            if (!Directory.EnumerateFileSystemEntries(incoming).Any())
            {
                Directory.Delete(incoming);
                return;
            }

            var marker = ReadMarker(incoming);
            if (marker?.Id != job.Id || marker.Track?.Identity != job.Track.Identity)
                throw new InvalidDataException("Refusing to remove an unowned incoming export.");
            RejectTreeLinks(incoming);
            Directory.Delete(incoming, true);
        }

        private static void FinishSharedPublication(string target, ImportJob job)
        {
            var chart = SafePath.Child(target, "notes.chart");
            var pending = SafePath.Child(target, PendingChart);
            if (File.Exists(chart) || !File.Exists(pending)) return;
            var marker = ReadMarker(target);
            if (marker?.Id != job.Id || marker.Track?.Identity != job.Track.Identity)
                throw new InvalidDataException("Pending export belongs to a different import.");
            VerifyCompleted(target, job.Fingerprint, PendingChart);
            File.Move(pending, chart);
        }

        public static void VerifyCompleted(string folder, string fingerprint) =>
            VerifyCompleted(folder, fingerprint, "notes.chart");

        private static void VerifyCompleted(string folder, string fingerprint, string chartName)
        {
            var metadata = ReadMarker(folder);
            if (metadata == null || metadata.Fingerprint != fingerprint || metadata.Files == null || metadata.Files.Count != 5)
                throw new InvalidDataException("Cached song fingerprint/manifest is invalid.");
            foreach (var name in new[] { "song.ini", "notes.chart", "song.ogg", "video.webm", "album.jpg" })
                if (!metadata.Files.TryGetValue(name, out var hash) || SafePath.FileHash(SafePath.Child(folder, name == "notes.chart" ? chartName : name, true)) != hash)
                    throw new InvalidDataException("Cached song is incomplete or modified: " + name);
            ChartValidation.Validate(SafePath.Child(folder, chartName, true), metadata.Options);
        }
        private void Recover()
        {
            var recovered = new List<ImportJob>();
            foreach (var file in Directory.GetFiles(JobsRoot, "*.json"))
            {
                try
                {
                    SafePath.RejectLinks(file);
                    var job = JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(file));
                    if (job == null || !Regex.IsMatch(job.Id ?? "", "^[a-f0-9]{32}$") || Path.GetFileName(file) != job.Id + ".json") continue;
                    job.Track.Validate();
                    if (recovered.Any(j => j.Track.Identity == job.Track.Identity)) continue;
                    var target = SongTarget(job);
                    if (Directory.Exists(target))
                    {
                        FinishSharedPublication(target, job);
                        VerifyCompleted(target, job.Fingerprint);
                        job.SongDirectory = target; job.Stage = ImportStage.Registration;
                    }
                    else if (IsActive(job.Stage) || job.Stage == ImportStage.Queued || job.Stage == ImportStage.Completed)
                    { job.Stage = ImportStage.Interrupted; job.Error = "Interrupted import: retry to resume download and restart generation."; }
                    recovered.Add(job); Save(job);
                }
                catch (Exception) { /* Corrupt journals are retained for diagnosis, never executed or deleted. */ }
            }
            lock (_gate) _jobs.AddRange(recovered);
            Changed?.Invoke();
        }
        private static bool IsActive(ImportStage stage) => stage >= ImportStage.Metadata && stage <= ImportStage.Registration;
        private long _lastProgressWrite;
        private void Transition(ImportJob job, ImportStage stage)
        {
            lock (_gate) { job.Stage = stage; job.Progress = 0; job.Detail = ""; _lastProgressWrite = 0; Save(job); }
            Changed?.Invoke();
        }
        private void Report(ImportJob job, double value, string detail = "")
        {
            lock (_gate)
            {
                job.Progress = value; job.Detail = detail;
                long now = Stopwatch.GetTimestamp();
                if (now - _lastProgressWrite >= Stopwatch.Frequency * 2)
                {
                    Save(job); _lastProgressWrite = now;
                }
            }
            Changed?.Invoke();
        }
        private void Save(ImportJob job) => SafePath.AtomicJson(SafePath.Child(JobsRoot, job.Id + ".json"), job);
        private static string Ini(string text) => (text ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\0", "");
        private static void RejectTreeLinks(string root)
        {
            SafePath.RejectLinks(root);
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            { SafePath.RejectLinks(path); if (Directory.Exists(path)) RejectTreeLinks(path); }
        }
    }
}
