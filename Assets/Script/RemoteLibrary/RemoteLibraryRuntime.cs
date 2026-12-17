using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Game;
using YARG.Core.Logging;
using YARG.Helpers;
using YARG.Settings;

namespace YARG.RemoteLibrary
{
    /// <summary>Application-scoped services. Song imports resume when the remote library opens.</summary>
    public sealed class RemoteLibraryRuntime
    {
        private static RemoteLibraryRuntime _instance;
        private static volatile bool _gameplayActive;
        internal static bool GameplayActive
        {
            get => _gameplayActive;
            set
            {
                if (_gameplayActive == value) return;
                _gameplayActive = value;
                WorkerProcess.FrameBudget.SetGameplay(value);
            }
        }
        internal static void ObserveGameplayFrame(double seconds) => WorkerProcess.FrameBudget.Observe(seconds);
        internal static RemoteLibraryRuntime Existing => _instance;
        internal static void StopForShutdown() => _instance?.Queue.PauseImports(shutdown: true);
        private bool _importsActivated;

        internal void ActivateImports()
        {
            if (_importsActivated) return;
            _importsActivated = true;
            Queue.ResumeImports();
        }
        internal static int ActiveImportJobs => _instance?.Queue.ActiveJobs ?? 0;
        public static RemoteLibraryRuntime Instance => _instance ??= new RemoteLibraryRuntime();
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        public RemoteLibrarySettings Settings { get; }
        public ChartPlugins Plugins { get; }
        public string BundledAdapterStatus { get; }
        public SongImportQueue Queue { get; }
        public IRemoteSearchProvider Search { get; }
        public AuthorizedVideoAcquisition Media { get; }
        private readonly string _settingsFile;
        private string _sharedSongFolderPreference;

        internal static void StartRecoveryForExistingLibrary()
        {
            if (!File.Exists(Path.Combine(PathHelper.PersistentDataPath, "remote-library.json"))) return;
            try { _ = Instance; }
            catch (Exception ex) { YargLogger.LogException(ex); }
        }

        public void SetSharedSongFolder(string folder)
        {
            Queue.SetSharedSongFolder(folder);
            _sharedSongFolderPreference = folder;
            Save();
        }

