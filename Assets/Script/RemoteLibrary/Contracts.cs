using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public sealed class RemoteTrack
    {
        public string Provider = "youtube-music";
        public string VideoId = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public string ArtworkUrl = "";
        public int DurationSeconds;
        public string Identity => Provider + ":" + VideoId;

        internal RemoteTrack Copy() => (RemoteTrack)MemberwiseClone();
        internal static bool IsVideoId(string value)
        {
            if (value?.Length != 11) return false;
            foreach (char character in value)
            {
                if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))
                    return false;
            }
            return true;
        }

        public void Validate()
        {
            if (Provider != "youtube-music" || !IsVideoId(VideoId))
                throw new InvalidDataException("Invalid source video identity.");
            if (string.IsNullOrWhiteSpace(Title)) throw new InvalidDataException("Track title is missing.");
        }
    }

    public sealed class SearchPage
    {
        public List<RemoteTrack> Tracks = new List<RemoteTrack>();
        public string Continuation;
    }

    public sealed class ChartModel
    {
        public string Id = "";
        public string Revision = "";
        public string Label = "";
        public string License = "";
        public string[] Instruments = Array.Empty<string>();
        public string[] Difficulties = Array.Empty<string>();
        public string[] InputFormats = Array.Empty<string>();
        public string[] Devices = Array.Empty<string>();
        public string Requirements = "";
        public int AutochartOptionsVersion;
        public string[] StyleKnobs = Array.Empty<string>();
        public bool SupportsSoloMarkers;
        public bool SupportsNps;
        public bool SupportsDifficultyProfiles;
        public bool SupportsPreciseTiming;
        public bool SupportsPhraseReview;
    }

    public sealed class CompatiblePluginRevision
    {
        public string Version = "";
        public string Digest = "";
    }

    public sealed class PluginManifest
    {
        public int ProtocolVersion;
        public string Id = "";
        public string Version = "";
        public string EntryPoint = "";
        public bool SupportsRuntimeInstall;
        public bool SupportsAutomaticModelInstall;
        public bool SupportsEarlyAudioGeneration;
        public bool SupportsPersistentCache;
        public bool SupportsInlineModelSetup;
        public bool SupportsImportedChartSync;
        [JsonIgnore] public bool CanInstallModelOnDemand => SupportsRuntimeInstall || SupportsAutomaticModelInstall;
        public ChartModel[] Models = Array.Empty<ChartModel>();
        public CompatiblePluginRevision[] CompatibleRevisions = Array.Empty<CompatiblePluginRevision>();
        [JsonIgnore] public string Directory;
        [JsonIgnore] public string Digest;
        public void Validate()
        {
            if (ProtocolVersion != 1) throw new InvalidDataException("Unsupported chart plugin protocol version.");
            if (!Regex.IsMatch(Id, "^[a-z][a-z0-9.-]{2,79}$") ||
                !Regex.IsMatch(Version, "^\\d+\\.\\d+\\.\\d+$"))
                throw new InvalidDataException("Invalid plugin id or semantic version.");
            SafePath.Child(Directory, EntryPoint, true);
            if (CompatibleRevisions == null || CompatibleRevisions.Length > 16 ||
                CompatibleRevisions.Any(r => r == null || !Regex.IsMatch(r.Version ?? "", "^\\d+\\.\\d+\\.\\d+$") ||
                    !Regex.IsMatch(r.Digest ?? "", "^[a-f0-9]{64}$")))
                throw new InvalidDataException("Invalid compatible plugin revisions.");
            if (Models == null || Models.Length == 0 || Models.Length > 32 || Models.Any(m => m == null) ||
                Models.Select(m => m.Id).Distinct().Count() != Models.Length)
                throw new InvalidDataException("Plugin must declare unique chart models.");
            foreach (var model in Models)
            {
                if (string.IsNullOrWhiteSpace(model.Id) || string.IsNullOrWhiteSpace(model.Revision) ||
                    model.Instruments == null || model.Instruments.Length == 0 ||
                    model.Difficulties == null || model.Difficulties.Length == 0 ||
                    model.InputFormats == null || model.InputFormats.Length == 0 || model.Devices == null ||
                    model.Difficulties.Any(d => !new[] { "easy", "medium", "hard", "expert" }.Contains(d)))
                    throw new InvalidDataException("Incomplete model capabilities.");
                if (model.AutochartOptionsVersion is 1 or 2 &&
                    (model.StyleKnobs == null || model.StyleKnobs.Length > 16 ||
                    model.StyleKnobs.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 40) ||
                    model.StyleKnobs.Distinct().Count() != model.StyleKnobs.Length))
                    throw new InvalidDataException("Invalid Autochart style capabilities.");
            }
        }
    }

    public sealed class GenerationOptions
    {
        public string PluginId = "org.yarg.autochart";
        public string ModelId = "autochart.fretformer.v3-guitar-onnx";
        public string[] Instruments = { "five-fret-guitar" };
        public string[] Difficulties = { "expert" };
        public string Device = "auto";
        public int Seed = -1;
        [JsonIgnore] public string SeedLabel => Seed == -1 ? "Random" : Seed.ToString();
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public AutochartGenerationOptions Autochart;

        internal GenerationOptions Copy()
        {
            var copy = (GenerationOptions)MemberwiseClone();
            copy.Instruments = (string[])Instruments?.Clone();
            copy.Difficulties = (string[])Difficulties?.Clone();
            copy.Autochart = Autochart?.Copy();
            return copy;
        }

        internal void ApplyModelDefaults(ChartModel model)
        {
            if (Seed == -1) Seed = new Random(Guid.NewGuid().GetHashCode()).Next(1, int.MaxValue);
            if (model.AutochartOptionsVersion is 1 or 2) Autochart ??= AutochartGenerationOptions.Defaults(model);
            if (model.AutochartOptionsVersion == 1 && Autochart != null) Autochart.GuidanceScale ??= 2.5;
        }

        public void ValidateFor(ChartModel model)
        {
            if (Instruments == null || Instruments.Length == 0 || Difficulties == null || Difficulties.Length == 0 ||
                Instruments.Any(i => !model.Instruments.Contains(i)) || Difficulties.Any(d => !model.Difficulties.Contains(d)) ||
                !model.InputFormats.Contains("audio/ogg") ||
                (model.Devices.Length > 0 && !model.Devices.Contains(Device)))
                throw new InvalidDataException("Model does not support the requested chart or device.");
            if (Seed < -1 || Seed >= int.MaxValue) throw new InvalidDataException("Seed must be random or between 0 and 2147483646.");
            Autochart?.ValidateFor(model);
        }

        public void SelectModel(PluginManifest plugin, ChartModel model)
        {
            if (PluginId != plugin.Id || ModelId != model.Id) Autochart = null;
            PluginId = plugin.Id;
            ModelId = model.Id;
            Instruments = Instruments.Intersect(model.Instruments).DefaultIfEmpty(model.Instruments[0]).ToArray();
            Difficulties = Difficulties.Intersect(model.Difficulties).DefaultIfEmpty(model.Difficulties[0]).ToArray();
            if (model.Devices.Length > 0 && !model.Devices.Contains(Device)) Device = model.Devices[0];
        }
    }

    public sealed class AutochartGenerationOptions
    {
        // Missing on legacy jobs, so their serialized fingerprints and explicit controls remain valid.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool AutoByDifficulty;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PreciseTiming;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool SkipPhraseReview;
        public double Temperature = 0.95;
        public double TopP = 0.98;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public double? GuidanceScale;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public double? Nps;
        public bool TimingSmoothing = true;
        public bool Solos = true;
        public bool ForceSolo;
        public SortedDictionary<string, int> Knobs = new SortedDictionary<string, int>(StringComparer.Ordinal);

        internal static AutochartGenerationOptions Defaults(ChartModel model) =>
            new() { AutoByDifficulty = model.SupportsDifficultyProfiles, PreciseTiming = model.SupportsPreciseTiming };

        [JsonIgnore]
        internal bool StandardExpert => Temperature == 0.95 && TopP == 0.98 && GuidanceScale == null &&
            Nps == null && TimingSmoothing && Solos && !ForceSolo && Knobs?.Count == 0;

        internal AutochartGenerationOptions Copy()
        {
            var copy = (AutochartGenerationOptions)MemberwiseClone();
            copy.Knobs = Knobs == null ? null : new SortedDictionary<string, int>(Knobs, StringComparer.Ordinal);
            return copy;
        }

        internal void ValidateFor(ChartModel model)
        {
            if (model.AutochartOptionsVersion is not (1 or 2) || (AutoByDifficulty && !model.SupportsDifficultyProfiles) ||
                (PreciseTiming && !model.SupportsPreciseTiming) ||
                (SkipPhraseReview && !model.SupportsPhraseReview) ||
                !(Temperature >= 0.05 && Temperature <= 2) || !(TopP >= 0.01 && TopP <= 1) ||
                (GuidanceScale.HasValue && !(GuidanceScale >= 1 && GuidanceScale <= 8)) ||
                (Nps.HasValue && (!model.SupportsNps || !(Nps >= 1 && Nps <= 12))) ||
                Knobs == null || model.StyleKnobs == null ||
                Knobs.Any(k => !model.StyleKnobs.Contains(k.Key) || k.Value < 0 || k.Value > 6) ||
                (ForceSolo && (!Solos || !model.SupportsSoloMarkers)) || (!Solos && !model.SupportsSoloMarkers))
                throw new InvalidDataException("Unsupported Autochart generation controls.");
        }
    }

    public enum VideoPreparationMode { Compatible, Native, Hardware }

    public sealed class RemoteLibrarySettings
    {
        public string PluginRoot = "";
        public string ModelRoot = "";
        public string StorageRoot = "";
        public string SharedSongFolder;
        public string NodePath = "node";
        public string YtDlpPath = "yt-dlp";
        public string YtDlpCookiesFile = "";
        public string FfmpegPath = "ffmpeg";
        public string FfprobePath = "ffprobe";
        public int VideoMaxHeight = 1080;
        public VideoPreparationMode VideoMode = VideoPreparationMode.Compatible;
        public bool PreviewPermissionConfirmed;
        [JsonProperty("PreviewOnHover")] public bool PreviewOnSelection = true;
        public bool DownloadPermissionConfirmed;
        public Dictionary<string, string> TrustedPlugins = new Dictionary<string, string>();
        public HashSet<string> DisabledPlugins = new HashSet<string>();
        public HashSet<string> AcceptedModelLicenses = new HashSet<string>();
        public GenerationOptions Generation = new GenerationOptions();
        // Explicit mapping to an authorized original file, never title/artist matching.
        public Dictionary<string, string> LocalVideos = new Dictionary<string, string>();
    }

    public static class SafePath
    {
        public static string Child(string root, string relative, bool mustExist = false)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
                throw new InvalidDataException("Expected a relative path.");
            root = Path.GetFullPath(root);
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Path escapes its managed directory.");
            RejectLinks(root);
            var current = root;
            foreach (var component in full.Substring(root.Length + 1).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, component);
                RejectLinks(current);
            }
            if (mustExist && !File.Exists(full)) throw new FileNotFoundException("Required file missing.", full);
            return full;
        }
        public static void RejectLinks(string path)
        {
            if ((File.Exists(path) || System.IO.Directory.Exists(path)) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Symbolic links are not allowed in managed paths.");
        }
        public static string Hash(string text)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
        public static string FileHash(string path)
        {
            using var sha = SHA256.Create();
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }
        public static void AtomicJson(string path, object value)
        {
            RejectLinks(path);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(value, Formatting.Indented));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
    }
}
