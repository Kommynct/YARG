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
using YARG.Core;
using YARG.Core.Song;

namespace YARG.RemoteLibrary
{
    public enum ImportStage { Queued, Metadata, Acquisition, Preparation, Generation, Packaging, Registration, Completed, Failed, Cancelled, Interrupted, ModelSetup, WaitingForChart }
    internal enum MissingDifficultyAction { Generate, Refresh, Generating, Retry, Resolve, Busy }

    public sealed class ImportJob
    {
        public string Id = Guid.NewGuid().ToString("N");
        public RemoteTrack Track;
        public GenerationOptions Options;
        public string PluginVersion;
        public string ModelRevision;
        public string ModelLabel;
        public string Fingerprint;
        public ImportStage Stage;
        public double Progress;
        public string Detail = "";
        public string Error = "";
        public string SongDirectory;
        public Dictionary<string, string> Files;
        public GenerationOptions UpdateOptions;
        public bool RegenerateChart;
        public string ChartUpdateId;
        public ChartScoreChange ScoreChange;
        public int VideoMaxHeight;
        public VideoPreparationMode VideoMode;
        public string VideoFile = "video.webm";
        public bool DiscardOnCancel;
        public bool ResumeOnOpen;
        [JsonIgnore] public long LastProgressWrite;
        [JsonIgnore] private double _acquisitionProgress, _preparationProgress, _generationProgress;
        [JsonIgnore] private bool _chartOnlyProgress;

        internal MissingDifficultyAction ActionForMissingDifficulty(string level)
        {
            if (Options?.Difficulties?.Contains(level) == true)
                return MissingDifficultyAction.Refresh;
            if (Stage == ImportStage.Completed) return MissingDifficultyAction.Generate;
            bool failed = Stage is ImportStage.Failed or ImportStage.Cancelled or ImportStage.Interrupted;
            if (UpdateOptions?.Difficulties?.Contains(level) == true)
                return failed ? MissingDifficultyAction.Retry : MissingDifficultyAction.Generating;
            if (failed && UpdateOptions != null) return MissingDifficultyAction.Resolve;
            return MissingDifficultyAction.Busy;
        }

        [JsonIgnore] public bool ShowsProgress => Stage is ImportStage.Queued or ImportStage.Metadata or
            ImportStage.Acquisition or ImportStage.Preparation or ImportStage.WaitingForChart or
            ImportStage.ModelSetup or ImportStage.Generation or ImportStage.Packaging or ImportStage.Registration;

        // Work estimates, not elapsed-time or ETA predictions. Concurrent preparation and inference
        // contribute independently; only successful publication and registration advance the final stages.
        [JsonIgnore] public double OverallProgress => Stage switch
        {
            ImportStage.Completed => 1,
            ImportStage.Registration => 0.98,
            ImportStage.Packaging => 0.94,
            _ => !ShowsProgress ? 0 : _chartOnlyProgress ? 0.94 * _generationProgress :
                0.20 * _acquisitionProgress + 0.25 * _preparationProgress + 0.49 * _generationProgress
        };
        [JsonIgnore] internal bool ReusesMedia => _chartOnlyProgress;
        [JsonIgnore] internal double AcquisitionFraction => _acquisitionProgress;
        [JsonIgnore] internal double PreparationFraction => _preparationProgress;
        [JsonIgnore] internal double ChartFraction => _generationProgress;

        [JsonIgnore] public int OverallPercent => Stage == ImportStage.Completed ? 100 :
            Math.Min(99, (int)Math.Floor(OverallProgress * 100 + 1e-8));

        internal void ResetProgress()
        {
            Progress = _acquisitionProgress = _preparationProgress = _generationProgress = 0;
            _chartOnlyProgress = UpdateOptions != null;
        }

        internal static double BoundedProgress(double value) => double.IsNaN(value) || double.IsInfinity(value)
            ? 0 : Math.Max(0, Math.Min(1, value));

        internal void RecordProgress(ImportStage source, double value)
        {
            value = BoundedProgress(value);
            switch (source)
            {
                case ImportStage.Acquisition: _acquisitionProgress = Math.Max(_acquisitionProgress, value); break;
                case ImportStage.Preparation: _preparationProgress = Math.Max(_preparationProgress, value); break;
                case ImportStage.ModelSetup: _generationProgress = Math.Max(_generationProgress, 0.1 * value); break;
                case ImportStage.Generation: _generationProgress = Math.Max(_generationProgress, value); break;
            }
            if (Stage == source) Progress = Math.Max(Progress, value);
        }

        internal ImportJob Copy()
        {
            var copy = (ImportJob)MemberwiseClone();
            copy.Track = Track?.Copy();
            copy.Options = Options?.Copy();
            copy.UpdateOptions = UpdateOptions?.Copy();
            copy.Files = Files == null ? null : new Dictionary<string, string>(Files, Files.Comparer);
            copy.LastProgressWrite = 0;
            return copy;
        }
    }

    // Adapter 0.5.0 reports both a batch fraction and stage text containing a per-difficulty
    // percentage. Normalize that existing protocol here, without changing the executable,
    // cache identity or trust digest. Other plugins retain their declared numeric fraction.
    internal sealed class GenerationProgress
    {
        private static readonly Regex PercentSuffix = new Regex(@"\s+(\d+(?:\.\d+)?)%\s*$", RegexOptions.Compiled);
        private readonly string[] _difficulties;
        private readonly bool _autochart;
        private readonly bool _separateSetup;
        private double _maximum;

        internal GenerationProgress(PluginManifest plugin, GenerationOptions options)
        {
            _autochart = plugin.Id == "org.yarg.autochart";
            _separateSetup = plugin.CanInstallModelOnDemand && !plugin.SupportsInlineModelSetup;
            _difficulties = options.Difficulties;
        }

        internal (string Detail, double Fraction) Update(string detail, double fraction)
        {
            detail ??= "";
            fraction = ImportJob.BoundedProgress(fraction);
            var suffix = PercentSuffix.Match(detail);
            double part = suffix.Success && double.TryParse(suffix.Groups[1].Value,
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? ImportJob.BoundedProgress(number / 100) : 0;
            if (suffix.Success) detail = detail.Substring(0, suffix.Index);
            if (_autochart)
            {
                int colon = detail.IndexOf(':');
                int index = colon > 0 ? Array.IndexOf(_difficulties, detail.Substring(0, colon)) : -1;
                if (index >= 0)
                {
                    var stage = detail.Substring(colon + 1).TrimStart();
                    var name = stage.Split(' ')[0];
                    bool cached = stage.Contains("[cached]");
                    if (name == "transcription" && suffix.Success)
                        part = Math.Max(part, ImportJob.BoundedProgress(fraction * _difficulties.Length - index));
                    if (cached) part = 1;
                    double within = name switch
                    {
                        "queued" => 0,
                        "audio" => 0.03 * part,
                        "analysis" => 0.03 + 0.45 * part,
                        "demucs" => 0.03 + 0.32 * part,
                        "timing" => 0.35 + 0.10 * part,
                        "smoothing" => 0.45 + 0.03 * part,
                        "transcription" => 0.48 + 0.47 * part,
                        "chart" => 0.95 + 0.03 * part,
                        "finalization" or "done" => 0.98,
                        "completed" => 1,
                        _ => 0
                    };
                    fraction = 0.10 + 0.90 * (index + within) / _difficulties.Length;
                    detail = char.ToUpperInvariant(detail[0]) + detail.Substring(1);
                }
                else
                {
                    fraction *= 0.10;
                    if (detail == "verifying-model") { detail = "Verifying chart model"; fraction = 0.09; }
                    else if (detail == "runtime-source") detail = "Installing chart engine";
                    else if (detail == "runtime-dependencies") detail = "Installing chart engine dependencies";
                    else if (detail == "Reusing verified inference preprocessing") fraction = 0.10;
                    else detail = detail switch
                    {
                        "catalog" or "checking" => "Checking required model files",
                        "downloading" => "Downloading chart model",
                        "verifying" => "Verifying downloaded model files",
                        "extracting" => "Extracting chart model",
                        "complete" => "Chart model installed",
                        _ => detail
                    };
                }
            }
            else if (_separateSetup) fraction = 0.10 + 0.90 * fraction;
            _maximum = Math.Max(_maximum, Math.Min(0.99, fraction));
            return (detail, _maximum);
        }
    }

    // YARG identifies a song by its entire chart file. A new checksum must not
    // orphan scores for parts whose playable content has not changed.
    public sealed class ChartScoreChange
    {
        public byte[] Before, After;
        public Dictionary<Instrument, Difficulty[]> Preserved = new();

        private static readonly (string Section, Instrument Instrument)[] Parts =
        {
            ("Single", Instrument.FiveFretGuitar), ("DoubleBass", Instrument.FiveFretBass),
            ("DoubleRhythm", Instrument.FiveFretRhythm), ("DoubleGuitar", Instrument.FiveFretCoopGuitar),
            ("Keyboard", Instrument.Keys), ("GHLGuitar", Instrument.SixFretGuitar),
            ("GHLBass", Instrument.SixFretBass), ("GHLRhythm", Instrument.SixFretRhythm),
            ("GHLCoop", Instrument.SixFretCoopGuitar), ("Drums", Instrument.FourLaneDrums),
            ("Drums", Instrument.FiveLaneDrums), ("Drums", Instrument.ProDrums)
        };