        private static string ResolveSharedSongFolder(string preference) =>
            preference == "" || SettingsManager.Settings.SongFolders.Contains(preference)
                ? preference : SettingsManager.Settings.SongFolders.FirstOrDefault() ?? "";
        public static string DefaultManagedSongsRoot
        {
            get
            {
                if (_instance != null) return Path.Combine(_instance.Settings.StorageRoot, "Songs");
                var config = Path.Combine(PathHelper.PersistentDataPath, "remote-library.json");
                try
                {
                    if (File.Exists(config))
                    {
                        var settings = JsonConvert.DeserializeObject<RemoteLibrarySettings>(File.ReadAllText(config));
                        if (settings != null && !string.IsNullOrWhiteSpace(settings.StorageRoot)) return Path.Combine(settings.StorageRoot, "Songs");
                    }
                }
                catch (Exception) { /* Runtime reports configuration errors when the remote source opens. */ }
                return Path.Combine(PathHelper.PersistentDataPath, "RemoteSongs", "Songs");
            }
        }
        private RemoteLibraryRuntime()
        {
            _settingsFile = Path.Combine(PathHelper.PersistentDataPath, "remote-library.json");
            Settings = File.Exists(_settingsFile)
                ? JsonConvert.DeserializeObject<RemoteLibrarySettings>(File.ReadAllText(_settingsFile))
                    ?? throw new InvalidDataException("Empty remote-library.json.")
                : new RemoteLibrarySettings();
            if (string.IsNullOrWhiteSpace(Settings.StorageRoot)) Settings.StorageRoot = Path.Combine(PathHelper.PersistentDataPath, "RemoteSongs");
            if (string.IsNullOrWhiteSpace(Settings.PluginRoot)) Settings.PluginRoot = Path.Combine(PathHelper.PersistentDataPath, "ChartPlugins");
            _sharedSongFolderPreference = Settings.SharedSongFolder;
            Settings.SharedSongFolder = ResolveSharedSongFolder(_sharedSongFolderPreference);
            if (string.IsNullOrWhiteSpace(Settings.ModelRoot)) Settings.ModelRoot = Path.Combine(PathHelper.PersistentDataPath, "ChartModels");
            Directory.CreateDirectory(Settings.PluginRoot); Directory.CreateDirectory(Settings.ModelRoot);
            Plugins = new ChartPlugins(Settings);
            var bundled = Path.Combine(PathHelper.StreamingAssetsPath, "ChartPlugins", "Autochart");
            try { BundledAdapterStatus = Plugins.SyncBundledAutochart(bundled); }
            catch (Exception ex)
            {
                BundledAdapterStatus = "Bundled Autochart update failed: " + ex.Message;
                YargLogger.LogException(ex);
            }
            if (Settings.Generation.PluginId == "org.yarg.autochart")
            {
                var adapter = Plugins.Discover().FirstOrDefault(plugin => plugin.Id == Settings.Generation.PluginId);
                var currentModel = adapter?.Models.FirstOrDefault(model => model.Id == "autochart.fretformer.v3-guitar-onnx");
                if (currentModel != null && Settings.AutochartDefaultsVersion == 0)
                {
                    if (Settings.Generation.ModelId is "autochart.fretformer.v1-onnx" or "autochart.fretformer.v2-onnx")
                    {
                        // V2 and V3 share the existing style controls; preserve explicit overrides.
                        var controls = Settings.Generation.ModelId == "autochart.fretformer.v2-onnx" ? Settings.Generation.Autochart : null;
                        Settings.Generation.SelectModel(adapter, currentModel);
                        Settings.Generation.Autochart = controls;
                    }
                    Settings.AutochartDefaultsVersion = 1;
                }
                else if (currentModel == null && adapter != null &&
                    (Settings.Generation.ModelId == "autochart.fretformer.v1-onnx" ||
                     !adapter.Models.Any(model => model.Id == Settings.Generation.ModelId)))
                {
                    var fallback = adapter.Models.FirstOrDefault(model => model.Id == "autochart.fretformer.v2-onnx");
                    if (fallback != null) Settings.Generation.SelectModel(adapter, fallback);
                }
            }
            Save();
            Search = new YouTubeMusicProvider(Http);
            Media = new AuthorizedVideoAcquisition(Settings);
            Queue = new SongImportQueue(Settings, Plugins, Media, ValidateChart, () => GameplayActive, startPaused: true);
        }
        public void Save()
        {
            var saved = JObject.FromObject(Settings);
            saved[nameof(RemoteLibrarySettings.SharedSongFolder)] = _sharedSongFolderPreference;
            SafePath.AtomicJson(_settingsFile, saved);
        }
        public static void ValidateChart(string path, GenerationOptions options)
        {
            var chart = SongChart.FromFile(ParseSettings.Default_Chart, path);
            foreach (var name in options.Instruments)
            {
                if (name == "drums")
                {
                    foreach (var difficulty in options.Difficulties)
                    {
                        var level = (Difficulty)Enum.Parse(typeof(Difficulty), difficulty, true);
                        if (!chart.FourLaneDrums.HasDifficulty(level) || chart.FourLaneDrums.GetDifficulty(level).IsEmpty)
                            throw new InvalidDataException("YARG could not load generated drums " + difficulty + " notes.");
                    }
                    continue;
                }
                var instrument = name switch
                {
                    "five-fret-guitar" => Instrument.FiveFretGuitar,
                    "five-fret-bass" => Instrument.FiveFretBass,
                    "five-fret-rhythm" => Instrument.FiveFretRhythm,
                    _ => throw new InvalidDataException("Native validation does not yet support this instrument: " + name)
                };
                foreach (var difficulty in options.Difficulties)
                {
                    var level = (Difficulty)Enum.Parse(typeof(Difficulty), difficulty, true);
                    var track = chart.GetFiveFretTrack(instrument);
                    if (!track.HasDifficulty(level) || track.GetDifficulty(level).IsEmpty)
                        throw new InvalidDataException("YARG could not load generated " + name + " " + difficulty + " notes.");
                }
            }
        }
    }
}