        private static Dictionary<string, string> Sections(byte[] bytes)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string current = null;
            var events = new StringBuilder();
            using var reader = new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line == "{" || line.StartsWith("//")) continue;
                if (line.StartsWith("[") && line.Contains("]"))
                {
                    current = line.Substring(1, line.IndexOf(']') - 1);
                    events.Clear();
                }
                else if (line == "}" && current != null)
                {
                    result[current] = SafePath.Hash(events.ToString());
                    current = null;
                }
                else if (current != null)
                {
                    // Ignore display metadata and section labels. Timing, phrase,
                    // note flags, sustains and in-track events all affect play.
                    if (current == "Song" && !Regex.IsMatch(line, @"^(Resolution|Offset|HopoFreq)\s*=", RegexOptions.IgnoreCase)) continue;
                    if (current == "Events" && Regex.IsMatch(line, @"^\d+\s*=\s*E\s+""?section\s", RegexOptions.IgnoreCase)) continue;
                    events.Append(Regex.Replace(Regex.Replace(line, @"\s*=\s*", "="), @"\s+", " ")).Append('\n');
                }
            }
            return result;
        }

        public static ChartScoreChange Compare(byte[] original, byte[] replacement)
        {
            if (original.SequenceEqual(replacement)) return null;
            var before = Sections(original);
            var after = Sections(replacement);
            bool Same(string key) => before.TryGetValue(key, out var a) && after.TryGetValue(key, out var b) && a == b;
            if (!Same("Song") || !Same("SyncTrack") ||
                ((before.ContainsKey("Events") || after.ContainsKey("Events")) && !Same("Events"))) return null;

            var change = new ChartScoreChange
            {
                Before = HashWrapper.Hash(original).HashBytes,
                After = HashWrapper.Hash(replacement).HashBytes
            };
            foreach (var (section, instrument) in Parts)
            {
                var levels = new[] { Difficulty.Easy, Difficulty.Medium, Difficulty.Hard, Difficulty.Expert }
                    .Where(level => Same(level + section)).ToList();
                if (section == "Drums" && levels.Contains(Difficulty.Expert)) levels.Add(Difficulty.ExpertPlus);
                if (levels.Count != 0) change.Preserved.Add(instrument, levels.ToArray());
            }
            return change;
        }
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
                foreach (var difficulty in options.Difficulties)
                {
                    var section = SectionName(instrument, difficulty);
                    var match = FindSection(chart, section);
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

        private static Match FindSection(string chart, string section) =>
            Regex.Match(chart, @"(?m)^\s*\[" + section + @"\]\s*\{(?<notes>[^}]*)\}", RegexOptions.Singleline);

        private static string SectionName(string instrument, string difficulty)
        {
            if (difficulty is not ("easy" or "medium" or "hard" or "expert")) throw new InvalidDataException("Invalid difficulty.");
            var suffix = instrument switch
            {
                "five-fret-guitar" => "Single", "five-fret-bass" => "DoubleBass",
                "five-fret-rhythm" => "DoubleRhythm", "drums" => "Drums",
                _ => throw new InvalidDataException("Unknown chart instrument: " + instrument)
            };
            return char.ToUpperInvariant(difficulty[0]) + difficulty.Substring(1) + suffix;
        }

        public static string AddDifficulties(string original, string generated, GenerationOptions previous, GenerationOptions updated)
        {
            var timingBefore = FindSection(original, "SyncTrack").Groups["notes"].Value;
            var timingAfter = FindSection(generated, "SyncTrack").Groups["notes"].Value;
            if (Regex.Replace(timingBefore, @"\s+", "") != Regex.Replace(timingAfter, @"\s+", "") ||
                Regex.Match(original, @"(?m)^\s*Resolution\s*=\s*(\d+)").Groups[1].Value !=
                Regex.Match(generated, @"(?m)^\s*Resolution\s*=\s*(\d+)").Groups[1].Value)
                throw new InvalidDataException("The plugin generated a different tempo map. The existing chart was kept.");

            var result = new StringBuilder(original.TrimEnd());
            foreach (var difficulty in updated.Difficulties.Except(previous.Difficulties))
            foreach (var instrument in updated.Instruments)
            {
                var section = FindSection(generated, SectionName(instrument, difficulty));
                if (!section.Success) throw new InvalidDataException("Generated chart omitted a requested difficulty.");
                result.AppendLine().AppendLine().Append(section.Value.TrimStart());
            }
            return result.AppendLine().ToString();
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
        private readonly Func<bool> _prioritizeGameplay;
        private readonly object _gate = new object();
        private readonly List<ImportJob> _jobs = new List<ImportJob>();
        private readonly Dictionary<string, CancellationTokenSource> _cancellations = new Dictionary<string, CancellationTokenSource>();
        private const int MaxDownloads = 3;
        private readonly SemaphoreSlim _downloads = new SemaphoreSlim(MaxDownloads);
        private readonly SemaphoreSlim _mediaPreparation = new SemaphoreSlim(1);
        private readonly SemaphoreSlim _generation = new SemaphoreSlim(1);
        private bool _importsPaused;
        private int _activeJobs;
        private const int Capacity = 32;
        public event Action Changed;
        public int ActiveJobs => Volatile.Read(ref _activeJobs);
        private int _registrationRevision;
        internal int RegistrationRevision => Volatile.Read(ref _registrationRevision);
        internal bool ImportsPaused { get { lock (_gate) return _importsPaused; } }
        public Task Recovery { get; }
        public string SongsRoot { get; private set; }
        private const string PendingChart = "chart.pending";

        private string JobsRoot => Path.Combine(_settings.StorageRoot, "Jobs");
        public SongImportQueue(RemoteLibrarySettings settings, ChartPlugins plugins, IMediaAcquisition acquisition,
            Action<string, GenerationOptions> validateChart = null, Func<bool> prioritizeGameplay = null, bool startPaused = false)
        {
            _settings = settings; _plugins = plugins; _acquisition = acquisition;
            _preparation = new MediaPreparation(settings); _validateChart = validateChart;
            _prioritizeGameplay = prioritizeGameplay;
            _importsPaused = startPaused;
            Directory.CreateDirectory(settings.StorageRoot);
            SafePath.RejectLinks(settings.StorageRoot);
            Directory.CreateDirectory(JobsRoot);
            SafePath.RejectLinks(JobsRoot);
            SetSharedSongFolder(settings.SharedSongFolder);
            Recovery = Directory.EnumerateFiles(JobsRoot, "*.json").Any() ? Task.Run(Recover) : Task.CompletedTask;
            _ = Recovery.ContinueWith(_ =>
            {
                lock (_gate) ResumePendingImports();
                Changed?.Invoke();
            }, TaskScheduler.Default);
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
            lock (_gate)
            {
                var jobs = new ImportJob[_jobs.Count];
                for (int i = 0; i < jobs.Length; i++)
                    jobs[i] = _jobs[i].Copy();
                return jobs;
            }
        }

        internal Dictionary<string, ImportJob> SearchJobs(HashSet<string> videoIds, out int activeCount)
        {
            var results = new Dictionary<string, ImportJob>(StringComparer.Ordinal);
            activeCount = 0;
            lock (_gate)
            {
                foreach (var job in _jobs)
                {
                    if (job.Stage == ImportStage.Queued || IsActive(job.Stage)) activeCount++;
                    if (videoIds.Contains(job.Track.VideoId)) results.Add(job.Track.VideoId, job.Copy());
                }
            }
            return results;
        }

        internal ImportJob FindByTrack(RemoteTrack track)
        {
            lock (_gate)
                return _jobs.Find(job => SameTrack(job.Track, track))?.Copy();
        }

        internal ImportJob[] PendingRegistration()
        {
            lock (_gate)
            {
                List<ImportJob> waiting = null;
                foreach (var job in _jobs)
                {
                    if (job.Stage == ImportStage.Registration)
                        (waiting ??= new List<ImportJob>()).Add(job.Copy());
                }
                return waiting?.ToArray() ?? Array.Empty<ImportJob>();
            }
        }

        private static bool SameTrack(RemoteTrack first, RemoteTrack second) =>
            first.VideoId == second.VideoId && first.Provider == second.Provider;
        public static string Fingerprint(RemoteTrack track, GenerationOptions options, PluginManifest plugin, ChartModel model) =>
            Fingerprint(track, options, plugin, model, plugin.Version, plugin.Digest);

        private static string Fingerprint(RemoteTrack track, GenerationOptions options, PluginManifest plugin, ChartModel model,
            string version, string digest) =>
            SafePath.Hash(track.Identity + "\n" + plugin.Id + "\n" + version + "\n" + digest + "\n" + model.Id + "\n" + model.Revision + "\n" + JsonConvert.SerializeObject(options));

        private bool IsCompatibleRevision(ImportJob job, PluginManifest plugin, ChartModel model) =>
            job.ModelRevision == model.Revision && _plugins.IsTrusted(plugin) &&
            plugin.CompatibleRevisions.Any(previous => previous.Version == job.PluginVersion &&
                Fingerprint(job.Track, job.Options, plugin, model, previous.Version, previous.Digest) == job.Fingerprint);
        public ImportJob Enqueue(RemoteTrack track, GenerationOptions requestedOptions = null, int? videoMaxHeight = null)
        {
            track.Validate();
            if (!Recovery.IsCompleted) throw new InvalidOperationException("Cached imports are being verified. Wait for recovery to finish.");
            var options = (requestedOptions ?? _settings.Generation).Copy();
            int height = AuthorizedVideoAcquisition.NormalizeVideoHeight(videoMaxHeight ?? _settings.VideoMaxHeight);
            var videoMode = _settings.VideoMode;
            if (!Enum.IsDefined(typeof(VideoPreparationMode), videoMode)) videoMode = VideoPreparationMode.Compatible;
            var plugin = _plugins.Discover().SingleOrDefault(p => p.Id == options.PluginId)
                ?? throw new InvalidOperationException("Selected chart plugin is not installed.");
            if (!_plugins.IsTrusted(plugin)) throw new InvalidOperationException("Selected chart plugin has not been trusted.");
            var model = plugin.Models.SingleOrDefault(m => m.Id == options.ModelId)
                ?? throw new InvalidOperationException("Selected model is unavailable.");
            lock (_gate)
            {
                var existing = _jobs.FindLast(job => SameTrack(job.Track, track));
                if (options.Seed == -1 && existing != null) options.Seed = existing.Options.Seed;
                options.ApplyModelDefaults(model);
                options.ValidateFor(model);
                var fingerprint = Fingerprint(track, options, plugin, model);
                if (existing != null)
                {
                    if (existing.Fingerprint == fingerprint &&
                        AuthorizedVideoAcquisition.NormalizeVideoHeight(existing.VideoMaxHeight) == height &&
                        existing.VideoMode == videoMode) return existing;
                    throw new InvalidOperationException("This video already has an import with different chart settings. Remove its managed import before regenerating.");
                }
                if (_jobs.Count(IsPending) >= Capacity)
                    throw new InvalidOperationException("Import queue is full (32 jobs).");
                var job = new ImportJob { Track = track, Options = options, Fingerprint = fingerprint,
                    PluginVersion = plugin.Version, ModelRevision = model.Revision, ModelLabel = model.Label,
                    VideoMaxHeight = height, VideoMode = videoMode, Stage = ImportStage.Queued };
                job.SongDirectory = SafePath.Child(SongsRoot, SafePath.Hash(track.Identity));
                _jobs.Add(job);
                QueueImport(job);
                Changed?.Invoke(); return job;
            }
        }

        public string[] SongsMissingDifficulties()
        {
            lock (_gate) return _jobs.Where(job => job.Stage == ImportStage.Completed && MissingDifficulties(job))
                .Select(job => job.Id).ToArray();
        }

        public bool MissingDifficulties(ImportJob job) =>
            job.Options.PluginId == _settings.Generation.PluginId && job.Options.ModelId == _settings.Generation.ModelId &&
            _settings.Generation.Difficulties.Any(difficulty => Array.IndexOf(job.Options.Difficulties, difficulty) < 0);

        public string[] AvailableDifficulties(ImportJob job)
        {
            var plugin = _plugins.Discover().FirstOrDefault(item => item.Id == job.Options.PluginId && _plugins.IsTrusted(item));
            var model = plugin?.Models.FirstOrDefault(item => item.Id == job.Options.ModelId && item.Revision == job.ModelRevision);
            return model?.Difficulties.Except(job.Options.Difficulties).ToArray() ?? Array.Empty<string>();
        }

        public void AddDifficulty(string id, string difficulty)
        {
            lock (_gate)
            {
                var job = _jobs.Single(item => item.Id == id);
                if (job.Stage != ImportStage.Completed || !AvailableDifficulties(job).Contains(difficulty))
                    throw new InvalidOperationException("This difficulty cannot be added to the current chart.");
                if (_jobs.Count(IsPending) >= Capacity)
                    throw new InvalidOperationException("Import queue is full (32 jobs).");
                QueueChartUpdate(job, new[] { difficulty });
            }
            Changed?.Invoke();
        }

        public int AddMissingDifficulties(IEnumerable<string> ids)
        {
            var requested = new HashSet<string>(ids, StringComparer.Ordinal);
            var count = 0;
            lock (_gate)
            {
                var room = Capacity - _jobs.Count(IsPending);
                foreach (var job in _jobs.Where(job => requested.Contains(job.Id) && job.Stage == ImportStage.Completed && MissingDifficulties(job)).Take(room))
                {
                    QueueChartUpdate(job, _settings.Generation.Difficulties);
                    count++;
                }
            }
            Changed?.Invoke();
            return count;
        }

        public ImportJob FindBySongDirectory(string directory)
        {
            var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            lock (_gate)
                return _jobs.FirstOrDefault(job => job.SongDirectory != null &&
                    Path.GetFullPath(job.SongDirectory).TrimEnd(Path.DirectorySeparatorChar) == path)?.Copy();
        }

        public void Regenerate(string id, GenerationOptions requestedOptions)
        {
            var options = requestedOptions.Copy();
            var plugin = _plugins.Discover().SingleOrDefault(item => item.Id == options.PluginId);
            if (plugin == null || !_plugins.IsTrusted(plugin))
                throw new InvalidOperationException("Enable the selected charting plugin first.");
            var model = plugin.Models.Single(item => item.Id == options.ModelId);
            options.ApplyModelDefaults(model);
            options.ValidateFor(model);
            lock (_gate)
            {
                var job = _jobs.Single(item => item.Id == id);
                if (job.Stage != ImportStage.Completed || _cancellations.ContainsKey(id))
                    throw new InvalidOperationException("Wait for the current import or chart update to finish.");
                if (_jobs.Count(IsPending) >= Capacity) throw new InvalidOperationException("Import queue is full.");
                QueueChartUpdate(job, options, true);
            }
            Changed?.Invoke();
        }

        public void KeepSavedChart(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(item => item.Id == id);
                if (job.UpdateOptions == null || _cancellations.ContainsKey(id) ||
                    job.Stage is not (ImportStage.Failed or ImportStage.Interrupted or ImportStage.Cancelled))
                    throw new InvalidOperationException("No failed chart update to discard.");
                var target = SongTarget(job);
                if (TryFinishChartUpdate(job, target))
                {
                    Transition(job, ImportStage.Registration);
                    return;
                }
                VerifyCompleted(target, job.Fingerprint);
                File.Delete(SafePath.Child(target, "notes.update"));
                job.UpdateOptions = null;
                job.RegenerateChart = false;
                job.Stage = ImportStage.Completed;
                job.Error = "";
                job.Detail = "";
                job.Progress = 0;
                Save(job);
            }
            Changed?.Invoke();
        }

        private void QueueChartUpdate(ImportJob job, IEnumerable<string> difficulties)
        {
            var options = job.Options.Copy();
            // Keep the saved Expert track intact. Opt old Expert-only
            // downloads into the user's current Auto preference for new tracks only.
            // Never reinterpret a custom take, an existing lower level, or a queued job.
            var defaults = _settings.Generation;
            if (options.PluginId == "org.yarg.autochart" && options.PluginId == defaults.PluginId &&
                options.ModelId == defaults.ModelId && options.Difficulties.Length == 1 &&
                options.Difficulties[0] == "expert" && options.Autochart?.StandardExpert == true &&
                Version.TryParse(job.PluginVersion, out var version) && version < new Version(0, 9, 0) && (defaults.Autochart?.AutoByDifficulty ?? true))
            {
                var model = _plugins.Discover().FirstOrDefault(p => p.Id == options.PluginId)?.Models
                    .FirstOrDefault(m => m.Id == options.ModelId && m.Revision == job.ModelRevision);
                if (model?.SupportsDifficultyProfiles == true)
                {
                    options.Autochart.AutoByDifficulty = true;
                    options.Autochart.SkipPhraseReview = model.SupportsPhraseReview && defaults.Autochart?.SkipPhraseReview == true;
                }
            }
            options.Difficulties = job.Options.Difficulties.Union(difficulties).ToArray();
            QueueChartUpdate(job, options, false);
        }

        private void QueueChartUpdate(ImportJob job, GenerationOptions options, bool regenerate)
        {
            job.UpdateOptions = options;
            job.RegenerateChart = regenerate;
            job.ChartUpdateId = Guid.NewGuid().ToString("N");
            job.Stage = ImportStage.Queued;
            job.Error = "";
            job.ResetProgress();
            job.Detail = "";
            Save(job);
            StartJob(job);
        }
        public bool CanPreview(RemoteTrack track)
        {
            lock (_gate)
            {
                foreach (var job in _jobs)
                {
                    if (IsPending(job) && SameTrack(job.Track, track)) return false;
                }
                return true;
            }
        }

        public void PauseImports(bool shutdown = false)
        {
            lock (_gate)
            {
                _importsPaused = true;
                foreach (var job in _jobs)
                {
                    if ((!shutdown && job.UpdateOptions != null) || job.Stage is ImportStage.Registration or ImportStage.Completed ||
                        !_cancellations.TryGetValue(job.Id, out var cancellation) || cancellation.IsCancellationRequested)
                        continue;

                    // Record why the worker is stopping before cancellation or application exit.
                    job.ResumeOnOpen = true;
                    Save(job);
                    cancellation.Cancel();
                }
            }
            Changed?.Invoke();
        }

        public void ResumeImports()
        {
            lock (_gate)
            {
                _importsPaused = false;
                ResumePendingImports();
            }
            Changed?.Invoke();
        }

        private void ResumePendingImports()
        {
            if (_importsPaused || Recovery.Status != TaskStatus.RanToCompletion) return;
            foreach (var job in _jobs)
            {
                if (job.ResumeOnOpen && job.Stage == ImportStage.Interrupted && !_cancellations.ContainsKey(job.Id))
                    QueueImport(job);
            }
        }

        private void QueueImport(ImportJob job)
        {
            job.ResumeOnOpen = _importsPaused && job.UpdateOptions == null;
            job.Stage = job.ResumeOnOpen ? ImportStage.Interrupted : ImportStage.Queued;
            job.ResetProgress();
            job.Detail = "";
            job.Error = "";
            Save(job);
            if (!job.ResumeOnOpen) StartJob(job);
        }

        public void Cancel(string id, bool discard = false)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage == ImportStage.Registration || !_cancellations.TryGetValue(id, out var cancellation)) return;
                var wasPausing = job.ResumeOnOpen;
                job.ResumeOnOpen = false;
                job.DiscardOnCancel = discard && job.UpdateOptions == null;
                if (job.DiscardOnCancel || wasPausing) Save(job);
                cancellation.Cancel();
            }
            Changed?.Invoke();
        }
        public void Retry(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage != ImportStage.Failed && job.Stage != ImportStage.Cancelled && job.Stage != ImportStage.Interrupted) return;
                if (!job.ResumeOnOpen && _jobs.Count(IsPending) >= Capacity) throw new InvalidOperationException("Import queue is full.");
                QueueImport(job);
            }
            Changed?.Invoke();
        }
        public void Retry(string id, GenerationOptions requestedOptions)
        {
            var options = requestedOptions.Copy();
            var plugin = _plugins.Discover().SingleOrDefault(item => item.Id == options.PluginId);
            if (plugin == null || !_plugins.IsTrusted(plugin))
                throw new InvalidOperationException("Enable the selected charting plugin first.");
            var model = plugin.Models.Single(item => item.Id == options.ModelId);
            options.ApplyModelDefaults(model);
            options.ValidateFor(model);
            lock (_gate)
            {
                var job = _jobs.Single(item => item.Id == id);
                if (job.Stage is not (ImportStage.Failed or ImportStage.Cancelled or ImportStage.Interrupted) ||
                    _cancellations.ContainsKey(id))
                    throw new InvalidOperationException("Wait for the current import or chart update to finish.");
                if (!job.ResumeOnOpen && _jobs.Count(IsPending) >= Capacity)
                    throw new InvalidOperationException("Import queue is full.");
                var target = SongTarget(job);
                if (Directory.Exists(target))
                {
                    if (job.UpdateOptions != null && TryFinishChartUpdate(job, target))
                    {
                        Transition(job, ImportStage.Registration);
                        throw new InvalidOperationException("The previous chart update was already saved. Wait for registration, then regenerate.");
                    }
                    if (!FinishSharedPublication(target, job)) VerifyCompleted(target, job.Fingerprint);
                    File.Delete(SafePath.Child(target, "notes.update"));
                    QueueChartUpdate(job, options, true);
                }
                else
                {
                    if (job.UpdateOptions != null)
                        throw new InvalidOperationException("Saved song is missing.");
                    job.Options = options;
                    job.ModelRevision = model.Revision;
                    job.ModelLabel = model.Label;
                    job.PluginVersion = plugin.Version;
                    job.Fingerprint = Fingerprint(job.Track, options, plugin, model);
                    job.DiscardOnCancel = false;
                    QueueImport(job);
                }
            }
            Changed?.Invoke();
        }

        public void MarkRegistered(string id)
        {
            lock (_gate)
            {
                var job = _jobs.Single(j => j.Id == id);
                if (job.Stage != ImportStage.Registration) return;
                job.ScoreChange = null;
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
                RemoveInferenceCache(job.Id);
                File.Delete(SafePath.Child(JobsRoot, job.Id + ".json"));
                _jobs.Remove(job);
            }
            Changed?.Invoke();
        }
        private void StartJob(ImportJob job)
        {
            var cancellation = new CancellationTokenSource();
            _cancellations.Add(job.Id, cancellation);
            Interlocked.Increment(ref _activeJobs);
            _ = Task.Run(async () =>
            {
                ImportStage? stopped = null;
                var error = "";
                try { await Process(job, cancellation.Token); }
                catch (OperationCanceledException) { stopped = ImportStage.Cancelled; }
                catch (Exception ex)
                {
                    stopped = cancellation.IsCancellationRequested ? ImportStage.Cancelled : ImportStage.Failed;
                    error = stopped == ImportStage.Failed ? ex.Message : "";
                }
                finally
                {
                    lock (_gate)
                    {
                        _cancellations.Remove(job.Id);
                        cancellation.Dispose();
                        Interlocked.Decrement(ref _activeJobs);
                        if (stopped.HasValue)
                            FinishJob(job, stopped.Value, error);
                        else if (job.ResumeOnOpen)
                        {
                            // Publication can win the race with a pause.
                            job.ResumeOnOpen = false;
                            Save(job);
                        }
                        if (job.ResumeOnOpen) ResumePendingImports();
                    }
                    Changed?.Invoke();
                }
            });
        }

        private void FinishJob(ImportJob job, ImportStage stage, string error)
        {
            if (job.ResumeOnOpen)
            {
                stage = ImportStage.Interrupted;
                error = "";
            }
            job.Error = error;
            if (stage == ImportStage.Cancelled && job.UpdateOptions != null)
            {
                job.UpdateOptions = null;
                job.RegenerateChart = false;
                job.Stage = ImportStage.Completed;
            }
            else job.Stage = stage;
            job.Progress = 0;
            job.Detail = "";
            Save(job);
            if (stage == ImportStage.Cancelled && job.DiscardOnCancel)
            {
                try { Remove(job.Id); }
                catch (Exception ex)
                {
                    job.Stage = ImportStage.Failed;
                    job.Error = "Could not clear the cancelled import: " + ex.Message;
                    job.DiscardOnCancel = false;
                    Save(job);
                }
            }
        }
        private async Task Process(ImportJob job, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            job.Track.Validate();
            var target = SongTarget(job);
            if (job.RegenerateChart && job.UpdateOptions != null)
            {
                if (!Directory.Exists(target)) throw new InvalidDataException("Saved song is missing.");
                var replacement = _plugins.Discover().Single(p => p.Id == job.UpdateOptions.PluginId);
                var replacementModel = replacement.Models.Single(m => m.Id == job.UpdateOptions.ModelId);
                job.UpdateOptions.ValidateFor(replacementModel);
                if (!_plugins.IsTrusted(replacement)) throw new InvalidOperationException("Selected chart plugin has not been trusted.");
                await UpdateChart(job, target, replacement, replacementModel, token);
                return;
            }
            var plugin = _plugins.Discover().Single(p => p.Id == job.Options.PluginId);
            var model = plugin.Models.SingleOrDefault(m => m.Id == job.Options.ModelId)
                ?? throw new InvalidOperationException("Saved charting model is unavailable. Choose another model in Edit settings and retry.");
            job.Options.ValidateFor(model);
            job.UpdateOptions?.ValidateFor(model);
            var currentFingerprint = Fingerprint(job.Track, job.Options, plugin, model);
            bool revisionChanged = currentFingerprint != job.Fingerprint;
            if (revisionChanged && !IsCompatibleRevision(job, plugin, model))
                throw new InvalidOperationException("Plugin/model/settings changed; regenerate the saved chart or restore the compatible adapter.");
            if (Directory.Exists(target))
            {
                if (job.UpdateOptions != null)
                {
                    await UpdateChart(job, target, plugin, model, token);
                    return;
                }
                if (!FinishSharedPublication(target, job))
                    VerifyCompleted(target, job.Fingerprint);
                job.SongDirectory = target; Transition(job, ImportStage.Registration); return;
            }
            if (revisionChanged)
            {
                job.Fingerprint = currentFingerprint;
                job.PluginVersion = plugin.Version;
                Save(job);
            }
            if (!_plugins.IsTrusted(plugin)) throw new InvalidOperationException("Selected chart plugin has not been trusted or is disabled.");
            var workspace = SafePath.Child(JobsRoot, job.Id);
            Directory.CreateDirectory(workspace); SafePath.RejectLinks(workspace);
            var package = SafePath.Child(workspace, "package");
            if (Directory.Exists(package)) RejectTreeLinks(package);
            var media = await AcquireAndPrepare(job, plugin, model, workspace, package, token);
            Transition(job, ImportStage.Packaging);
            token.ThrowIfCancellationRequested();
            job.VideoFile = media.VideoFile;
            File.WriteAllText(SafePath.Child(package, "song.ini"),
                "[song]\nname = " + Ini(job.Track.Title) + "\nartist = " + Ini(string.IsNullOrWhiteSpace(job.Track.Artist) ? "Unknown Artist" : job.Track.Artist) + "\nalbum = " + Ini(job.Track.Album) +
                "\ncharter = Generated by " + Ini(plugin.Id) + "\nsource = yarg_remote\nsong_length = " + (long)(media.DurationSeconds * 1000) +
                "\nvideo = " + media.VideoFile + "\nvideo_start_time = " + media.VideoStartMilliseconds + "\nvideo_end_time = " + media.VideoEndMilliseconds + "\nvideo_loop = false\n");
            // Preserve the original media hashes. VerifyCompleted below checks
            // them against disk again after the chart worker exits.
            job.Files = new Dictionary<string, string>(media.VerifiedHashes);
            foreach (var name in new[] { "song.ini", "notes.chart" })
                job.Files.Add(name, SafePath.FileHash(SafePath.Child(package, name, true)));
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

        // Private to one download. Never write provisional files to the package or
        // publish a chart before verification of the final video and audio.
        private sealed class EarlyChart
        {
            internal string Directory;
            internal volatile string AudioHash;
            internal CancellationTokenSource Stop;
            internal Task<string> ChartHash;
        }

        private async Task<PreparedMedia> AcquireAndPrepare(ImportJob job, PluginManifest plugin, ChartModel model,
            string workspace, string package, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            EarlyChart early = null;
            void StartEarly(string stream)
            {
                // Don't delay a queued generation or take media resources away from another job.
                if (early != null || _generation.CurrentCount == 0 || _mediaPreparation.CurrentCount == 0 ||
                    _prioritizeGameplay?.Invoke() == true || !File.Exists(stream)) return;
                early = new EarlyChart { Directory = SafePath.Child(workspace, "early"), Stop = stop };
                early.ChartHash = TryEarlyChart(job, plugin, model, stream, early);
            }

            try
            {
                await _downloads.WaitAsync(token);
                string video;
                try
                {
                    Transition(job, ImportStage.Acquisition);
                    void Download(string detail, double fraction)
                    {
                        if (detail == AuthorizedVideoAcquisition.Merging && early != null && early.AudioHash == null)
                            stop.Cancel();
                        Report(job, Math.Min(0.99, fraction), detail, ImportStage.Acquisition);
                    }
                    if (_acquisition is AuthorizedVideoAcquisition downloader)
                    {
                        bool spareCapacity = Environment.ProcessorCount >= 4 && _prioritizeGameplay?.Invoke() != true;
                        bool startEarly = spareCapacity && plugin.Id == "org.yarg.autochart" &&
                            plugin.SupportsEarlyAudioGeneration && plugin.SupportsInlineModelSetup;
                        video = await downloader.AcquireForImport(job.Track, workspace, Download, token, job.VideoMaxHeight,
                            startEarly ? StartEarly : null, spareCapacity && _downloads.CurrentCount == MaxDownloads - 1);
                    }
                    else video = await _acquisition.Acquire(job.Track, workspace, Download, token, job.VideoMaxHeight);
                    Report(job, 1, "Original media acquired", ImportStage.Acquisition);
                    // On a fast transfer don't hold up the main preparation pass for speculative work.
                    if (early != null && early.AudioHash == null) stop.Cancel();
                }
                finally { _downloads.Release(); }
                return await PrepareAndGenerate(job, plugin, model, video, workspace, package, token, early);
            }
            finally
            {
                if (early != null)
                {
                    stop.Cancel();
                    await early.ChartHash;
                    if (Directory.Exists(early.Directory))
                    {
                        RejectTreeLinks(early.Directory);
                        Directory.Delete(early.Directory, true);
                    }
                }
            }
        }

        private async Task<string> TryEarlyChart(ImportJob job, PluginManifest plugin, ChartModel model,
            string stream, EarlyChart early)
        {
            var token = early.Stop.Token;
            try
            {
                // Let very short transfers finish without launching a second FFmpeg pass.
                // This delay is entirely inside the ongoing video download.
                await Task.Delay(250, token).ConfigureAwait(false);
                if (!File.Exists(stream) || _prioritizeGameplay?.Invoke() == true ||
                    !await _mediaPreparation.WaitAsync(0, token)) return null;
                string audio;
                try
                {
                    if (Directory.Exists(early.Directory))
                    {
                        RejectTreeLinks(early.Directory);
                        Directory.Delete(early.Directory, true);
                    }
                    Directory.CreateDirectory(early.Directory);
                    audio = await _preparation.PrepareEarlyAudio(stream, early.Directory, token);
                    early.AudioHash = SafePath.FileHash(audio);
                }
                finally { _mediaPreparation.Release(); }
                if (_generation.CurrentCount == 0 || _prioritizeGameplay?.Invoke() == true) return null;
                await Generate(job, job.Options, plugin, model, early.Directory, audio, token, provisional: true);
                return SafePath.FileHash(SafePath.Child(early.Directory, "notes.chart", true));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                TimeoutException or OperationCanceledException or InvalidOperationException or JsonException)
            {
                // yt-dlp may remove the temporary audio as soon as it finishes merging.
                // The authoritative import still runs from the verified merged source.
                return null;
            }
        }

        private async Task<PreparedMedia> PrepareAndGenerate(ImportJob job, PluginManifest plugin, ChartModel model,
            string video, string workspace, string package, CancellationToken token, EarlyChart early)
        {
            Transition(job, ImportStage.Preparation);
            bool overlap = plugin.SupportsEarlyAudioGeneration && Environment.ProcessorCount >= 4 &&
                _prioritizeGameplay?.Invoke() != true;
            if (!overlap)
            {
                await _mediaPreparation.WaitAsync(token);
                PreparedMedia media;
                try { media = await PrepareCheckpoint(job, video, workspace, package, token); }
                finally { _mediaPreparation.Release(); }
                await GenerateCheckpoint(job, plugin, model, workspace, package, token, early);
                return media;
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var audioReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<PreparedMedia> PrepareMedia()
            {
                try
                {
                    await _mediaPreparation.WaitAsync(cancellation.Token);
                    try
                    {
                        return await PrepareCheckpoint(job, video, workspace, package, cancellation.Token,
                            () => audioReady.TrySetResult(true));
                    }
                    finally { _mediaPreparation.Release(); }
                }
                catch { cancellation.Cancel(); throw; }
                finally { audioReady.TrySetResult(false); }
            }
            var preparation = PrepareMedia();
            async Task GenerateAudio()
            {
                if (!await audioReady.Task) return;
                cancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    await GenerateCheckpoint(job, plugin, model, workspace, package, cancellation.Token, early);
                    if (!preparation.IsCompleted) Transition(job, ImportStage.Preparation);
                }
                catch { cancellation.Cancel(); throw; }
            }
            var generation = GenerateAudio();
            await Task.WhenAll(preparation, generation);
            return await preparation;
        }

        private static bool IsVideoFile(string value) => value is "video.webm" or "video.mp4";
        private static string[] MediaFiles(string video)
        {
            if (!IsVideoFile(video)) throw new InvalidDataException("Unrecognized prepared video file.");
            return new[] { "song.ogg", video, "album.jpg" };
        }
        private static IEnumerable<string> PackageFiles(string video) => MediaFiles(video).Concat(new[] { "song.ini", "notes.chart" });

        private static JObject ReadCheckpoint(string file)
        {
            if (!File.Exists(file)) return null;
            try { return JObject.Parse(File.ReadAllText(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        private static bool VerifyHashes(string directory, JObject hashes, IEnumerable<string> names)
        {
            if (hashes == null) return false;
            try
            {
                return names.All(name => (string)hashes[name] == SafePath.FileHash(SafePath.Child(directory, name, true)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        private async Task<PreparedMedia> PrepareCheckpoint(ImportJob job, string video, string workspace, string package,
            CancellationToken token, Action audioReady = null)
        {
            token.ThrowIfCancellationRequested();
            var marker = SafePath.Child(workspace, "prepared.json");
            var sourceHash = SafePath.FileHash(video);
            var ffmpeg = WorkerProcess.ResolveExecutable(_settings.FfmpegPath);
            var ffprobe = WorkerProcess.ResolveExecutable(_settings.FfprobePath);
            var encoder = new FileInfo(ffmpeg);
            var probe = new FileInfo(ffprobe);
            var key = SafePath.Hash((job.VideoMode == VideoPreparationMode.Compatible ? "media-v1\n" : "media-v2-" + job.VideoMode + "\n") +
                sourceHash + "\n" + AuthorizedVideoAcquisition.NormalizeVideoHeight(job.VideoMaxHeight) +
                "\n" + ffmpeg + "\n" + encoder.Length + "\n" + encoder.LastWriteTimeUtc.Ticks +
                "\n" + ffprobe + "\n" + probe.Length + "\n" + probe.LastWriteTimeUtc.Ticks);
            var saved = ReadCheckpoint(marker);
            if ((string)saved?["key"] == key)
            {
                var media = saved["media"]?.ToObject<PreparedMedia>();
                if (media != null && IsVideoFile(media.VideoFile) &&
                    (job.VideoMode != VideoPreparationMode.Compatible || media.VideoFile == "video.webm") &&
                    VerifyHashes(package, saved["files"] as JObject, MediaFiles(media.VideoFile)) &&
                    media.DurationSeconds > 0 && media.DurationSeconds <= 7200 &&
                    media.VideoStartMilliseconds <= 0 && media.VideoEndMilliseconds > 0 &&
                    media.VideoEndMilliseconds <= 7201000)
                {
                    media.VerifiedHashes = MediaFiles(media.VideoFile).ToDictionary(name => name, name => (string)saved["files"][name]);
                    Report(job, 1, "Reusing verified prepared media", ImportStage.Preparation);
                    audioReady?.Invoke();
                    return media;
                }
            }
            File.Delete(marker);
            File.Delete(SafePath.Child(workspace, "generated.json"));
            if (Directory.Exists(package)) { RejectTreeLinks(package); Directory.Delete(package, true); }
            Directory.CreateDirectory(package);
            var prepared = await _preparation.Prepare(video, package, token,
                (s, p) => Report(job, Math.Min(0.99, p), s, ImportStage.Preparation), job.VideoMaxHeight, audioReady, job.VideoMode);
            token.ThrowIfCancellationRequested();
            prepared.VerifiedHashes = MediaFiles(prepared.VideoFile).ToDictionary(name => name,
                name => SafePath.FileHash(SafePath.Child(package, name, true)));
            SafePath.AtomicJson(marker, new JObject
            {
                ["key"] = key,
                ["media"] = JObject.FromObject(prepared),
                ["files"] = JObject.FromObject(prepared.VerifiedHashes)
            });
            Report(job, 1, "Media prepared", ImportStage.Preparation);
            return prepared;
        }

        private async Task GenerateCheckpoint(ImportJob job, PluginManifest plugin, ChartModel model, string workspace,
            string package, CancellationToken token, EarlyChart early)
        {
            var marker = SafePath.Child(workspace, "generated.json");
            var audio = SafePath.Child(package, "song.ogg", true);
            var chart = SafePath.Child(package, "notes.chart");
            string audioHash = SafePath.FileHash(audio);
            var key = SafePath.Hash("chart-v1\n" + job.Fingerprint + "\n" + audioHash);
            if (!_plugins.IsTrusted(plugin)) throw new InvalidOperationException("Selected chart plugin has not been trusted.");
            var saved = ReadCheckpoint(marker);
            if ((string)saved?["key"] == key && VerifyHashes(package, saved["files"] as JObject, new[] { "notes.chart" }))
            {
                try
                {
                    ChartValidation.Validate(chart, job.Options);
                    _validateChart?.Invoke(chart, job.Options);
                    Transition(job, ImportStage.Generation);
                    Report(job, 1, "Reusing verified generated chart");
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            File.Delete(marker);
            if (early == null || !await UseEarlyChart(job, plugin, early, audioHash, chart, token))
                await Generate(job, job.Options, plugin, model, package, audio, token);
            token.ThrowIfCancellationRequested();
            SafePath.AtomicJson(marker, new JObject
            {
                ["key"] = key,
                ["files"] = new JObject { ["notes.chart"] = SafePath.FileHash(chart) }
            });
        }

        private async Task<bool> UseEarlyChart(ImportJob job, PluginManifest plugin, EarlyChart early, string audioHash,
            string chart, CancellationToken token)
        {
            // Check every byte, including encoder settings and timeline padding. A
            // mismatch (e.g. different stream start times) must start a normal job.
            if (audioHash != early.AudioHash)
            {
                early.Stop.Cancel();
                await early.ChartHash;
                return false;
            }

            Transition(job, ImportStage.Generation);
            using var registration = token.Register(early.Stop.Cancel);
            var expected = await early.ChartHash;
            token.ThrowIfCancellationRequested();
            if (expected == null || !_plugins.IsTrusted(plugin)) return false;
            var source = SafePath.Child(early.Directory, "notes.chart", true);
            if (SafePath.FileHash(source) != expected) return false;
            File.Copy(source, chart, true);
            if (SafePath.FileHash(chart) != expected) throw new InvalidDataException("Early chart changed during transfer.");
            ChartValidation.Validate(chart, job.Options);
            _validateChart?.Invoke(chart, job.Options);
            Report(job, 1, "Chart verified against merged audio");
            return true;
        }

        private async Task UpdateChart(ImportJob job, string target, PluginManifest plugin, ChartModel model, CancellationToken token)
        {
            if (!TryFinishChartUpdate(job, target))
            {
                VerifyCompleted(target, job.Fingerprint);
                var workspace = SafePath.Child(JobsRoot, job.Id);
                Directory.CreateDirectory(workspace);
                var requested = job.UpdateOptions.Copy();
                if (!job.RegenerateChart)
                    requested.Difficulties = requested.Difficulties.Except(job.Options.Difficulties).ToArray();
                // A second beat-detection pass can produce a different map even for
                // the same audio. Give the model only the saved timing, never the notes.
                var chartPath = SafePath.Child(target, "notes.chart", true);
                var original = File.ReadAllText(chartPath);
                string timing = null;
                if (!job.RegenerateChart && plugin.SupportsImportedChartSync &&
                    requested.Instruments.SequenceEqual(new[] { "five-fret-guitar" }))
                    timing = LocalChartGeneration.TimingSnapshot(original);

                await Generate(job, requested, plugin, model, workspace, SafePath.Child(target, "song.ogg", true), token, timing,
                    timing == null ? null : LocalChartGeneration.PhraseActivity(original, requested, model));
                Transition(job, ImportStage.Packaging);
                token.ThrowIfCancellationRequested();
                if (SafePath.FileHash(chartPath) != job.Files["notes.chart"])
                    throw new InvalidDataException("Saved chart changed during generation.");
                var pendingChart = SafePath.Child(target, "notes.update");
                var generated = File.ReadAllText(SafePath.Child(workspace, "notes.chart", true));
                var mergedChart = SafePath.Child(workspace, "merged.chart");
                File.WriteAllText(mergedChart, job.RegenerateChart ? generated :
                    timing != null ? LocalChartGeneration.Merge(original, timing, generated, requested.Difficulties, Array.Empty<string>()) :
                    ChartValidation.AddDifficulties(original, generated, job.Options, job.UpdateOptions));
                ChartValidation.Validate(mergedChart, job.UpdateOptions);
                _validateChart?.Invoke(mergedChart, job.UpdateOptions);
                File.Copy(mergedChart, pendingChart, true);
                var next = ReadMarker(target);
                next.Options = job.UpdateOptions;
                next.UpdateOptions = null;
                next.RegenerateChart = false;
                next.ChartUpdateId = job.ChartUpdateId;
                next.ModelRevision = model.Revision;
                next.ModelLabel = model.Label;
                next.PluginVersion = plugin.Version;
                next.Fingerprint = Fingerprint(job.Track, next.Options, plugin, model);
                next.Files["notes.chart"] = SafePath.FileHash(pendingChart);
                next.ScoreChange = ChartScoreChange.Compare(File.ReadAllBytes(SafePath.Child(target, "notes.chart", true)),
                    File.ReadAllBytes(pendingChart));
                SafePath.AtomicJson(SafePath.Child(target, "chart-update.json"), next);
                TryFinishChartUpdate(job, target);
                RejectTreeLinks(workspace);
                Directory.Delete(workspace, true);
            }
            Transition(job, ImportStage.Registration);
        }

        private static bool TryFinishChartUpdate(ImportJob job, string target)
        {
            var markerPath = SafePath.Child(target, "metadata.json", true);
            var pendingMarker = SafePath.Child(target, "chart-update.json");
            var pendingChart = SafePath.Child(target, "notes.update");
            var chart = SafePath.Child(target, "notes.chart", true);
            var current = ReadMarker(target);
            var next = File.Exists(pendingMarker)
                ? JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(pendingMarker)) : current;
            if (next?.Id != job.Id || next.Track?.Identity != job.Track.Identity)
                throw new InvalidDataException("Chart update belongs to a different import.");
            if (job.ChartUpdateId != null ? next.ChartUpdateId != job.ChartUpdateId :
                next.Fingerprint == job.Fingerprint)
            {
                if (File.Exists(pendingMarker))
                    throw new InvalidDataException("Chart update transaction does not match the requested operation.");
                return false;
            }
            if (JsonConvert.SerializeObject(next.Options) != JsonConvert.SerializeObject(job.UpdateOptions) ||
                SafePath.FileHash(File.Exists(pendingChart) ? pendingChart : chart) != next.Files["notes.chart"])
                throw new InvalidDataException("Could not verify the chart update.");
            VerifyCompleted(target, next.Fingerprint, File.Exists(pendingChart) ? "notes.update" : "notes.chart", next);
            if (File.Exists(pendingChart)) File.Replace(pendingChart, chart, null);
            if (File.Exists(pendingMarker)) File.Replace(pendingMarker, markerPath, null);
            VerifyCompleted(target, next.Fingerprint);
            job.Options = next.Options;
            job.PluginVersion = next.PluginVersion;
            job.ModelRevision = next.ModelRevision;
            job.ModelLabel = next.ModelLabel;
            job.Fingerprint = next.Fingerprint;
            job.Files = next.Files;
            job.ScoreChange = next.ScoreChange;
            job.UpdateOptions = null;
            job.RegenerateChart = false;
            return true;
        }

        private const long InferenceCacheBudget = 2L * 1024 * 1024 * 1024;
        private string InferenceCacheRoot => SafePath.Child(_settings.StorageRoot, "InferenceCache");
        private string LocalInferenceCacheRoot => SafePath.Child(_settings.StorageRoot, "LocalInferenceCache");

        private string GetLocalInferenceCache(string audioHash)
        {
            if (!Regex.IsMatch(audioHash ?? "", "^[a-f0-9]{64}$")) throw new InvalidDataException("Invalid local audio hash.");
            var root = LocalInferenceCacheRoot;
            Directory.CreateDirectory(root);
            var directory = SafePath.Child(root, audioHash);
            Directory.CreateDirectory(directory);
            return directory;
        }

        private string GetInferenceCache(ImportJob job)
        {
            var root = InferenceCacheRoot;
            Directory.CreateDirectory(root);
            var directory = SafePath.Child(root, job.Id);
            Directory.CreateDirectory(directory);
            return directory;
        }

        private void RemoveInferenceCache(string id)
        {
            var directory = SafePath.Child(InferenceCacheRoot, id);
            if (!Directory.Exists(directory)) return;
            RejectTreeLinks(directory);
            Directory.Delete(directory, true);
        }

        // All workers using this cache are serialized by the generation semaphore.
        private void TrimInferenceCache(string touched, bool local = false)
        {
            var root = local ? LocalInferenceCacheRoot : InferenceCacheRoot;
            if (!Directory.Exists(root)) return;
            try
            {
                if (touched != null && Directory.Exists(touched)) Directory.SetLastWriteTimeUtc(touched, DateTime.UtcNow);
                var entries = new List<(string Path, long Bytes, DateTime LastUsed)>();
                foreach (var path in Directory.EnumerateDirectories(root))
                {
                    var id = Path.GetFileName(path);
                    if (local ? !Regex.IsMatch(id, "^[a-f0-9]{64}$") :
                        !Regex.IsMatch(id, "^[a-f0-9]{32}$") || !File.Exists(SafePath.Child(JobsRoot, id + ".json"))) continue;
                    RejectTreeLinks(path);
                    long size = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
                    entries.Add((path, size, Directory.GetLastWriteTimeUtc(path)));
                }
                long total = entries.Sum(entry => entry.Bytes);
                int count = entries.Count;
                foreach (var entry in entries.OrderBy(entry => entry.LastUsed))
                {
                    // Fretformer 3 keeps compact mel tables. Retain more songs under
                    // the same byte limits so adding a difficulty can reuse them.
                    if (total <= (local ? InferenceCacheBudget / 2 : InferenceCacheBudget) && count <= (local ? 48 : 96)) break;
                    RejectTreeLinks(entry.Path);
                    Directory.Delete(entry.Path, true);
                    total -= entry.Bytes;
                    count--;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Cache maintenance must not invalidate an already generated chart.
            }
        }

        private async Task Generate(ImportJob job, GenerationOptions options, PluginManifest plugin, ChartModel model, string output, string audio, CancellationToken token,
            string timing = null, Dictionary<string, int[]> phraseActivity = null, bool provisional = false)
        {
            if (!provisional) Transition(job, ImportStage.WaitingForChart);
            await _generation.WaitAsync(token);
            string inferenceCache = null;
            try
            {
                if (plugin.SupportsPersistentCache)
                {
                    TrimInferenceCache(null);
                    inferenceCache = GetInferenceCache(job);
                }
                if (plugin.CanInstallModelOnDemand && !plugin.SupportsInlineModelSetup)
                {
                    job.ModelLabel = model.Label;
                    Transition(job, ImportStage.ModelSetup);
                    await _plugins.ManageModels(plugin, "ensureModel", model, (s, p) => Report(job, p, s), token);
                }
                if (!provisional) Transition(job, ImportStage.Generation);
                var workerOptions = JObject.FromObject(options);
                var request = new JObject
                {
                    ["audioPath"] = audio, ["outputDirectory"] = output,
                    ["modelRoot"] = _settings.ModelRoot, ["modelId"] = model.Id,
                    ["modelRevision"] = model.Revision, ["ffmpegPath"] = _settings.FfmpegPath,
                    ["options"] = workerOptions, ["track"] = JObject.FromObject(job.Track)
                };
                if (plugin.SupportsInlineModelSetup)
                    request["licenseAccepted"] = _plugins.HasModelConsent(plugin, model);
                if (inferenceCache != null) request["cacheDirectory"] = inferenceCache;
                if (timing != null)
                {
                    var snapshot = SafePath.Child(output, "source-timing.chart");
                    File.WriteAllText(snapshot, timing);
                    request["sourceChartPath"] = snapshot;
                }
                if (phraseActivity != null) request["phraseActivity"] = JObject.FromObject(phraseActivity);
                request["requestedDevice"] = options.Device;
                var result = await GenerateWithGameplayPriority(plugin, model, options.Device, request, workerOptions,
                    (stage, fraction) => Report(job, provisional ? Math.Min(0.95, fraction) : fraction, stage, ImportStage.Generation), token);
                var chart = SafePath.Child(output, (string)result["chartPath"] ?? "", true);
                ChartValidation.Validate(chart, options);
                _validateChart?.Invoke(chart, options);
                if (Path.GetFileName(chart) != "notes.chart") File.Copy(chart, SafePath.Child(output, "notes.chart"), true);
                if (!provisional) Report(job, 1, "Chart generated");
            }
            finally
            {
                try { if (inferenceCache != null) TrimInferenceCache(inferenceCache); }
                finally { _generation.Release(); }
            }
        }

        internal async Task GenerateFromLocalAudio(GenerationOptions options, PluginManifest plugin, ChartModel model,
            string output, string audio, string audioHash, string timing, string title, string artist, Action<string, double> progress, CancellationToken token,
            Dictionary<string, int[]> phraseActivity = null)
        {
            if (!plugin.SupportsImportedChartSync || !_plugins.IsTrusted(plugin))
                throw new InvalidOperationException("Enable the updated Autochart adapter first.");
            options.ValidateFor(model);
            progress?.Invoke("Waiting to chart", 0);
            await _generation.WaitAsync(token);
            Interlocked.Increment(ref _activeJobs);
            string inferenceCache = null;
            try
            {
                if (plugin.SupportsPersistentCache)
                {
                    TrimInferenceCache(null, local: true);
                    inferenceCache = GetLocalInferenceCache(audioHash);
                }
                if (plugin.CanInstallModelOnDemand && !plugin.SupportsInlineModelSetup)
                    await _plugins.ManageModels(plugin, "ensureModel", model, progress, token);
                var workerOptions = JObject.FromObject(options);
                var request = new JObject
                {
                    ["audioPath"] = audio, ["outputDirectory"] = output, ["sourceChartPath"] = timing,
                    ["modelRoot"] = _settings.ModelRoot, ["modelId"] = model.Id, ["modelRevision"] = model.Revision,
                    ["ffmpegPath"] = _settings.FfmpegPath, ["requestedDevice"] = options.Device,
                    ["options"] = workerOptions, ["track"] = new JObject { ["Title"] = title, ["Artist"] = artist }
                };
                if (phraseActivity != null) request["phraseActivity"] = JObject.FromObject(phraseActivity);
                if (plugin.SupportsInlineModelSetup) request["licenseAccepted"] = _plugins.HasModelConsent(plugin, model);
                if (inferenceCache != null) request["cacheDirectory"] = inferenceCache;
                var result = await GenerateWithGameplayPriority(plugin, model, options.Device, request, workerOptions, progress, token);
                var chart = SafePath.Child(output, (string)result["chartPath"] ?? "", true);
                ChartValidation.Validate(chart, options);
                _validateChart?.Invoke(chart, options);
                if (Path.GetFileName(chart) != "notes.chart") File.Copy(chart, SafePath.Child(output, "notes.chart"), true);
            }
            finally
            {
                try { if (inferenceCache != null) TrimInferenceCache(inferenceCache, local: true); }
                finally
                {
                    Interlocked.Decrement(ref _activeJobs);
                    _generation.Release();
                }
            }
        }

        private async Task<JObject> GenerateWithGameplayPriority(PluginManifest plugin, ChartModel model,
            string selectedDevice, JObject request, JObject workerOptions, Action<string, double> progress, CancellationToken token)
        {
            var tracker = new GenerationProgress(plugin, workerOptions.ToObject<GenerationOptions>());
            void ReportGeneration(string detail, double fraction)
            {
                var update = tracker.Update(detail, fraction);
                progress?.Invoke(update.Detail, update.Fraction);
            }

            int remainingCpuOnly = 0;
            Task<JObject> Start(CancellationToken runToken) =>
                _plugins.InvokeGeneration(plugin, request, ReportGeneration, runToken,
                    () => Volatile.Write(ref remainingCpuOnly, 1));

            if (!model.Devices.Contains("cpu") || selectedDevice == "cpu") return await Start(token);
            if (_prioritizeGameplay?.Invoke() == true)
            {
                workerOptions[nameof(GenerationOptions.Device)] = "cpu";
                return await Start(token);
            }

            // A GPU command already running when gameplay starts can starve the renderer.
            // Switch that job to the CPU and reuse its audio and any completed preprocessing.
            using var gpuCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var gpu = Start(gpuCancellation.Token);
            while (!gpu.IsCompleted && _prioritizeGameplay != null)
            {
                await Task.WhenAny(gpu, Task.Delay(200, token));
                // The worker committed to CPU for the entire rest of this request.
                // The normal gameplay affinity limits and linked cancellation still apply.
                if (Volatile.Read(ref remainingCpuOnly) != 0) return await gpu;
                if (gpu.IsCompleted || token.IsCancellationRequested || !_prioritizeGameplay())
                {
                    token.ThrowIfCancellationRequested();
                    continue;
                }
                gpuCancellation.Cancel();
                try { return await gpu; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                ReportGeneration("Switched charting to CPU for gameplay", 0);
                workerOptions[nameof(GenerationOptions.Device)] = "cpu";
                return await Start(token);
            }
            return await gpu;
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

        internal static bool TryMoveVerifiedPackage(string package, string target, string video)
        {
            // Directory.Move publishes the already verified directory atomically
            // on the same volume. Never export scratch files left by a plugin.
            var names = new HashSet<string>(PackageFiles(video), StringComparer.Ordinal) { "metadata.json" };
            foreach (string entry in Directory.EnumerateFileSystemEntries(package))
                if (!names.Remove(Path.GetFileName(entry))) return false;
            if (names.Count != 0) return false;
            try
            {
                Directory.Move(package, target);
                return true;
            }
            catch (IOException) when (Directory.Exists(package) && !Directory.Exists(target))
            {
                // Shared libraries on another volume still need a verified copy.
                return false;
            }
        }

        private static void PublishSharedPackage(string package, string target, ImportJob job, CancellationToken token)
        {
            // All data is prepared privately. The destination may be on another filesystem.
            // A pending chart filename keeps the transfer invisible as a song to scanners.
            var incoming = SafePath.Child(Path.GetDirectoryName(target), ".incoming-" + job.Id);
            RemoveIncoming(incoming, job);
            token.ThrowIfCancellationRequested();
            if (TryMoveVerifiedPackage(package, target, job.VideoFile)) return;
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

        private static bool FinishSharedPublication(string target, ImportJob job)
        {
            var chart = SafePath.Child(target, "notes.chart");
            var pending = SafePath.Child(target, PendingChart);
            if (File.Exists(chart) || !File.Exists(pending)) return false;
            var marker = ReadMarker(target);
            if (marker?.Id != job.Id || marker.Track?.Identity != job.Track.Identity)
                throw new InvalidDataException("Pending export belongs to a different import.");
            VerifyCompleted(target, job.Fingerprint, PendingChart, marker);
            File.Move(pending, chart);
            return true;
        }

        public static void VerifyCompleted(string folder, string fingerprint) =>
            VerifyCompleted(folder, fingerprint, "notes.chart", ReadMarker(folder));

        private static void VerifyCompleted(string folder, string fingerprint, string chartName, ImportJob metadata)
        {
            ValidatePackageManifest(metadata, fingerprint);
            foreach (var name in PackageFiles(metadata.VideoFile))
                if (!metadata.Files.TryGetValue(name, out var hash) || SafePath.FileHash(SafePath.Child(folder, name == "notes.chart" ? chartName : name, true)) != hash)
                    throw new InvalidDataException("Cached song is incomplete or modified: " + name);
            ChartValidation.Validate(SafePath.Child(folder, chartName, true), metadata.Options);
        }
        private static void ValidatePackageManifest(ImportJob metadata, string fingerprint)
        {
            if (metadata == null || metadata.Fingerprint != fingerprint ||
                metadata.Files == null || metadata.Files.Count != 5 || !IsVideoFile(metadata.VideoFile))
                throw new InvalidDataException("Cached song fingerprint/manifest is invalid.");
        }

        private void Recover()
        {
            var recoveredTracks = new HashSet<string>();
            foreach (var file in Directory.EnumerateFiles(JobsRoot, "*.json"))
            {
                try
                {
                    SafePath.RejectLinks(file);
                    var job = JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(file));
                    if (job == null || !Regex.IsMatch(job.Id ?? "", "^[a-f0-9]{32}$") || Path.GetFileName(file) != job.Id + ".json") continue;
                    job.Track.Validate();
                    if (recoveredTracks.Contains(job.Track.Identity)) continue;
                    var target = SongTarget(job);
                    if (job.DiscardOnCancel && !Directory.Exists(target))
                    {
                        var workspace = SafePath.Child(JobsRoot, job.Id);
                        if (Directory.Exists(workspace)) { RejectTreeLinks(workspace); Directory.Delete(workspace, true); }
                        RemoveIncoming(SafePath.Child(Path.GetDirectoryName(target), ".incoming-" + job.Id), job);
                        RemoveInferenceCache(job.Id);
                        File.Delete(file);
                        continue;
                    }
                    if (Directory.Exists(target))
                    {
                        // Published packages already passed full verification.
                        // Startup only needs to check their ownership and required files.
                        if (job.Stage is ImportStage.Completed or ImportStage.Registration && job.UpdateOptions == null &&
                            File.Exists(SafePath.Child(target, "notes.chart")))
                        {
                            var marker = ReadMarker(target);
                            ValidatePackageManifest(marker, job.Fingerprint);
                            if (marker.Id != job.Id || marker.Track?.Identity != job.Track.Identity)
                                throw new InvalidDataException("Saved package belongs to a different import.");
                            foreach (var name in PackageFiles(marker.VideoFile))
                            {
                                if (!marker.Files.ContainsKey(name))
                                    throw new InvalidDataException("Cached song manifest is incomplete.");
                                SafePath.Child(target, name, true);
                            }

                            bool destinationChanged = job.SongDirectory != target;
                            job.SongDirectory = target;
                            PublishRecoveredJob(job, recoveredTracks, save: destinationChanged);
                            continue;
                        }

                        if (job.UpdateOptions != null && !TryFinishChartUpdate(job, target))
                        {
                            if (IsActive(job.Stage) || job.Stage == ImportStage.Queued)
                            {
                                job.Stage = ImportStage.Interrupted;
                                job.Error = "Chart update interrupted. Select Retry to continue from the saved audio.";
                            }
                            PublishRecoveredJob(job, recoveredTracks);
                            continue;
                        }
                        if (!FinishSharedPublication(target, job))
                            VerifyCompleted(target, job.Fingerprint);
                        job.SongDirectory = target;
                        if (job.Stage != ImportStage.Failed)
                        {
                            job.Stage = ImportStage.Registration;
                            job.ResumeOnOpen = false;
                        }
                    }
                    else if (job.Stage == ImportStage.Failed &&
                        job.Error?.StartsWith("YouTube requires authentication for this download.", StringComparison.Ordinal) == true)
                    {
                        // Older versions discarded the HTTP status. Don't infer a cause or start a new request.
                        job.Error = "YouTube declined the previous request. Choose Retry to check this video again.";
                    }
                    else if (job.ResumeOnOpen) { job.Stage = ImportStage.Interrupted; job.Error = ""; }
                    else if (IsActive(job.Stage) || job.Stage == ImportStage.Queued || job.Stage == ImportStage.Completed)
                    { job.Stage = ImportStage.Interrupted; job.Error = "Interrupted import: retry to resume download and restart generation."; }
                    PublishRecoveredJob(job, recoveredTracks);
                }
                catch (Exception) { /* Corrupt journals are retained for diagnosis, never executed or deleted. */ }
            }
        }

        private void PublishRecoveredJob(ImportJob job, HashSet<string> recoveredTracks, bool save = true)
        {
            if (save) Save(job);
            recoveredTracks.Add(job.Track.Identity);
            lock (_gate) _jobs.Add(job);
            Changed?.Invoke();
        }
        private static bool IsActive(ImportStage stage) => stage is ImportStage.ModelSetup or ImportStage.WaitingForChart ||
            stage >= ImportStage.Metadata && stage <= ImportStage.Registration;
        private static bool IsPending(ImportJob job) => job.ResumeOnOpen || job.Stage == ImportStage.Queued || IsActive(job.Stage);
        private void Transition(ImportJob job, ImportStage stage)
        {
            lock (_gate)
            {
                job.Stage = stage; job.Progress = 0; job.Detail = ""; job.LastProgressWrite = 0;
                Save(job);
                if (stage == ImportStage.Registration) Interlocked.Increment(ref _registrationRevision);
            }
            Changed?.Invoke();
        }
        private void Report(ImportJob job, double value, string detail = "", ImportStage? onlyStage = null)
        {
            lock (_gate)
            {
                var source = onlyStage ?? job.Stage;
                job.RecordProgress(source, value);
                if (source == job.Stage) job.Detail = detail;
                else if (source == ImportStage.Generation && job.Stage == ImportStage.Acquisition)
                    job.Detail = "Downloading video · " + detail;
                long now = Stopwatch.GetTimestamp();
                if (now - job.LastProgressWrite >= Stopwatch.Frequency * 2)
                {
                    Save(job); job.LastProgressWrite = now;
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
