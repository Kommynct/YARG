using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.RemoteLibrary;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Song.Cache;
using YARG.Core.Venue;
using YARG.Helpers;
using YARG.Settings;

internal static class Program
{
    private static int _passed;
    private static string Root, Node;
    private static readonly CancellationToken Token = CancellationToken.None;
    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); _passed++; }
    private static void Reject(Action action, string message)
    { try { action(); } catch { Check(true, message); return; } throw new Exception("Did not reject: " + message); }
    private static async Task RejectAsync(Func<Task> action, string message)
    { try { await action(); } catch { Check(true, message); return; } throw new Exception("Did not reject: " + message); }
    private static async Task Main(string[] args)
    {
        Root = Path.GetFullPath(Environment.GetEnvironmentVariable("YARG_TEST_ROOT") ?? Path.Combine(Path.GetTempPath(), "yarg-remote-tests-" + Guid.NewGuid().ToString("N")));
        Node = Environment.GetEnvironmentVariable("YARG_NODE") ?? "node";
        Directory.CreateDirectory(Root);
        Console.WriteLine("Test artifacts: " + Root);
        if (args.Contains("--remote-only") || args.Contains("--remote-media-only"))
        {
            await RemoteImport(args.Contains("--remote-media-only"));
            return;
        }
        if (args.Contains("--queue-benchmark"))
        {
            await RealQueueBenchmark();
            return;
        }
        if (args.Contains("--real-only"))
        {
            await MakeVideo(Path.Combine(Root, "original.mkv"));
            await RealImport();
            if (Environment.GetEnvironmentVariable("YARG_REAL_LOCAL_SOURCE") is string source)
                await RealLocalChartGeneration(source);
            Console.WriteLine("Real inference integration passed.");
            return;
        }
        if (args.Contains("--live-only"))
        {
            using var liveHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
            var provider = new YouTubeMusicProvider(liveHttp);
            var livePage = await provider.Search("Creative Commons music", null, Token);
            Check(livePage.Tracks.Count > 0, "live YouTube Music video search and metadata parsing");
            Check(livePage.Tracks.All(t => t.VideoId.Length == 11), "live results preserve video ids");
            if (livePage.Continuation != null)
                Check((await provider.Search("Creative Commons music", livePage.Continuation, Token)).Tracks.Count > 0, "live search pagination");
            return;
        }
        await TestPathsAndProcesses();
        TestBundledAdapterUpdate();
        TestLocalChartMerge();
        TestImportProgress();
        TestMissingDifficultyActions();
        TestGameplayCpuBudget();
        TestSearch();
        await TestSearchResponseBounds();
        await TestLinkedVideo();
        await TestYouTubeRejections();
        await TestPreviewFallback();
        await TestSharedPreviewCancellation();
        var settings = CreatePlugin();
        await TestPlugins(settings);
        await TestOnDemandModelSetup(settings);
        await MakeVideo(Path.Combine(Root, "original.mkv"));
        await TestImports(settings);
        await TestPerSongOptions(settings);
        await TestLocalFretformerIntegration(settings);
        await TestCompatiblePluginUpgrade(settings);
        await TestImportCheckpoints(settings);
        await TestDownloadOverlap(settings);
        await TestParallelAcquisition(settings);
        await TestPauseAndResumeImports(settings);
        await TestGpuSwitch(settings);
        await TestGpuSwitch(settings, "auto");
        await TestGpuSwitch(settings, "auto", cpuOnly: true);
        await TestSharedImports(settings);
        TestDestinationSettings();
        await TestOffsetPreparation(settings);
        await TestEarlyAudioPreparation(settings);
        await TestLargeVideoPreparation(settings);
        await TestNativeVideoPreparation(settings);
        if (args.Contains("--real-import")) await RealImport();
        if (args.Contains("--live-search"))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
            var page = await new YouTubeMusicProvider(http).Search("Creative Commons music", null, Token);
            Check(page.Tracks.Count > 0, "live YouTube Music video search");
            if (page.Continuation != null) Check((await new YouTubeMusicProvider(http).Search("Creative Commons music", page.Continuation, Token)).Tracks.Count > 0, "live continuation");
        }
        Console.WriteLine("All " + _passed + " assertions passed.");
    }
    private static void TestBundledAdapterUpdate()
    {
        var root = Path.Combine(Root, "bundled-adapter-test");
        var settings = new RemoteLibrarySettings
        {
            PluginRoot = Path.Combine(root, "plugins"),
            ModelRoot = Path.Combine(root, "models")
        };
        var plugins = new ChartPlugins(settings);
        var bundled = Path.Combine(root, "bundled");
        Directory.CreateDirectory(bundled);
        var manifest = new PluginManifest
        {
            Id = "org.yarg.autochart", Version = "0.2.0", ProtocolVersion = 1, EntryPoint = "worker.cjs",
            Models = new[] { new ChartModel
            {
                Id = "test", Revision = "1", Label = "Test", License = "MIT",
                Instruments = new[] { "five-fret-guitar" }, Difficulties = new[] { "expert" },
                InputFormats = new[] { "audio/ogg" }, Devices = new[] { "cpu" }
            } }
        };
        var manifestPath = Path.Combine(bundled, "plugin.json");
        var workerPath = Path.Combine(bundled, "worker.cjs");
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest));
        File.WriteAllText(workerPath, "// old fixture");
        File.WriteAllText(Path.Combine(bundled, "LICENSE"), "fixture license");
        plugins.SyncBundledAutochart(bundled);
        var old = plugins.Discover().Single();
        Check(old.Version == "0.2.0", "fresh bundled adapter installed before discovery");
        plugins.SetTrust(old, true);
        var runtime = Path.Combine(old.Directory, "runtime");
        Directory.CreateDirectory(runtime);
        Directory.CreateDirectory(settings.ModelRoot);
        File.WriteAllText(Path.Combine(runtime, "keep"), "runtime");
        File.WriteAllText(Path.Combine(settings.ModelRoot, "weights"), "weights");
        manifest.Version = "0.4.1";
        manifest.CompatibleRevisions = new[] { new CompatiblePluginRevision { Version = old.Version, Digest = old.Digest } };
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest));
        File.WriteAllText(workerPath, "// new fixture");
        var status = plugins.SyncBundledAutochart(bundled);
        var next = plugins.Discover().Single();
        Check(next.Version == "0.4.1" && status.Contains("0.2.0") &&
            File.ReadAllText(Path.Combine(next.Directory, "worker.cjs")) == "// new fixture",
            "known bundled adapter upgrades automatically");
        Check(!plugins.IsTrusted(next) && File.ReadAllText(Path.Combine(runtime, "keep")) == "runtime" &&
            File.ReadAllText(Path.Combine(settings.ModelRoot, "weights")) == "weights",
            "upgrade preserves runtime and weights without transferring execution trust");
        plugins.SetTrust(next, true);
        Check(plugins.SyncBundledAutochart(bundled) == null && plugins.IsTrusted(plugins.Discover().Single()),
            "same bundled adapter is not rewritten or disabled");
        var names = new[] { "LICENSE", "worker.cjs", "plugin.json" };
        var previousFiles = names.ToDictionary(name => name, name => SafePath.FileHash(Path.Combine(next.Directory, name)));
        manifest.Version = "0.4.2";
        manifest.CompatibleRevisions = new[] { new CompatiblePluginRevision { Version = next.Version, Digest = next.Digest } };
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest));
        File.WriteAllText(workerPath, "// next fixture");
        var targetDigest = SafePath.Hash(File.ReadAllText(manifestPath) + SafePath.FileHash(workerPath));
        var receipt = Path.Combine(next.Directory, ".bundled-update.json");
        SafePath.AtomicJson(receipt, new
        {
            PreviousVersion = next.Version, PreviousDigest = next.Digest,
            PreviousFiles = previousFiles, TargetDigest = targetDigest
        });
        File.Copy(workerPath, Path.Combine(next.Directory, "worker.cjs"), true);
        Check(plugins.Discover().Count == 0, "partially updated adapter is not discoverable or executable");
        plugins.SyncBundledAutochart(bundled);
        var recovered = plugins.Discover().Single();
        Check(recovered.Digest == targetDigest && !File.Exists(receipt) && !plugins.IsTrusted(recovered),
            "interrupted adapter replacement resumes before discovery");
        File.AppendAllText(Path.Combine(recovered.Directory, "worker.cjs"), "\n// user modification");
        var custom = plugins.Discover().Single();
        manifest.Version = "0.4.3";
        manifest.CompatibleRevisions = new[] { new CompatiblePluginRevision { Version = recovered.Version, Digest = recovered.Digest } };
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest));
        File.WriteAllText(workerPath, "// newer fixture");
        Check(plugins.SyncBundledAutochart(bundled).Contains("Custom adapter preserved") &&
            plugins.Discover().Single().Digest == custom.Digest,
            "customized adapter is not silently overwritten");
        manifest.Version = "0.2.0";
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest));
        Check(plugins.SyncBundledAutochart(bundled) == null && plugins.Discover().Single().Digest == custom.Digest,
            "older app builds do not downgrade a newer installed adapter");
    }

    private static async Task TestLocalFretformerIntegration(RemoteLibrarySettings settings)
    {
        var isolated = JsonConvert.DeserializeObject<RemoteLibrarySettings>(JsonConvert.SerializeObject(settings));
        isolated.StorageRoot = Path.Combine(Root, "local-generation-state");
        isolated.PluginRoot = Path.Combine(Root, "local-generation-plugins");
        var directory = Path.Combine(isolated.PluginRoot, "autochart");
        Directory.CreateDirectory(directory);
        var original = new ChartPlugins(settings).Discover().Single();
        original.Id = "org.yarg.autochart";
        original.SupportsImportedChartSync = true;
        original.SupportsPersistentCache = true;
        original.Models[0].Difficulties = new[] { "easy", "medium", "hard", "expert" };
        File.WriteAllText(Path.Combine(directory, "plugin.json"), JsonConvert.SerializeObject(original));
        File.WriteAllText(Path.Combine(directory, "worker.cjs"), @"
const fs=require('fs'),path=require('path');let s='';process.stdin.on('data',x=>s+=x);process.stdin.on('end',()=>{
const r=JSON.parse(s),p=r.params,send=x=>console.log(JSON.stringify({protocolVersion:1,id:r.id,...x}));
if(r.method==='generate'){
const timing=fs.readFileSync(p.sourceChartPath,'utf8');
if(!p.cacheDirectory){send({type:'error',message:'persistent cache missing'});return;}
const cache=path.join(p.cacheDirectory,'fixture-runs');
fs.appendFileSync(cache,'1');
if(p.options.Seed===998){send({type:'error',message:'fixture failure'});return;}
// Core's fast scanner can skip the next section after a single-note track.
const notes=p.options.Difficulties.map(d=>'['+d[0].toUpperCase()+d.slice(1)+'Single]\n{\n 480 = N '+(p.options.Seed%3)+' 0\n'+(p.options.Seed===997?'':' 960 = N 2 0\n 1440 = N 3 0\n')+'}\n');
fs.writeFileSync(path.join(p.outputDirectory,'notes.chart'),timing+notes.join(''));
send({type:'result',result:{chartPath:'notes.chart'}});return;}
send({type:'error',message:'unsupported'});
});");
        var plugins = new ChartPlugins(isolated);
        var plugin = plugins.Discover().Single();
        plugins.SetTrust(plugin, true);
        var queue = new SongImportQueue(isolated, plugins, new AuthorizedVideoAcquisition(isolated), RemoteLibraryRuntime.ValidateChart);
        var songs = Path.Combine(Root, "local-generation-songs");
        var folder = Path.Combine(songs, "manual");
        Directory.CreateDirectory(folder);
        var chart = Path.Combine(folder, "notes.chart");
        const string manual = "[Song]\n{\n Resolution = 480\n}\n[SyncTrack]\n{\n 0 = B 120000\n}\n[Events]\n{\n}\n[ExpertSingle]\n{\n 480 = N 4 0\n 960 = N 2 0\n 1440 = N 1 0\n 1920 = N 3 0\n 2400 = N 0 0\n}\n";
        File.WriteAllText(chart, manual);
        File.WriteAllText(Path.Combine(folder, "song.ini"), "[song]\nname = Manual fixture\nartist = Test\ncharter = Human\nsong_length = 8000\n");
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-i", Path.Combine(Root, "original.mkv"),
            "-vn", "-c:a", "libvorbis", Path.Combine(folder, "song.ogg") }, folder, null, null, Token, 60);
        YARG.Core.Song.SongEntry ScanLocal()
        {
            var badSongs = Path.Combine(Root, "local-badsongs.txt");
            var entries = CacheHandler.RunScan(false, Path.Combine(Root, Guid.NewGuid().ToString("N") + ".bin"),
                badSongs, false, new List<string> { songs }).Entries.Values.SelectMany(group => group).ToArray();
            if (entries.Length != 1) throw new InvalidDataException("Local scan returned " + entries.Length + " songs. " +
                (File.Exists(badSongs) ? File.ReadAllText(badSongs) : "No bad-song report."));
            return entries[0];
        }
        var song = ScanLocal();
        Check(LocalChartGeneration.Available(song).SequenceEqual(new[] { "easy", "medium", "hard" }), "manual Expert song exposes all missing lower difficulties");
        Check(LocalChartGeneration.Missing(song).SequenceEqual(new[] { "easy", "medium", "hard" }),
            "selector offers missing levels without changing the playable difficulty set");
        var options = new GenerationOptions { PluginId = plugin.Id, ModelId = plugin.Models[0].Id,
            Device = "cpu", Seed = 12345, Difficulties = new[] { "easy", "hard" } };
        var audioHash = SafePath.FileHash(Path.Combine(folder, "song.ogg"));
        await LocalChartGeneration.Generate(song, options, queue, isolated, plugins, null, Token);
        song = ScanLocal();
        Check(LocalChartGeneration.Badge(song) == "[AI+] " &&
            LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Easy) &&
            !LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Expert),
            "rescanned mixed chart identifies only generated difficulties");
        Check(LocalChartGeneration.Missing(song).SequenceEqual(new[] { "medium" }),
            "generated playable levels disappear from missing difficulty offers");
        Check(File.ReadAllText(chart).StartsWith(manual, StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(folder, ".yarg-original.chart.bak")) == manual &&
            SafePath.FileHash(Path.Combine(folder, "song.ogg")) == audioHash,
            "local inference preserves manual chart, original backup and audio");
        var saved = LocalChartGeneration.SavedOptions(song, "easy");
        saved.Seed = 12346;
        await LocalChartGeneration.Generate(song, saved, queue, isolated, plugins, null, Token);
        song = ScanLocal();
        Check(LocalChartGeneration.SavedOptions(song, "easy").Seed == 12346 &&
            LocalChartGeneration.SavedOptions(song, "hard").Seed == 12345 &&
            File.ReadAllText(chart).StartsWith(manual, StringComparison.Ordinal),
            "local regeneration changes only chosen generated difficulty settings");
        Check(File.ReadAllText(Path.Combine(isolated.StorageRoot, "LocalInferenceCache", audioHash, "fixture-runs")) == "11",
            "local regeneration reuses the content-addressed inference workspace");
        var hash = SafePath.FileHash(chart);
        saved.Seed = 998;
        await RejectAsync(() => LocalChartGeneration.Generate(song, saved, queue, isolated, plugins, null, Token),
            "failed local generation rejected");
        Check(SafePath.FileHash(chart) == hash, "failed local regeneration retains existing playable chart");
        saved.Seed = 997;
        var marker = Path.Combine(folder, ".yarg-generated-difficulties.json");
        var markerHash = SafePath.FileHash(marker);
        try
        {
            await LocalChartGeneration.Generate(song, saved, queue, isolated, plugins, null, Token);
            throw new Exception("Scanner visibility regression was not rejected.");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.Message.Contains("scanner would hide an existing"), "one-note regeneration caught by real candidate scanner");
        }
        Check(SafePath.FileHash(chart) == hash && SafePath.FileHash(marker) == markerHash &&
            LocalChartGeneration.Missing(ScanLocal()).SequenceEqual(new[] { "medium" }),
            "scanner failure retains all playable difficulties and provenance");
        File.AppendAllText(chart, "\n");
        song = ScanLocal();
        Check(LocalChartGeneration.HasUnverifiedProvenance(song) && LocalChartGeneration.Available(song).Length == 0,
            "external chart modification invalidates provenance and prevents destructive replacement");

        File.Delete(Path.Combine(folder, ".yarg-generated-difficulties.json"));
        File.Delete(Path.Combine(folder, ".yarg-original.chart.bak"));
        var mediumOnly = manual.Replace("[ExpertSingle]", "[MediumSingle]");
        File.WriteAllText(chart, mediumOnly);
        song = ScanLocal();
        Check(LocalChartGeneration.Missing(song).SequenceEqual(new[] { "easy", "hard", "expert" }),
            "selector offers missing higher and lower difficulties around a manual Medium chart");
        options.Difficulties = new[] { "expert" };
        await LocalChartGeneration.Generate(song, options, queue, isolated, plugins, null, Token);
        song = ScanLocal();
        Check(File.ReadAllText(chart).StartsWith(mediumOnly, StringComparison.Ordinal) &&
            LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Expert) &&
            !LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Medium) &&
            LocalChartGeneration.Missing(song).SequenceEqual(new[] { "easy", "hard" }),
            "higher difficulty becomes playable and AI-marked while the manual lower track is preserved");
    }

    private static void TestGameplayCpuBudget()
    {
        var budget = new GameplayCpuBudget();
        var cores = Enumerable.Range(0, 12).Select(i => new[] { i, i + 12 }).ToArray();
        var menuChart = GameplayCpuBudget.Allocate(cores, 0, false);
        var menuMedia = GameplayCpuBudget.Allocate(cores, 0, true);
        Check(menuChart.Length == 18 && menuMedia.Length == 6 && !menuChart.Intersect(menuMedia).Any(),
            "idle charting uses spare physical cores without overlapping media workers");
        budget.SetGameplay(true);
        var limited = GameplayCpuBudget.Allocate(cores, budget.Level, false);
        Check(limited.Length == 2 && limited[1] - limited[0] == 12,
            "gameplay starts with one entire physical core including SMT sibling");
        for (int i = 0; i < 300; i++) budget.Observe(1.0 / 60);
        Check(budget.Level == 3 && GameplayCpuBudget.Allocate(cores, budget.Level, false).Length == 6,
            "sustained sixty FPS allows more charting cores");
        for (int i = 0; i < 50; i++) budget.Observe(0.025);
        Check(budget.Level == 1, "sustained missed frame deadlines tighten the charting budget");
        budget.SetGameplay(false);
        Check(budget.Level == 0, "leaving gameplay restores the full menu budget");
    }

    private static void TestMissingDifficultyActions()
    {
        var job = new ImportJob { Stage = ImportStage.Completed,
            Options = new GenerationOptions { Difficulties = new[] { "expert" } } };
        Check(job.ActionForMissingDifficulty("hard") == MissingDifficultyAction.Generate &&
            job.ActionForMissingDifficulty("expert") == MissingDifficultyAction.Refresh,
            "inline actions distinguish missing levels from saved chart entries awaiting refresh");
        job.UpdateOptions = new GenerationOptions { Difficulties = new[] { "expert", "hard" } };
        job.Stage = ImportStage.Generation;
        Check(job.ActionForMissingDifficulty("hard") == MissingDifficultyAction.Generating &&
            job.ActionForMissingDifficulty("easy") == MissingDifficultyAction.Busy,
            "inline offers distinguish active generation from another busy difficulty");
        job.Stage = ImportStage.Failed;
        Check(job.ActionForMissingDifficulty("hard") == MissingDifficultyAction.Retry &&
            job.ActionForMissingDifficulty("easy") == MissingDifficultyAction.Resolve,
            "failed chart updates expose retry or explicit resolution without replacing saved notes");
        job.Stage = ImportStage.Completed;
        job.UpdateOptions = null;
        Check(job.ActionForMissingDifficulty("hard") == MissingDifficultyAction.Generate,
            "cancelled update returns to an ordinary generation offer");
    }

    private static void TestImportProgress()
    {
        var job = new ImportJob { Stage = ImportStage.Acquisition };
        job.ResetProgress();
        job.RecordProgress(ImportStage.Acquisition, 1);
        job.Stage = ImportStage.Preparation;
        job.RecordProgress(ImportStage.Preparation, 0.4);
        Check(job.OverallPercent == 30, "overall progress includes acquisition and partial media preparation");
        job.Stage = ImportStage.Generation;
        job.RecordProgress(ImportStage.Generation, 0.5);
        double before = job.OverallProgress;
        job.RecordProgress(ImportStage.Preparation, 0.8);
        Check(job.OverallProgress > before, "overlapping video preparation contributes during inference");
        before = job.OverallProgress;
        job.RecordProgress(ImportStage.Generation, 0.1);
        job.RecordProgress(ImportStage.Preparation, double.NaN);
        Check(job.OverallProgress == before, "fallback and invalid progress cannot move overall progress backwards");
        job.RecordProgress(ImportStage.Generation, 1);
        before = job.OverallProgress;
        job.Stage = ImportStage.Preparation;
        Check(job.OverallProgress == before, "finishing inference before video does not reset total progress");
        job.RecordProgress(ImportStage.Preparation, 1);
        job.Stage = ImportStage.Packaging;
        Check(job.OverallPercent == 94, "packaging is below completion");
        job.Stage = ImportStage.Registration;
        Check(job.OverallPercent == 98, "registration is below completion");
        job.Stage = ImportStage.Completed;
        Check(job.OverallPercent == 100 && !job.ShowsProgress, "only registered imports reach 100 percent");
        job.UpdateOptions = new GenerationOptions();
        job.Stage = ImportStage.Queued;
        job.ResetProgress();
        Check(job.OverallPercent == 0, "new chart-only update resets progress without counting skipped media");
        job.Stage = ImportStage.Generation;
        job.RecordProgress(ImportStage.Generation, 0.5);
        Check(job.OverallPercent == 47, "chart-only update allocates its progress to charting");
        job.Stage = ImportStage.Failed;
        Check(!job.ShowsProgress, "failed imports do not display an active progress bar");

        var download = new AuthorizedVideoAcquisition.DownloadProgress();
        double video = download.Update("Video", 1);
        double audio = download.Update("Audio", 0.5);
        Check(video < audio && audio < 0.95 && download.Update("Combining audio and video", 0) == 0.95,
            "separate video and audio downloads advance a shared acquisition estimate");

        var tracker = new GenerationProgress(new PluginManifest { Id = "org.yarg.autochart" },
            new GenerationOptions { Difficulties = new[] { "easy", "hard" } });
        var setup = tracker.Update("downloading", 0.5);
        Check(setup.Detail == "Downloading chart model" && setup.Fraction == 0.05,
            "model download progress appears within the charting phase");
        var parallel = new GenerationProgress(new PluginManifest { Id = "org.yarg.autochart" },
            new GenerationOptions { Difficulties = new[] { "expert" } });
        var half = parallel.Update("expert: analysis (WebGPU) 50%", 0);
        var end = parallel.Update("expert: analysis (WebGPU) 100%", 0);
        var notes = parallel.Update("expert: transcription (WebGPU) 20%", 0.2);
        Check(half.Detail == "Expert: analysis (WebGPU)" && half.Fraction > 0.25 &&
            half.Fraction < end.Fraction && end.Fraction < notes.Fraction &&
            notes.Detail == "Expert: transcription (WebGPU)", "parallel analysis and transcription keep the active device visible");
        double separation = tracker.Update("easy: demucs (cpu)", 0).Fraction;
        double timing = tracker.Update("easy: timing", 0).Fraction;
        var transcription = tracker.Update("easy: transcription 60%", 0.3);
        Check(separation < timing && timing < transcription.Fraction && transcription.Detail == "Easy: transcription" &&
            transcription.Fraction < 0.55, "Autochart stages advance batch progress with no duplicate percentage");
        Check(tracker.Update("easy: transcription (cpu)", 0).Fraction == transcription.Fraction,
            "stage labels without fractions do not reset transcription progress");
        double first = tracker.Update("easy: completed", 0.5).Fraction;
        double second = tracker.Update("hard: timing [cached]", 0.5).Fraction;
        Check(first < second && tracker.Update("hard: completed", 1).Fraction < 1,
            "cached preprocessing and additional difficulties advance before host validation");
    }

    private static void TestLocalChartMerge()
    {
        const string original = "[Song]\n{\n  Resolution = 480\n  Offset = 0\n}\n[SyncTrack]\n{\n  0 = B 120000\n  960 = B 90000\n}\n[Events]\n{\n  0 = E \"section intro\"\n}\n[ExpertSingle]\n{\n  480 = N 3 120\n  960 = N 2 0\n}\n";
        var options = new GenerationOptions { Difficulties = new[] { "easy" },
            Autochart = new AutochartGenerationOptions { AutoByDifficulty = true } };
        var review = new ChartModel { SupportsPhraseReview = true, SupportsDifficultyProfiles = true, AutochartOptionsVersion = 2 };
        const string extras = "480 = N 0 120\n  480 = N 3 120\n  480 = N 6 0\n  600 = S 2 50\n  720 = N 7 0";
        var activity = LocalChartGeneration.PhraseActivity(original.Replace("480 = N 3 120", extras), options, review);
        Check(activity.Count == 1 && activity["expert"].SequenceEqual(new[] { 0, 2, 1 }),
            "phrase review sends beat counts only and ignores technique markers, phrases and chord duplicates");
        options.Difficulties = new[] { "expert" };
        Check(LocalChartGeneration.PhraseActivity(original, options, review) == null, "omit levels being replaced");
        options.Difficulties = new[] { "easy" };
        options.Autochart.AutoByDifficulty = false;
        Check(LocalChartGeneration.PhraseActivity(original, options, review) == null, "manual mode omits phrase activity");
        options.Autochart.AutoByDifficulty = true;
        Check(JObject.FromObject(options.Autochart)["SkipPhraseReview"] == null, "legacy fingerprints omit default phrase checks");
        options.Autochart.SkipPhraseReview = true;
        Check(options.Copy().Autochart.SkipPhraseReview && LocalChartGeneration.PhraseActivity(original, options, review) == null,
            "disabling phrase checks persists and omits saved activity");
        options.Autochart.ValidateFor(review);
        review.SupportsPhraseReview = false;
        Reject(() => options.Autochart.ValidateFor(review), "cannot configure phrase checks with older adapters");
        var timing = LocalChartGeneration.TimingSnapshot(original, 0.125);
        var savedTiming = LocalChartGeneration.TimingSnapshot(original.Replace("Offset = 0", "Offset = 0.125"));
        Check(savedTiming == timing && !savedTiming.Contains("Single]") && !savedTiming.Contains("[Events]"),
            "download additions inherit saved tempo and offset without conditioning on existing notes");
        var generated = timing + "[EasySingle]\n{\n  480 = N 0 0\n}\n[HardSingle]\n{\n  480 = N 3 120\n}\n";
        var merged = LocalChartGeneration.Merge(original, timing, generated, new[] { "easy", "hard" }, Array.Empty<string>());
        Check(merged.StartsWith(original, StringComparison.Ordinal) && merged.Contains("[EasySingle]") &&
            merged.Contains("[HardSingle]"), "Fretformer merge appends only requested sections and preserves original chart bytes");
        var path = Path.Combine(Root, "local-merge.chart");
        File.WriteAllText(path, merged);
        RemoteLibraryRuntime.ValidateChart(path, new GenerationOptions { Difficulties = new[] { "easy", "hard", "expert" } });
        Check(true, "local merge loads all manual and generated difficulties in real YARG.Core");
        var updated = LocalChartGeneration.Merge(merged, timing, generated.Replace("480 = N 0 0", "960 = N 1 0"),
            new[] { "easy" }, new[] { "easy", "hard" });
        Check(updated.StartsWith(original, StringComparison.Ordinal) && updated.Contains("960 = N 1 0") &&
            updated.Split(new[] { "[EasySingle]" }, StringSplitOptions.None).Length == 2,
            "regenerating one generated difficulty preserves the manual chart and other generated sections");
        Reject(() => LocalChartGeneration.Merge(original, timing, generated + "[ExpertSingle]\n{\n  480 = N 0 0\n}\n",
            new[] { "expert" }, Array.Empty<string>()), "manual difficulty replacement rejected");
        Reject(() => LocalChartGeneration.Merge(original, timing, generated.Replace("90000", "95000"),
            new[] { "easy" }, Array.Empty<string>()), "different timing map rejected");
        Reject(() => LocalChartGeneration.Merge(original, timing, generated.Replace("0.125", "0.250"),
            new[] { "easy" }, Array.Empty<string>()), "different audio offset rejected");
        Reject(() => LocalChartGeneration.TimingSnapshot(original.Replace("960 = B 90000", "960 = A 1000000"), 0),
            "unsupported source timing anchors rejected rather than guessed");
    }

    private static async Task TestPathsAndProcesses()
    {
        Reject(() => SafePath.Child(Root, "../escape"), "path traversal rejected");
        Reject(() => SafePath.Child(Root, "/etc/passwd"), "absolute plugin paths rejected");
        Reject(() => new RemoteTrack { VideoId = "../invalid", Title = "x" }.Validate(), "invalid video identity rejected");
        var echo = Path.Combine(Root, "echo.cjs");
        File.WriteAllText(echo, "console.log(JSON.stringify(process.argv.slice(2))); ");
        var values = new[] { "spaces and 'quotes'", "double\"quote", "trailing\\", "$(touch nope)", "`noop`", "\\\"" };
        var output = await WorkerProcess.Run(Node, new[] { echo }.Concat(values), Root, null, null, Token, 10);
        Check(JArray.Parse(output).Select(t => (string)t).SequenceEqual(values), "process arguments remain literal, including shell syntax and quotes");
        // The first read ends three bytes into a four-byte scalar. The next
        // 4096 bytes produce 4097 UTF-16 units including the surrogate pair.
        string boundary = new string('a', 4093) + "🎸" + new string('b', 4095);
        using (var pipe = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(boundary)))
        {
            string delivered = null;
            var tail = await WorkerProcess.ReadLines(pipe, line => delivered = line, Token);
            Check(delivered == boundary && tail == boundary, "worker UTF-8 survives a full buffer after a partial scalar");
        }
        using (var pipe = new MemoryStream(new byte[] { 65, 0xf0, 0x9f }))
            Check(await WorkerProcess.ReadLines(pipe, null, Token) == "A\uFFFD", "truncated UTF-8 is not silently dropped");
        double progress = 0;
        await WorkerProcess.Run(Node, new[] { "-e", "console.error('yarg-download|vp9|none|1024|4096|NA');" },
            Root, null, null, Token, onErrorLine: line =>
            {
                if (AuthorizedVideoAcquisition.TryReadDownloadProgress(line, out var label, out var fraction) && label == "Video") progress = fraction;
            });
        Check(progress == 0.25, "yt-dlp progress on stderr reaches the import UI with a real percentage");
        Check(AuthorizedVideoAcquisition.TryReadDownloadProgress("yarg-download|none|opus|1048576|NA|NA", out var detail, out var unknown) &&
            detail == "Audio 1.0 MiB" && unknown == 0, "downloads with unknown size still report transferred bytes");
        var firstFrames = new TaskCompletionSource<int>();
        var audioBytes = new List<byte>();
        var preview = WorkerProcess.Run(Node, new[] { "-e",
            "process.stdout.write(Buffer.from([0,1,2]));setTimeout(()=>process.stdout.write(Buffer.from([3,4,5,6,7,8])),100);setTimeout(()=>process.stdout.write(Buffer.from([9,10,11,12,13,14,15])),800);"
        }, Root, null, null, Token, 10, audioFrameSize: sizeof(float) * AuthorizedVideoAcquisition.PreviewChannels,
            onAudioFrames: (buffer, length) =>
        {
            audioBytes.AddRange(buffer.Take(length));
            firstFrames.TrySetResult(length);
        });
        Check(await Task.WhenAny(firstFrames.Task, Task.Delay(3000)) == firstFrames.Task && await firstFrames.Task == 8 && !preview.IsCompleted,
            "preview delivers the first complete stereo frame before the decoder exits");
        await preview;
        Check(audioBytes.SequenceEqual(Enumerable.Range(0, 16).Select(i => (byte)i)), "streamed preview preserves audio across partial pipe reads");
        Check(AuthorizedVideoAcquisition.IsPreviewMediaUrl(new Uri("https://rr1.googlevideo.com/videoplayback")) &&
            !AuthorizedVideoAcquisition.IsPreviewMediaUrl(new Uri("https://rr1.googlevideo.com.example.org/videoplayback")) &&
            !AuthorizedVideoAcquisition.IsPreviewMediaUrl(new Uri("http://rr1.googlevideo.com/videoplayback")), "preview accepts only the expected HTTPS media origin");
        var bundledPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
        var hostPath = Environment.GetEnvironmentVariable("YARG_APPIMAGE_HOST_LIBRARY_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", "/bundled/appimage/lib");
            Environment.SetEnvironmentVariable("YARG_APPIMAGE_HOST_LIBRARY_PATH", "/host/lib");
            var childPath = await WorkerProcess.Run(Node, new[] { "-p", "process.env.LD_LIBRARY_PATH" }, Root, null, null, Token, 10);
            Check(childPath.Trim() == "/host/lib", "AppImage workers use the original host library path");
        }
        finally
        {
            Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", bundledPath);
            Environment.SetEnvironmentVariable("YARG_APPIMAGE_HOST_LIBRARY_PATH", hostPath);
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                WorkerProcess.ResolveExecutable("nice");
                WorkerProcess.ResolveExecutable("taskset");
                // Niceness is per-thread on Linux. A different Node process may
                // have been launched by a different thread or reprioritized by the desktop.
                var stat = File.ReadAllText("/proc/thread-self/stat");
                int inherited = int.Parse(stat.Substring(stat.LastIndexOf(')') + 2).Split(' ')[16], CultureInfo.InvariantCulture);
                var priority = await WorkerProcess.Run("nice", Array.Empty<string>(), Root, null, null, Token, 10, background: true);
                int backgroundPriority = int.Parse(priority, CultureInfo.InvariantCulture);
                Check(backgroundPriority >= Math.Min(inherited + 12, 19),
                    $"Linux worker reduces priority from its launching thread (nice {inherited} to {backgroundPriority})");

                WorkerProcess.FrameBudget.SetGameplay(true);
                try
                {
                    var scheduling = await WorkerProcess.Run(Node, new[] { "-p", "require('node:os').availableParallelism()" },
                        Root, null, null, Token, 10, background: true, limitCpu: true);
                    int allowedCpus = int.Parse(scheduling, CultureInfo.InvariantCulture);
                    Check(allowedCpus is > 0 and <= 4,
                        $"Linux chart worker has a bounded gameplay CPU set ({allowedCpus} CPUs)");
                }
                finally { WorkerProcess.FrameBudget.SetGameplay(false); }
            }
            catch (FileNotFoundException) { }
        }
        File.WriteAllText(echo, "process.stdout.write('x'.repeat(1024*1024+1)); setInterval(()=>{},1000);");
        await RejectAsync(() => WorkerProcess.Run(Node, new[] { echo }, Root, null, null, Token, 10), "oversized worker output rejected promptly");
        File.WriteAllText(echo, "console.log('ready'); setInterval(()=>{},1000);");
        var ready = new TaskCompletionSource<bool>();
        using (var streamingCancel = new CancellationTokenSource())
        {
            var streaming = WorkerProcess.Run(Node, new[] { echo }, Root, null, line => ready.TrySetResult(true), streamingCancel.Token);
            Check(await Task.WhenAny(ready.Task, Task.Delay(2000)) == ready.Task && !streaming.IsCompleted, "progress delivered before worker exits");
            streamingCancel.Cancel();
            await RejectAsync(() => streaming, "streaming worker can be cancelled");
        }
        File.WriteAllText(echo, "setInterval(()=>{},1000);");
        using var cancel = new CancellationTokenSource(150);
        await RejectAsync(() => WorkerProcess.Run(Node, new[] { echo }, Root, null, null, cancel.Token), "worker cancellation terminates process");
        await RejectAsync(() => WorkerProcess.Run(Node, new[] { echo }, Root, null, null, Token, 1), "worker timeout terminates process");
    }
    private sealed class LinkedVideoResponse : HttpMessageHandler
    {
        public Uri RequestUri { get; private set; }
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            RequestUri = request.RequestUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"title\":\"Crab Rave\",\"author_name\":\"Noisestorm\"}")
            };
            return Task.FromResult(response);
        }
    }

    private static async Task TestLinkedVideo()
    {
        const string id = "cE0wfjsybIQ";
        Check(YouTubeMusicProvider.TryGetVideoId("https://youtu.be/" + id + "?si=example", out var shortId) &&
            shortId == id, "short YouTube links preserve exact video identity");
        Check(!YouTubeMusicProvider.TryGetVideoId("https://youtube.com.example/watch?v=" + id, out _),
            "lookalike hosts are excluded from exact-video lookup");
        foreach (var url in new[]
        {
            $"  https://music.youtube.com/watch?v={id}&si=example\n",
            $"https://m.youtube.com/watch?v={id}",
            $"https://www.youtube.com/shorts/{id}?feature=share",
            $"https://www.youtube.com/live/{id}",
            $"https://www.youtube.com/embed/{id}",
            $"http://youtu.be/{id}"
        })
            Check(YouTubeMusicProvider.TryGetVideoId(url, out var videoId) && videoId == id,
                "pasted share link preserves the video ID: " + url.Trim());
        Check(!YouTubeMusicProvider.TryGetVideoId("https://music.youtube.com/playlist?list=RD" + id, out _),
            "playlist links alone do not select a video");
        using var handler = new LinkedVideoResponse();
        using var http = new HttpClient(handler);
        long now = 0;
        var provider = new YouTubeMusicProvider(http, () => now);
        var page = await provider.Search(
            " https://music.youtube.com/watch?v=" + id + "&list=RD" + id + "\n", null, Token);
        Check(page.Tracks.Count == 1 && page.Tracks[0].VideoId == id && page.Tracks[0].Artist == "Noisestorm" &&
            page.Continuation == null && handler.RequestUri.Host == "www.youtube.com" &&
            Uri.UnescapeDataString(handler.RequestUri.Query).EndsWith("watch?v=" + id, StringComparison.Ordinal),
            "native exact-link lookup ignores playlist selection and returns only the supplied video");
        var link = " https://music.youtube.com/watch?v=" + id + "&list=RD" + id + "\n";
        page.Tracks[0].Title = "Changed by caller";
        page.Tracks.Clear();
        Check(provider.TryGetRecent(link, null, out var immediate) && immediate.Tracks.Single().Title == "Crab Rave",
            "the menu can display cached results without a typing delay");
        immediate.Tracks.Clear();
        var again = await provider.Search(link, "", Token);
        Check(again.Tracks.Single().Title == "Crab Rave" && handler.Requests == 1,
            "a recent search is served from an independent in-memory snapshot");
        Check((await provider.Search(link, "cursor", Token)).Tracks.Count == 0,
            "a continuation cannot read the cached first page");
        await RejectAsync(() => provider.Search(link, null, new CancellationToken(true)), "cancelled search rejects a cache hit");
        now = 60000;
        Check(!provider.TryGetRecent(link, null, out _), "the fast menu path also respects expiration");
        await provider.Search(link, null, Token);
        Check(handler.Requests == 2, "search entries expire after one minute");
        for (int i = 0; i < 12; i++)
            await provider.Search("https://youtu.be/" + i.ToString("D11"), null, Token);
        await provider.Search(link, null, Token);
        Check(handler.Requests == 15, "old results leave the bounded search cache");
    }

    private static void TestSearch()
    {
        JObject Row(string id) => new JObject { ["musicResponsiveListItemRenderer"] = new JObject
        {
            ["playlistItemData"] = new JObject { ["videoId"] = id },
            ["flexColumns"] = new JArray(
                new JObject { ["musicResponsiveListItemFlexColumnRenderer"] = new JObject { ["text"] = new JObject { ["runs"] = new JArray(new JObject { ["text"] = "Original video" }) } } },
                new JObject { ["musicResponsiveListItemFlexColumnRenderer"] = new JObject { ["text"] = new JObject { ["runs"] = new JArray(
                    new JObject { ["text"] = "Artist", ["navigationEndpoint"] = new JObject { ["browseEndpoint"] = new JObject { ["browseId"] = "UCartist" } } },
                    new JObject { ["text"] = "Album", ["navigationEndpoint"] = new JObject { ["browseEndpoint"] = new JObject { ["browseId"] = "MPREalbum" } } },
                    new JObject { ["text"] = "3:12" }) } } }),
            ["thumbnail"] = new JObject { ["thumbnails"] = new JArray(new JObject { ["url"] = "https://i.ytimg.com/art.jpg", ["width"] = 320 }) }
        }};
        var shelf = new JObject { ["contents"] = new JArray(Row("abcdefghijk"), Row("abcdefghijk"), Row("bad")),
            ["continuations"] = new JArray(new JObject { ["nextContinuationData"] = new JObject { ["continuation"] = "next-page" } }) };
        var first = YouTubeMusicProvider.Parse(new JObject { ["contents"] = new JObject { ["musicShelfRenderer"] = shelf } });
        Check(first.Tracks.Count == 1 && first.Continuation == "next-page", "search deduplication, invalid ids and continuation parsed");
        var track = first.Tracks[0];
        Check(track.VideoId == "abcdefghijk" && track.Artist == "Artist" && track.Album == "Album" && track.DurationSeconds == 192 && track.ArtworkUrl.EndsWith("art.jpg"), "search preserves selected identity and metadata");
        var next = YouTubeMusicProvider.Parse(new JObject { ["continuationContents"] = new JObject { ["musicShelfContinuation"] = shelf } });
        Check(next.Tracks.Count == 1, "continuation renderer parsed");
        Check(YouTubeMusicProvider.Parse(new JObject()).Tracks.Count == 0, "empty response handled");
        var alternate = (JObject)Row("zyxwvutsrqp")["musicResponsiveListItemRenderer"];
        alternate.Remove("playlistItemData");
        alternate["menu"] = JObject.Parse("{\"watchEndpoint\":{\"videoId\":\"zyxwvutsrqp\"}}");
        alternate["flexColumns"][1]["musicResponsiveListItemFlexColumnRenderer"]["text"]["runs"][2]["text"] = "1::2";
        alternate["fixedColumns"] = JArray.Parse("[{\"text\":{\"runs\":[{\"text\":\"1:02:03\"}]}}]");
        ((JArray)alternate["thumbnail"]["thumbnails"]).Add(new JObject { ["url"] = "wide.jpg", ["width"] = 640 });
        var alternatePage = YouTubeMusicProvider.Parse(new JObject
        {
            ["contents"] = new JArray(new JObject { ["musicResponsiveListItemRenderer"] = alternate },
                new JObject { ["continuationCommand"] = new JObject { ["token"] = "command-page" } })
        });
        var mixed = new JObject { ["contents"] = new JArray(
            new JObject { ["continuationCommand"] = new JObject { ["token"] = "other" } }, shelf) };
        Check(YouTubeMusicProvider.Parse(mixed).Continuation == "next-page",
            "shelf pagination takes precedence over an earlier command");
        foreach (var invalid in new[] { "3:60", "1:60:00" })
        {
            alternate["flexColumns"][1]["musicResponsiveListItemFlexColumnRenderer"]["text"]["runs"][2]["text"] = invalid;
            var fallback = YouTubeMusicProvider.Parse(new JObject
            {
                ["contents"] = new JObject { ["musicResponsiveListItemRenderer"] = alternate }
            });
            Check(fallback.Tracks.Single().DurationSeconds == 3723, "invalid time falls back to fixed columns: " + invalid);
        }
        var parsed = alternatePage.Tracks.Single();
        Check(parsed.VideoId == "zyxwvutsrqp" && parsed.DurationSeconds == 3723 && parsed.ArtworkUrl == "wide.jpg" &&
            alternatePage.Continuation == "command-page", "search supports nested video identities, fixed-column durations and the widest artwork");
    }
    private sealed class SearchResponse : HttpMessageHandler
    {
        private readonly Stream _stream;

        public SearchResponse(Stream stream) { _stream = stream; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(_stream) });
    }

    private sealed class UnseekableSearchBody : MemoryStream
    {
        private readonly bool _stall;

        public UnseekableSearchBody(byte[] bytes, bool stall = false) : base(bytes) { _stall = stall; }

        public override bool CanSeek => false;

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (_stall) await Task.Delay(Timeout.Infinite, token);
            return await base.ReadAsync(buffer, offset, count, token);
        }
    }

    private static async Task TestSearchResponseBounds()
    {
        using var oversized = new HttpClient(new SearchResponse(new UnseekableSearchBody(new byte[8 * 1024 * 1024 + 1])));
        try
        {
            await new YouTubeMusicProvider(oversized).Search("test", null, Token);
            throw new Exception("Oversized search response succeeded.");
        }
        catch (InvalidDataException ex)
        {
            Check(ex.Message.Contains("too large"), "search enforces the response size limit without a Content-Length header");
        }

        using var stalled = new HttpClient(new SearchResponse(new UnseekableSearchBody(Array.Empty<byte>(), stall: true)))
        {
            Timeout = TimeSpan.FromMilliseconds(150)
        };
        try
        {
            await new YouTubeMusicProvider(stalled).Search("test", null, Token);
            throw new Exception("Stalled search response succeeded.");
        }
        catch (OperationCanceledException)
        {
            Check(true, "search times out while reading a stalled response body");
        }
    }

    private static async Task TestYouTubeRejections()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(Root, "youtube-rejections")).FullName;
        var downloader = Path.Combine(root, "downloader");
        var attempts = Path.Combine(root, "requests");
        var track = new RemoteTrack { VideoId = "abcdefghijk", Title = "Fixture" };
        var settings = new RemoteLibrarySettings { YtDlpPath = downloader, NodePath = Node, DownloadPermissionConfirmed = true };
        const string challenge = "echo 'ERROR: [youtube] Sign in to confirm you are not a bot.' >&2\nexit 1\n";
        const string limited = "echo 'WARNING: [youtube] Unable to download webpage: HTTP Error 429: Too Many Requests' >&2\n" + challenge;
        void Fixture(string script)
        {
            File.Delete(attempts);
            File.WriteAllText(downloader, "#!/bin/sh\n" +
                "echo started >> requests\n" +
                "case \" $* \" in *' --no-warnings '*|*' --cookies '*|*' --cookies-from-browser '*) exit 9;; esac\n" +
                "case \"$*\" in *'watch?v=abcdefghijk') ;; *) exit 8;; esac\n" + script);
            File.SetUnixFileMode(downloader, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        int Requests() => File.ReadAllLines(attempts).Length;
        TimeSpan elapsed = TimeSpan.Zero;
        YouTubeBackoff Clock() => new YouTubeBackoff(() => elapsed, (wait, token) =>
        {
            token.ThrowIfCancellationRequested();
            elapsed += wait;
            return Task.CompletedTask;
        });
        async Task ExpectError(Func<Task> run, string part)
        {
            try { await run(); throw new Exception("Expected YouTube failure: " + part); }
            catch (InvalidOperationException ex)
            {
                Check(ex.Message.Contains(part) && !ex.Message.Contains("cookies") && !ex.Message.Contains("://"),
                    "YouTube rejection distinguishes " + part + " without leaking downloader output");
            }
        }

        Fixture(challenge);
        var media = new AuthorizedVideoAcquisition(settings, Clock());
        await ExpectError(() => media.Acquire(track, root, null, Token), "verification");
        await ExpectError(() => media.WarmPreview(track, root, Token), "paused");
        Check(Requests() == 1 && elapsed == TimeSpan.Zero, "bot check stops requests without an automatic retry");
        Fixture("echo 'ERROR: [youtube] Sign in to confirm your age' >&2\nexit 1\n");
        media = new AuthorizedVideoAcquisition(settings, Clock());
        await ExpectError(() => media.Acquire(track, root, null, Token), "sign-in");
        Check(Requests() == 1 && elapsed == TimeSpan.Zero, "access restriction has no automatic retry");

        Fixture(limited);
        media = new AuthorizedVideoAcquisition(settings, Clock());
        await ExpectError(() => media.Acquire(track, root, null, Token), "HTTP 429");
        Check(Requests() == 2 && elapsed == TimeSpan.FromMinutes(2) && !File.Exists(Path.Combine(root, "source.mkv")),
            "HTTP 429 warning before a bot prompt gets exactly one delayed retry and no package");
        using var stopped = new CancellationTokenSource();
        try
        {
            await media.Acquire(track, root, (message, _) => stopped.Cancel(), stopped.Token);
            throw new Exception("Cancelled rate limit wait completed");
        }
        catch (OperationCanceledException)
        {
            Check(Requests() == 2, "cancelling the shared cooldown starts no downloader");
        }

        elapsed = TimeSpan.Zero;
        Fixture("echo 'yarg-download|none|opus|7|100|NA'\n" + limited);
        media = new AuthorizedVideoAcquisition(settings, Clock());
        await ExpectError(() => media.Acquire(track, root, null, Token), "HTTP 429");
        Check(Requests() == 1 && elapsed == TimeSpan.Zero, "no blind restart after a transfer begins");

        elapsed = TimeSpan.Zero;
        Fixture("if [ -f seen ]; then\n" +
            "  case \" $* \" in *' --concurrent-fragments 1 '*) ;; *) exit 7;; esac\n" +
            "  echo media >source.mkv; echo abcdefghijk; exit 0; fi\n" +
            "touch seen\necho 'Retry-After: 150' >&2\n" + limited);
        var backoff = Clock();
        media = new AuthorizedVideoAcquisition(settings, backoff);
        await ExpectError(() => media.WarmPreview(track, root, Token), "HTTP 429");
        await ExpectError(() => media.StreamPreview(track, root, (_, _) => {}, Token), "paused");
        Check(Requests() == 1, "blocked previews skip the fallback and further stream lookups");
        var messages = new List<string>();
        var path = await media.Acquire(track, root, (message, _) => messages.Add(message), Token);
        Check(Requests() == 2 && elapsed == TimeSpan.FromSeconds(150) && messages[0].Contains("150s") &&
            File.ReadAllText(path).Trim() == "media", "import honors the preview's Retry-After and preserves the selected identity");
        await backoff.WaitForDownload(null, Token);
        Check(elapsed == TimeSpan.FromSeconds(155), "queued imports restart separately after rate limiting");
        await media.Acquire(track, root, null, Token);
        Check(Requests() == 2 && elapsed == TimeSpan.FromSeconds(155), "cached original can be reused while remote requests are paused");

        var retry = Directory.CreateDirectory(Path.Combine(root, "retry")).FullName;
        elapsed = TimeSpan.Zero;
        media = new AuthorizedVideoAcquisition(settings, Clock());
        path = await media.Acquire(track, retry, null, Token);
        Check(elapsed == TimeSpan.FromSeconds(150) && File.ReadAllLines(Path.Combine(retry, "requests")).Length == 2 &&
            File.ReadAllText(path).Trim() == "media", "fresh download automatically recovers once after a temporary 429");
    }

    private static async Task TestPreviewFallback()
    {
        if (!OperatingSystem.IsLinux()) return;

        var downloader = Path.Combine(Root, "preview-resolver");
        var decoder = Path.Combine(Root, "preview-decoder");
        File.WriteAllText(downloader, "#!/bin/sh\n" +
            "case \"$*\" in *player_client=visionos*) client=fast ;; *) client=default ;; esac\n" +
            "printf '%s\\n' \"$client\" >> preview-lookups\n" +
            "printf 'abcdefghijk https://rr1.googlevideo.com/%s\\n' \"$client\"\n");
        File.WriteAllText(decoder, "#!/bin/sh\n" +
            "case \"$*\" in *googlevideo.com/fast*) exit 1 ;; esac\n" +
            "printf '%s' 12345678\n");
        File.SetUnixFileMode(downloader, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(decoder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var acquisition = new AuthorizedVideoAcquisition(new RemoteLibrarySettings
        {
            YtDlpPath = downloader, FfmpegPath = decoder, NodePath = Node, PreviewPermissionConfirmed = true
        });
        var track = new RemoteTrack { VideoId = "abcdefghijk", Title = "Preview fallback" };
        int bytes = 0;
        await acquisition.StreamPreview(track, Root, (_, count) => bytes += count, Token);
        await acquisition.StreamPreview(track, Root, (_, count) => bytes += count, Token);
        Check(bytes == 16 && File.ReadAllLines(Path.Combine(Root, "preview-lookups")).SequenceEqual(new[] { "fast", "default" }),
            "an unplayable fast preview falls back and reuses the working audio URL");
    }
    private static async Task TestSharedPreviewCancellation()
    {
        if (!OperatingSystem.IsLinux()) return;

        var directory = Path.Combine(Root, "shared-preview");
        Directory.CreateDirectory(directory);
        var downloader = Path.Combine(directory, "resolver");
        File.WriteAllText(downloader, "#!/bin/sh\n" +
            "echo started >> lookups\n" +
            "while [ ! -f release ]; do sleep 0.02; done\n" +
            "echo 'abcdefghijk https://rr1.googlevideo.com/shared'\n");
        File.SetUnixFileMode(downloader, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var acquisition = new AuthorizedVideoAcquisition(new RemoteLibrarySettings
        {
            YtDlpPath = downloader, NodePath = Node, PreviewPermissionConfirmed = true
        });

        var track = new RemoteTrack { VideoId = "abcdefghijk", Title = "Shared preview lookup" };
        using var warmup = new CancellationTokenSource();
        var first = acquisition.WarmPreview(track, directory, warmup.Token);
        var second = acquisition.WarmPreview(track, directory, Token);
        warmup.Cancel();
        try
        {
            await first;
            throw new Exception("Cancelled preview lookup waiter succeeded.");
        }
        catch (OperationCanceledException) { }
        finally { File.WriteAllText(Path.Combine(directory, "release"), ""); }
        await second;
        await acquisition.WarmPreview(track, directory, Token);
        Check(File.ReadAllLines(Path.Combine(directory, "lookups")).Length == 1,
            "cancelling warmup leaves a shared preview lookup running for the selected track");
    }

    private static RemoteLibrarySettings CreatePlugin()
    {
        var settings = new RemoteLibrarySettings
        { PluginRoot = Path.Combine(Root, "plugins"), ModelRoot = Path.Combine(Root, "models"), StorageRoot = Path.Combine(Root, "storage"), NodePath = Node };
        var directory = Path.Combine(settings.PluginRoot, "test"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "worker.cjs"), @"
const fs=require('fs'),path=require('path');let s='';process.stdin.on('data',x=>s+=x);process.stdin.on('end',()=>{
const r=JSON.parse(s),p=r.params,send=x=>console.log(JSON.stringify({protocolVersion:1,id:r.id,...x}));
if(r.method==='listModels'){const file=path.join(p.modelRoot,'revision');const revision=fs.existsSync(file)?fs.readFileSync(file,'utf8'):'';send({type:'result',result:{models:[{id:'test',revision,installed:!!revision}]}});return;}
if(r.method==='installModel'||r.method==='updateModel'){if(p.modelRevision&&p.licenseAccepted!==true){send({type:'error',message:'license'});return;}fs.mkdirSync(p.modelRoot,{recursive:true});fs.writeFileSync(path.join(p.modelRoot,'revision'),p.modelRevision||p.revision);send({type:'progress',stage:'download',fraction:0.5});send({type:'result',result:{installed:true}});return;}
if(r.method==='bad'){send({type:'result',id:'wrong',result:{}});return;}
if(r.method==='hang'){setInterval(()=>{},1000);return;}
if(r.method==='generate'){
if(p.options.Seed===998){send({type:'error',message:'fixture bad seed'});return;}
if(p.track.VideoId==='retrymedia1'||p.track.VideoId==='retrychart1'){
const count=path.join(p.modelRoot,p.track.VideoId);
const previous=fs.existsSync(count)?Number(fs.readFileSync(count,'utf8')):0;
fs.writeFileSync(count,String(previous+1));
if(p.track.VideoId==='retrymedia1'&&previous===0){send({type:'error',message:'fixture generation failure'});return;}
if(p.track.VideoId==='retrychart1'&&previous===0)fs.mkdirSync(path.join(p.outputDirectory,'song.ini'));
}
if(p.options.Device==='webgpu'||(p.options.Device==='auto'&&p.track.VideoId==='auto-switc0')){send({type:'progress',stage:'gpu-fixture-running',fraction:0.1});setInterval(()=>{},1000);return;}
if(p.track.VideoId==='auto-cpu000'){
 if(p.options.Device!=='auto'){send({type:'error',message:'CPU-only job was restarted'});return;}
 send({type:'progress',stage:'cpu-fixture-running',remainingDevice:'cpu',fraction:0.1});
 Atomics.wait(new Int32Array(new SharedArrayBuffer(4)),0,0,1000);
}
send({type:'progress',stage:'test-generation',fraction:0.5});
const sync='[Song]\n{\n Resolution = 192\n MusicStream = '+String.fromCharCode(34)+'song.ogg'+String.fromCharCode(34)+'\n}\n[SyncTrack]\n{\n 0 = B 120000\n}\n[Events]\n{\n}\n';
const notes=p.options.Difficulties.map(d=>'['+d[0].toUpperCase()+d.slice(1)+'Single]\n{\n 192 = N 0 0\n 384 = N 1 0\n 576 = N 2 0\n 768 = N 3 0\n 960 = N 4 0\n}\n');
if(p.track.VideoId==='upgrade0001' && p.options.Difficulties.includes('hard')) {
 const t=fs.readFileSync(p.sourceChartPath,'utf8');
 if(!t.includes('0 = B 120000') || t.includes('Single]') || t.includes('MusicStream')) throw Error('Expected timing only');
 fs.writeFileSync(path.join(p.outputDirectory,'notes.chart'),t+notes.join(''));
} else fs.writeFileSync(path.join(p.outputDirectory,'notes.chart'),sync+notes.join(''));
send({type:'result',result:{chartPath:'notes.chart'}});return;}
send({type:'error',message:'unsupported'});
});");
        var manifest = new PluginManifest { ProtocolVersion = 1, Id = "org.yarg.test", Version = "1.0.0", EntryPoint = "worker.cjs",
            Models = new[] { new ChartModel { Id = "test", Revision = "1", Label = "Protocol test fixture", Instruments = new[] { "five-fret-guitar" }, Difficulties = new[] { "hard", "expert" }, InputFormats = new[] { "audio/ogg" }, Devices = new[] { "auto", "cpu", "webgpu" } } } };
        File.WriteAllText(Path.Combine(directory, "plugin.json"), JsonConvert.SerializeObject(manifest));
        settings.Generation.PluginId = manifest.Id; settings.Generation.ModelId = "test"; settings.Generation.Seed = 12345;
        return settings;
    }
    private static async Task TestPlugins(RemoteLibrarySettings settings)
    {
        var plugins = new ChartPlugins(settings); var plugin = plugins.Discover().Single();
        Check(plugin.Id == "org.yarg.test", "plugin discovered and registered");
        await RejectAsync(() => plugins.Invoke(plugin, "installModel", new JObject(), null, Token), "untrusted executable never launched");
        settings.TrustedPlugins[plugin.Id] = plugin.Digest;
        var parameters = new JObject { ["modelRoot"] = settings.ModelRoot, ["revision"] = "1" };
        await plugins.Invoke(plugin, "installModel", parameters, null, Token);
        Check(File.ReadAllText(Path.Combine(settings.ModelRoot, "revision")) == "1", "model installation protocol");
        parameters["revision"] = "2";
        await plugins.Invoke(plugin, "updateModel", parameters, null, Token);
        Check(File.ReadAllText(Path.Combine(settings.ModelRoot, "revision")) == "2", "model update protocol");
        await RejectAsync(() => plugins.Invoke(plugin, "bad", new JObject(), null, Token), "worker response id mismatch rejected");
        using var cancel = new CancellationTokenSource(150);
        await RejectAsync(() => plugins.Invoke(plugin, "hang", new JObject(), null, cancel.Token), "plugin cancellation protocol");
        var otherDirectory = Path.Combine(settings.PluginRoot, "other-plugin");
        Directory.CreateDirectory(otherDirectory);
        File.Copy(Path.Combine(plugin.Directory, "worker.cjs"), Path.Combine(otherDirectory, "worker.cjs"));
        var otherManifest = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(Path.Combine(plugin.Directory, "plugin.json")));
        otherManifest.Id = "org.yarg.other";
        File.WriteAllText(Path.Combine(otherDirectory, "plugin.json"), JsonConvert.SerializeObject(otherManifest));
        var other = plugins.Discover().Single(item => item.Id == otherManifest.Id);
        plugins.SetTrust(other, true);
        var running = plugins.Invoke(plugin, "hang", new JObject(), null, Token);
        plugins.SetTrust(plugin, false);
        await RejectAsync(() => running, "disabling plugin stops running worker");
        Check(plugins.IsDisabled(plugin) && !plugins.IsTrusted(plugin) && plugins.IsTrusted(other),
            "plugins disable independently");
        Reject(() => plugins.TrustForGeneration(plugin), "generation consent cannot re-enable explicitly disabled plugin");
        await RejectAsync(() => plugins.Invoke(plugin, "installModel", parameters, null, Token),
            "disabled plugin cannot install models");
        var reloaded = new ChartPlugins(JsonConvert.DeserializeObject<RemoteLibrarySettings>(JsonConvert.SerializeObject(settings)));
        Check(reloaded.IsDisabled(plugin) && reloaded.IsTrusted(other), "per-plugin disable persists");
        plugins.SetTrust(plugin, true);
        Check(plugins.IsTrusted(plugin) && !plugins.IsDisabled(plugin), "explicit management enable restores access");
        plugins.SetTrust(other, false);
        Directory.Delete(otherDirectory, true);
        var file = Path.Combine(plugin.Directory, "plugin.json"); var original = File.ReadAllText(file);
        File.WriteAllText(file, original.Replace("\"ProtocolVersion\":1", "\"ProtocolVersion\":99"));
        Check(plugins.Discover().Count == 0, "manifest protocol version validated");
        File.WriteAllText(file, original.Replace("worker.cjs", "../worker.cjs"));
        Check(plugins.Discover().Count == 0, "manifest entry traversal rejected");
        File.WriteAllText(file, original);
        File.AppendAllText(Path.Combine(plugin.Directory, "worker.cjs"), "\n//updated");
        Check(!plugins.IsTrusted(plugins.Discover().Single()), "plugin updates invalidate execution trust");
        plugin = plugins.Discover().Single(); settings.TrustedPlugins[plugin.Id] = plugin.Digest;
        var track = new RemoteTrack { VideoId = "abcdefghijk", Title = "Test", Artist = "Test artist" };
        var first = SongImportQueue.Fingerprint(track, settings.Generation, plugin, plugin.Models[0]);
        settings.Generation.Seed++;
        Check(first != SongImportQueue.Fingerprint(track, settings.Generation, plugin, plugin.Models[0]), "generation settings invalidate cache");
        first = SongImportQueue.Fingerprint(track, settings.Generation, plugin, plugin.Models[0]); plugin.Models[0].Revision = "2";
        Check(first != SongImportQueue.Fingerprint(track, settings.Generation, plugin, plugin.Models[0]), "model revision invalidates cache");
    }
    private static async Task TestOnDemandModelSetup(RemoteLibrarySettings settings)
    {
        var plugins = new ChartPlugins(settings);
        var plugin = plugins.Discover().Single();
        var model = plugin.Models[0];
        var revisionFile = Path.Combine(settings.ModelRoot, "revision");
        await RejectAsync(() => plugins.ManageModels(plugin, "ensureModel", model, null, Token),
            "a missing or stale model is not installed without license consent");
        Check(File.ReadAllText(revisionFile) == "2", "declined setup leaves existing model untouched");
        plugins.AcceptModelLicense(plugin, model);
        bool downloaded = false;
        await plugins.ManageModels(plugin, "ensureModel", model, (stage, _) => downloaded |= stage == "download", Token);
        Check(downloaded && File.ReadAllText(revisionFile) == model.Revision, "on-demand setup installs the selected revision with progress");
        downloaded = false;
        await plugins.ManageModels(plugin, "ensureModel", model, (stage, _) => downloaded |= stage == "download", Token);
        Check(!downloaded, "on-demand setup reuses the installed revision");
    }

    private static async Task MakeVideo(string file)
    {
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "8", "-c:v", "libvpx", "-b:v", "200k", "-c:a", "libvorbis", file }, Root, null, null, Token, 60);
    }
    private static async Task WaitFor(SongImportQueue queue, ImportStage stage)
    {
        for (int i = 0; i < 3600; i++)
        {
            var job = queue.Snapshot().Last();
            if (job.Stage == stage) return;
            if (job.Stage == ImportStage.Failed || job.Stage == ImportStage.Cancelled) throw new Exception("Import " + job.Stage + ": " + job.Error);
            await Task.Delay(250);
        }
        throw new TimeoutException("Import did not reach " + stage);
    }
    private static async Task TestImports(RemoteLibrarySettings settings)
    {
        var track = new RemoteTrack { VideoId = "abcdefghijk", Title = "Synthetic original", Artist = "Test artist" };
        var acquire = new AuthorizedVideoAcquisition(settings);
        await RejectAsync(() => acquire.Acquire(track, Root, null, Token), "download permission required");
        var partial = Directory.CreateDirectory(Path.Combine(Root, "fragment-retry")).FullName;
        var keep = new[] { "source.f140.m4a.part", "source.f137.mp4", "source.receipt.json", "other.webm.ytdl" };
        var remove = new[] { "source.f248.webm.ytdl", "source.f248.webm.part", "source.f248.webm.part-Frag7",
            "source.f248.webm.part-Frag8.part", "source.mp4.part", "source.mp4.part-Frag2", "source.mkv.ytdl", "source.mkv.part" };
        foreach (var name in keep.Concat(remove)) File.WriteAllText(Path.Combine(partial, name), "data");
        AuthorizedVideoAcquisition.ResetPartialFragments(partial);
        Check(Directory.GetFiles(partial).Select(Path.GetFileName).OrderBy(n => n).SequenceEqual(keep.OrderBy(n => n)),
            "only interrupted segmented streams restart, independent HTTP partials and completed tracks survive");
        if (!OperatingSystem.IsWindows())
        {
            var downloader = Path.Combine(Root, "test-yt-dlp");
            File.WriteAllText(downloader, "#!/usr/bin/env node\nconst fs=require('fs');const a=process.argv.slice(2);fs.writeFileSync(" + JsonConvert.SerializeObject(Path.Combine(Root, "download-args.json")) + ",JSON.stringify(a));fs.copyFileSync(" + JsonConvert.SerializeObject(Path.Combine(Root, "original.mkv")) + ",a[a.indexOf('--output')+1]);console.log('abcdefghijk');\n");
            File.SetUnixFileMode(downloader, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            settings.YtDlpPath = downloader; settings.DownloadPermissionConfirmed = true;
            await acquire.Acquire(track, Root, null, Token);
            var args = JArray.Parse(File.ReadAllText(Path.Combine(Root, "download-args.json"))).Select(t => (string)t).ToArray();
            Check(args.Last() == "https://www.youtube.com/watch?v=abcdefghijk" && args.Contains("--no-playlist") && args.Contains("--ignore-config") && Path.IsPathRooted(args[Array.IndexOf(args, "--ffmpeg-location") + 1]), "yt-dlp acquisition uses exact selected video, no title re-search or ambient configuration");
            Check(args.Contains("--concurrent-fragments") && args[Array.IndexOf(args, "--concurrent-fragments") + 1] == "4" &&
                args.Contains("--abort-on-unavailable-fragments") &&
                args[Array.IndexOf(args, "--format") + 1].Contains("+bestaudio/"),
                "parallel acquisition retains full audio and rejects missing fragments");
            settings.DownloadPermissionConfirmed = false;
        }
        settings.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
        var queue = new SongImportQueue(settings, new ChartPlugins(settings), acquire, RemoteLibraryRuntime.ValidateChart);
        var job = queue.Enqueue(track);
        Check(queue.Enqueue(track).Id == job.Id, "duplicate active import deduplicated by video id");
        await WaitFor(queue, ImportStage.Registration);
        var detached = queue.PendingRegistration().Single();
        detached.Track.Title = "Changed snapshot";
        detached.Options.Difficulties[0] = "changed";
        detached.Files.Clear();
        var completed = queue.Snapshot().Single();
        Check(completed.Track.Title == track.Title && completed.Options.Difficulties.SequenceEqual(new[] { "expert" }) &&
            completed.Files.Count == 5 && queue.FindByTrack(track).Id == completed.Id,
            "queue reads return detached copies of the track, settings and package manifest");
        SongImportQueue.VerifyCompleted(completed.SongDirectory, completed.Fingerprint);
        Check(File.Exists(Path.Combine(completed.SongDirectory, "video.webm")), "atomic song package includes original video");
        Check(File.Exists(Path.Combine(completed.SongDirectory, "song.ogg")), "song package includes prepared audio");
        var probe = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] { "-v", "error", "-show_streams", "-of", "json", Path.Combine(completed.SongDirectory, "video.webm") }, Root, null, null, Token, 30));
        Check(probe["streams"].Count() == 1 && (string)probe["streams"][0]["codec_name"] == "vp8" && (int)probe["streams"][0]["width"] == 320 && (int)probe["streams"][0]["height"] == 180, "video is silent VP8 and preserves aspect ratio");
        var videoTiming = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] { "-v", "error", "-show_format", "-of", "json", Path.Combine(completed.SongDirectory, "video.webm") }, Root, null, null, Token, 30));
        var audioTiming = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] { "-v", "error", "-show_format", "-of", "json", Path.Combine(completed.SongDirectory, "song.ogg") }, Root, null, null, Token, 30));
        Check(Math.Abs((double)videoTiming["format"]["duration"] - (double)audioTiming["format"]["duration"]) < 0.05 &&
            Math.Abs((double)videoTiming["format"]["start_time"] - (double)audioTiming["format"]["start_time"]) < 0.05, "packaged audio/video timelines agree within 50 ms");
        Scan(queue.SongsRoot, 1);
        var chartTime = File.GetLastWriteTimeUtc(Path.Combine(completed.SongDirectory, "notes.chart"));
        queue.MarkRegistrationFailed(job.Id, "Scanner rejection fixture");
        var rejected = JsonConvert.DeserializeObject<ImportJob>(File.ReadAllText(Path.Combine(settings.StorageRoot, "Jobs", job.Id + ".json")));
        Check(rejected.Stage == ImportStage.Failed && rejected.Error.Contains("Scanner rejection"), "registration failure becomes a persistent retryable error instead of an endless rescan");
        var failedRestart = new SongImportQueue(settings, new ChartPlugins(settings), acquire);
        await failedRestart.Recovery;
        Check(failedRestart.Snapshot().Single().Stage == ImportStage.Failed && failedRestart.PendingRegistration().Length == 0,
            "reopening leaves a scanner-rejected import failed and retryable");
        queue.Retry(job.Id);
        await WaitFor(queue, ImportStage.Registration);
        Check(File.GetLastWriteTimeUtc(Path.Combine(completed.SongDirectory, "notes.chart")) == chartTime,
            "registration retry reuses the completed package without rerunning inference");
        queue.MarkRegistered(job.Id);
        Check(queue.Snapshot().Single().Stage == ImportStage.Completed, "library registration acknowledgement persisted");
        var existingChart = Path.Combine(completed.SongDirectory, "notes.chart");
        var previousChart = File.ReadAllText(existingChart).TrimEnd();
        byte[] Chart(string notes) => System.Text.Encoding.UTF8.GetBytes(notes);
        var parts = "[Song]\n{\nResolution = 192\n}\n[SyncTrack]\n{\n0 = B 120000\n}\n" +
            "[ExpertSingle]\n{\n0 = N 1 96\n}\n[HardSingle]\n{\n0 = N 1 0\n}\n[ExpertDoubleBass]\n{\n0 = N 2 0\n}";
        var delta = ChartScoreChange.Compare(Chart(parts), Chart(parts.Replace("1 96", "1 48")));
        Check(delta.Preserved[Instrument.FiveFretGuitar].SequenceEqual(new[] { Difficulty.Hard }) &&
            delta.Preserved[Instrument.FiveFretBass].Contains(Difficulty.Expert), "sustain edit isolates an instrument and difficulty");
        Check(ChartScoreChange.Compare(Chart(parts), Chart(parts.Replace("120000", "121000"))) == null,
            "tempo changes cannot inherit old scores");
        Check(ChartScoreChange.Compare(Chart(parts), Chart(parts.Replace(" = ", "="))).Preserved.Count == 2,
            "whitespace leaves both instruments eligible");
        var previousVideoHash = SafePath.FileHash(Path.Combine(completed.SongDirectory, "video.webm"));
        settings.LocalVideos.Remove(track.Identity);
        queue.AddDifficulty(job.Id, "hard");
        await WaitFor(queue, ImportStage.Registration);
        completed = queue.Snapshot().Single();
        Check(completed.ScoreChange?.Preserved[Instrument.FiveFretGuitar].Contains(Difficulty.Expert) == true,
            "chart update carries Expert scores through registration");
        Check(File.ReadAllText(existingChart).StartsWith(previousChart, StringComparison.Ordinal), "adding Hard preserves the existing Expert chart and tempo map");
        Check(completed.Options.Difficulties.Contains("hard") && previousVideoHash == SafePath.FileHash(Path.Combine(completed.SongDirectory, "video.webm")),
            "adding any supported difficulty reuses existing media without the source download");
        queue.MarkRegistered(job.Id);
        var replacement = completed.Options.Copy();
        replacement.Seed += 17;
        replacement.Difficulties = new[] { "hard" };
        queue.Regenerate(job.Id, replacement);
        await WaitFor(queue, ImportStage.Registration);
        completed = queue.Snapshot().Single();
        Check(completed.Options.Seed == replacement.Seed && completed.Options.Difficulties.SequenceEqual(new[] { "hard" }) &&
            !File.ReadAllText(existingChart).Contains("[ExpertSingle]") &&
            previousVideoHash == SafePath.FileHash(Path.Combine(completed.SongDirectory, "video.webm")),
            "regeneration replaces generated notes and options without reacquiring media");
        queue.MarkRegistered(job.Id);
        var bad = replacement.Copy();
        bad.Seed = 998;
        queue.Regenerate(job.Id, bad);
        await WaitForCondition(() => queue.ActiveJobs == 0 && queue.FindByTrack(track).Stage == ImportStage.Failed);
        Check(queue.FindByTrack(track).UpdateOptions.Seed == 998 && File.Exists(existingChart),
            "failed regeneration retains saved chart and editable options");
        queue.Retry(job.Id, replacement);
        await WaitFor(queue, ImportStage.Registration);
        completed = queue.Snapshot().Single();
        Check(completed.UpdateOptions == null && completed.Options.Seed == replacement.Seed,
            "regeneration also completes when options and fingerprint are unchanged");
        queue.MarkRegistered(job.Id);
        var journal = Path.Combine(settings.StorageRoot, "Jobs", job.Id + ".json");
        File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddDays(-1));
        var savedAt = File.GetLastWriteTimeUtc(journal);
        var recovered = new SongImportQueue(settings, new ChartPlugins(settings), acquire);
        await recovered.Recovery;
        Check(recovered.Snapshot().Single().Stage == ImportStage.Completed && recovered.PendingRegistration().Length == 0,
            "completed import is ready immediately after recovery without another registration");
        Check(File.GetLastWriteTimeUtc(journal) == savedAt, "recovering a completed import does not rewrite its journal");
        settings.Generation.Seed++;
        Reject(() => recovered.Enqueue(track), "changed settings cannot silently duplicate or replace existing import");
        var chart = Path.Combine(completed.SongDirectory, "notes.chart");
        var text = File.ReadAllText(chart);
        var drumOptions = new GenerationOptions { Instruments = new[] { "drums" }, Difficulties = new[] { "expert" } };
        File.WriteAllText(chart, text.Replace("HardSingle", "ExpertDrums"));
        ChartValidation.Validate(chart, drumOptions);
        RemoteLibraryRuntime.ValidateChart(chart, drumOptions);
        Check(true, "generic standard output accepts independently generated drum charts through real Core");
        File.WriteAllText(chart, "[Song]\n{}\n");
        Reject(() => ChartValidation.Validate(chart, settings.Generation), "invalid generated chart rejected");
        Reject(() => SongImportQueue.VerifyCompleted(completed.SongDirectory, completed.Fingerprint), "modified song cache detected");
        File.WriteAllText(chart, text);
        var manual = Path.Combine(Root, "manually-installed"); Directory.CreateDirectory(manual); File.WriteAllText(Path.Combine(manual, "keep"), "untouched");
        queue.Remove(job.Id);
        Check(!Directory.Exists(completed.SongDirectory) && File.Exists(Path.Combine(manual, "keep")), "cleanup removes managed import and preserves manual songs");
        var interrupted = new ImportJob { Track = new RemoteTrack { VideoId = "zyxwvutsrqp", Title = "Interrupted" }, Stage = ImportStage.Generation, Options = settings.Generation };
        SafePath.AtomicJson(Path.Combine(settings.StorageRoot, "Jobs", interrupted.Id + ".json"), interrupted);
        var crash = new SongImportQueue(settings, new ChartPlugins(settings), acquire);
        await crash.Recovery;
        Check(crash.Snapshot().Single().Stage == ImportStage.Interrupted, "crash journal transitions to retryable interrupted state");
    }

    private static async Task TestPerSongOptions(RemoteLibrarySettings settings)
    {
        var originalRoot = settings.StorageRoot;
        settings.StorageRoot = Path.Combine(Root, "per-song-options-state");
        try
        {
            var plugins = new ChartPlugins(settings);
            var model = plugins.Discover().Single().Models.Single();
            var defaults = JsonConvert.SerializeObject(settings.Generation);
            var options = settings.Generation.Copy();
            options.Seed = 734;
            options.Difficulties = new[] { "hard", "expert" };
            options.Device = "cpu";
            var track = new RemoteTrack { VideoId = "per-song001", Title = "Per-song options fixture" };
            settings.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
            var queue = new SongImportQueue(settings, plugins, new AuthorizedVideoAcquisition(settings), RemoteLibraryRuntime.ValidateChart);
            await queue.Recovery;
            var job = queue.Enqueue(track, options, 720);
            Reject(() => queue.Enqueue(track, options, 1080), "a different video quality cannot silently replace an existing import");
            options.Seed = 735;
            options.Difficulties[0] = "expert";
            await WaitFor(queue, ImportStage.Registration);
            var saved = queue.Snapshot().Single();
            Check(saved.Options.Seed == 734 && saved.Options.Difficulties.SequenceEqual(new[] { "hard", "expert" }) &&
                saved.VideoMaxHeight == 720 && JsonConvert.SerializeObject(settings.Generation) == defaults,
                "per-song options are detached, persisted and never modify defaults");
            Check(JObject.FromObject(new GenerationOptions())["Autochart"] == null, "legacy default generation serialization remains unchanged");
            var precisionModel = new ChartModel { SupportsPreciseTiming = true, AutochartOptionsVersion = 2 };
            var timed = new GenerationOptions();
            timed.ApplyModelDefaults(precisionModel);
            Check(timed.Autochart.PreciseTiming && timed.Autochart.TimingSmoothing && timed.Copy().Autochart.PreciseTiming,
                "new jobs use precise smoothed timing when the model supports it");
            Reject(() => timed.Autochart.ValidateFor(new ChartModel { AutochartOptionsVersion = 2 }),
                "older adapters cannot silently ignore a request for precise timing");
            timed.Autochart.PreciseTiming = false;
            timed.ApplyModelDefaults(precisionModel);
            Check(!timed.Autochart.PreciseTiming && JObject.FromObject(timed.Autochart)["PreciseTiming"] == null,
                "legacy timing preferences and serialized fingerprints remain unchanged");
            var profiled = new ChartModel { SupportsDifficultyProfiles = true, AutochartOptionsVersion = 2 };
            var request = new GenerationOptions();
            request.ApplyModelDefaults(profiled);
            Check(request.Autochart.AutoByDifficulty && request.Copy().Autochart.AutoByDifficulty,
                "new capable jobs snapshot Auto by difficulty");
            request.Autochart.AutoByDifficulty = false;
            request.ApplyModelDefaults(profiled);
            Check(!request.Autochart.AutoByDifficulty && JObject.FromObject(request.Autochart)["AutoByDifficulty"] == null,
                "manual selections and legacy serialized fingerprints are stable");
            request.Autochart.AutoByDifficulty = true;
            Reject(() => request.Autochart.ValidateFor(new ChartModel { AutochartOptionsVersion = 2 }),
                "legacy adapters cannot silently ignore Auto profiles");
            options.Autochart = new AutochartGenerationOptions();
            Check(options.Autochart.Temperature == 0.95 && options.Autochart.TopP == 0.98 && options.Autochart.GuidanceScale == null &&
                new GenerationOptions().Seed == -1, "default sampling, guidance and random seed match upstream");
            var random = new GenerationOptions();
            random.ApplyModelDefaults(model);
            Check(random.Seed > 0 && random.Seed < int.MaxValue, "random seed is resolved before creating the job fingerprint");
            Reject(() => options.ValidateFor(model), "advanced options require declared plugin support");
            model.AutochartOptionsVersion = 1;
            model.StyleKnobs = new[] { "speed" };
            model.SupportsSoloMarkers = true;
            options.Autochart.Knobs["speed"] = 4;
            options.ValidateFor(model);
            var copy = options.Copy();
            copy.Autochart.Knobs["speed"] = 6;
            Check(options.Autochart.Knobs["speed"] == 4, "advanced chart options are deep copied");
            options.Autochart.Knobs["unknown"] = 3;
            Reject(() => options.ValidateFor(model), "undeclared style knob rejected");
            options.Autochart.Knobs.Remove("unknown");
            options.Autochart.Temperature = double.NaN;
            Reject(() => options.ValidateFor(model), "nonfinite sampling parameter rejected");
            queue.MarkRegistered(job.Id);
        }
        finally { settings.StorageRoot = originalRoot; }
    }

    private static async Task TestCompatiblePluginUpgrade(RemoteLibrarySettings settings)
    {
        var isolated = JsonConvert.DeserializeObject<RemoteLibrarySettings>(JsonConvert.SerializeObject(settings));
        isolated.StorageRoot = Path.Combine(Root, "plugin-upgrade-state");
        isolated.PluginRoot = Path.Combine(Root, "upgrade-plugins");
        isolated.Generation.Difficulties = new[] { "expert" };
        isolated.Generation.Device = "cpu";
        var original = new ChartPlugins(settings).Discover().Single();
        var directory = Path.Combine(isolated.PluginRoot, "test");
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(original.Directory, "worker.cjs"), Path.Combine(directory, "worker.cjs"));
        var manifestPath = Path.Combine(directory, "plugin.json");
        File.Copy(Path.Combine(original.Directory, "plugin.json"), manifestPath);
        var plugins = new ChartPlugins(isolated);
        var previous = plugins.Discover().Single();
        plugins.SetTrust(previous, true);
        var track = new RemoteTrack { VideoId = "upgrade0001", Title = "Compatible adapter upgrade" };
        isolated.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
        var queue = new SongImportQueue(isolated, plugins, new AuthorizedVideoAcquisition(isolated), RemoteLibraryRuntime.ValidateChart);
        await queue.Recovery;
        var job = queue.Enqueue(track);
        await WaitFor(queue, ImportStage.Registration);
        queue.MarkRegistered(job.Id);
        var saved = queue.Snapshot().Single();
        var oldChart = File.ReadAllText(Path.Combine(saved.SongDirectory, "notes.chart")).TrimEnd();
        var oldAudio = saved.Files["song.ogg"];
        previous.Version = "1.1.0";
        previous.SupportsImportedChartSync = true;
        previous.CompatibleRevisions = new[] { new CompatiblePluginRevision { Version = saved.PluginVersion, Digest = previous.Digest } };
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(previous));
        var updated = plugins.Discover().Single();
        Check(!plugins.IsTrusted(updated), "compatible revision does not transfer execution consent");
        plugins.SetTrust(updated, true);
        queue.AddDifficulty(job.Id, "hard");
        await WaitFor(queue, ImportStage.Registration);
        var expanded = queue.Snapshot().Single();
        Check(expanded.PluginVersion == updated.Version && expanded.Fingerprint != saved.Fingerprint &&
            expanded.Options.Difficulties.Contains("hard") && expanded.Files["song.ogg"] == oldAudio &&
            File.ReadAllText(Path.Combine(expanded.SongDirectory, "notes.chart")).StartsWith(oldChart, StringComparison.Ordinal),
            "explicitly trusted compatible plugin upgrade adds a difficulty without replacing existing chart or media");
        SongImportQueue.VerifyCompleted(expanded.SongDirectory, expanded.Fingerprint);
        queue.MarkRegistered(job.Id);
    }

    private static async Task TestDownloadOverlap(RemoteLibrarySettings settings)
    {
        const string line = "yarg-download|none|opus|123|123|NA|finished|abcdefghijk|251|webm";
        Check(AuthorizedVideoAcquisition.TryAudioFile(line, "abcdefghijk", out var file) && file == "source.f251.webm" &&
            AuthorizedVideoAcquisition.TryReadDownloadProgress(line, out var detail, out var fraction) && detail == "Audio" && fraction == 1,
            "finished split audio is tied to the selected video and regular progress");
        Check(new[] { line.Replace("finished", "downloading"), line.Replace("251", "../escape"), line.Replace("webm", "mkv"),
            line.Replace("abcdefghijk", "wrongsource"), line.Replace("none", "vp9"), line + "|untrusted" }
            .All(value => !AuthorizedVideoAcquisition.TryAudioFile(value, "abcdefghijk", out _)),
            "partial, wrong-ID, mixed and unsafe progress records cannot start charting");
        if (OperatingSystem.IsWindows() || Environment.ProcessorCount < 4) return;

        var root = Directory.CreateDirectory(Path.Combine(Root, "early-download")).FullName;
        var isolated = new RemoteLibrarySettings { PluginRoot = Path.Combine(root, "plugins"), ModelRoot = root,
            StorageRoot = Path.Combine(root, "jobs"), NodePath = Node, DownloadPermissionConfirmed = true,
            YtDlpPath = Path.Combine(root, "downloader") };
        var folder = Directory.CreateDirectory(Path.Combine(isolated.PluginRoot, "fixture")).FullName;
        var fixture = new ChartPlugins(settings).Discover().Single();
        var worker = File.ReadAllText(Path.Combine(fixture.Directory, "worker.cjs"));
        fixture.Id = isolated.Generation.PluginId;
        fixture.SupportsInlineModelSetup = true;
        fixture.SupportsEarlyAudioGeneration = true;
        isolated.Generation.ModelId = fixture.Models[0].Id;
        isolated.Generation.Device = "cpu";
        File.WriteAllText(Path.Combine(folder, "plugin.json"), JsonConvert.SerializeObject(fixture));
        File.WriteAllText(Path.Combine(folder, "worker.cjs"), worker.Replace("if(r.method==='generate'){", @"if(r.method==='generate'){
const name=path.basename(p.outputDirectory);
fs.appendFileSync(path.join(p.modelRoot,p.track.VideoId),name+' ');
if(p.track.VideoId==='cancelrun01'&&name==='early'){setInterval(()=>{},1000);return;}
if(p.track.VideoId==='failchart01'&&name==='early'){process.exit(1);}"));
        var plugins = new ChartPlugins(isolated);
        plugins.SetTrust(plugins.Discover().Single(), true);

        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-i", Path.Combine(Root, "original.mkv"),
            "-map", "0:a:0", "-c:a", "copy", "audio.webm" }, root, null, null, Token, 30);
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-i", "audio.webm", "-i", Path.Combine(Root, "original.mkv"),
            "-map", "0:a:0", "-map", "1:v:0", "-c", "copy", "merged.mkv" }, root, null, null, Token, 30);
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-itsoffset", "0.5", "-i", "audio.webm",
            "-i", Path.Combine(Root, "original.mkv"), "-map", "0:a:0", "-map", "1:v:0", "-c", "copy", "shifted.mkv" }, root, null, null, Token, 30);
        File.WriteAllText(isolated.YtDlpPath, @"#!/usr/bin/env node
const fs=require('fs'),path=require('path'),args=process.argv.slice(2);
const id=args[args.length-1].slice(-11),dir=__dirname;
if(!args[args.indexOf('--format')+1].startsWith('bestaudio+bestvideo[') ||
   args[args.indexOf('--concurrent-fragments')+1]!=='8'||!args.includes('--abort-on-unavailable-fragments'))process.exit(2);
fs.copyFileSync(path.join(dir,'audio.webm'),'source.f251.webm');
console.log('yarg-download|none|vorbis|123|123|NA|finished|'+id+'|251|webm');
let tries=0;
const poll=setInterval(()=>{
 if(++tries>500)process.exit(3);
 if(!fs.existsSync(path.join(dir,id))||id==='cancelrun01')return;
 clearInterval(poll);
 fs.copyFileSync(path.join(dir,id==='shiftedid01'?'shifted.mkv':'merged.mkv'),'source.mkv');
 console.log(id==='wronglast01'?'otherid0001':id);
},25);
");
        File.SetUnixFileMode(isolated.YtDlpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var queue = new SongImportQueue(isolated, plugins, new AuthorizedVideoAcquisition(isolated), RemoteLibraryRuntime.ValidateChart);
        await queue.Recovery;
        string reference = null;
        foreach (var id in new[] { "matching001", "shiftedid01", "failchart01", "wronglast01", "cancelrun01" })
        {
            var track = new RemoteTrack { VideoId = id, Title = id };
            int revision = queue.RegistrationRevision;
            var job = queue.Enqueue(track);
            var trace = Path.Combine(root, id);
            if (id == "cancelrun01")
            {
                await WaitForCondition(() => File.Exists(trace));
                queue.Cancel(job.Id);
            }
            await WaitForCondition(() => queue.ActiveJobs == 0);
            var saved = queue.FindByTrack(track);
            var path = Path.Combine(isolated.StorageRoot, "Jobs", job.Id, "early");
            Check(!Directory.Exists(path), "speculative worker releases staging files for " + id);
            if (id is "wronglast01" or "cancelrun01")
            {
                Check(saved.Stage == (id == "wronglast01" ? ImportStage.Failed : ImportStage.Cancelled) &&
                    revision == queue.RegistrationRevision && !Directory.Exists(saved.SongDirectory),
                    "no publication on late ID rejection or cancellation: " + id);
                continue;
            }
            Check(saved.Stage == ImportStage.Registration && revision + 1 == queue.RegistrationRevision &&
                File.ReadAllText(trace).Trim() == (id == "matching001" ? "early" : "early package"),
                "only a verified matching early chart avoids a second generation: " + id + " " + saved.Error);
            if (reference == null) reference = saved.Files["song.ogg"];
            Check((saved.Files["song.ogg"] != reference) == (id == "shiftedid01"),
                "final merged timeline determines the packaged audio: " + id);
            queue.MarkRegistered(job.Id);
        }
    }

    private static async Task TestImportCheckpoints(RemoteLibrarySettings settings)
    {
        var isolated = JsonConvert.DeserializeObject<RemoteLibrarySettings>(JsonConvert.SerializeObject(settings));
        isolated.StorageRoot = Path.Combine(Root, "checkpoint-state");
        var plugins = new ChartPlugins(isolated);
        var original = Path.Combine(Root, "original.mkv");
        var acquisition = new AuthorizedVideoAcquisition(isolated);
        var queue = new SongImportQueue(isolated, plugins, acquisition, RemoteLibraryRuntime.ValidateChart);
        await queue.Recovery;
        foreach (var id in new[] { "retrymedia1", "retrychart1" })
        {
            var track = new RemoteTrack { VideoId = id, Title = id };
            isolated.LocalVideos[track.Identity] = original;
            var job = queue.Enqueue(track);
            await WaitForCondition(() => queue.ActiveJobs == 0 && queue.FindByTrack(track).Stage == ImportStage.Failed);
            var workspace = Path.Combine(isolated.StorageRoot, "Jobs", job.Id);
            var package = Path.Combine(workspace, "package");
            var mediaPath = Path.Combine(package, "video.webm");
            var sourcePath = Path.Combine(workspace, "source.mkv");
            var sourceTime = File.GetLastWriteTimeUtc(sourcePath);
            var videoTime = File.GetLastWriteTimeUtc(mediaPath);
            var videoHash = SafePath.FileHash(mediaPath);
            var generated = Path.Combine(package, "notes.chart");
            var chartHash = File.Exists(generated) ? SafePath.FileHash(generated) : null;
            Check(File.Exists(Path.Combine(workspace, "source.receipt.json")) && File.Exists(Path.Combine(workspace, "prepared.json")),
                "verified acquisition and media survive a later import failure");
            if (id == "retrychart1")
            {
                Directory.Delete(Path.Combine(package, "song.ini"));
                queue.Retry(job.Id);
            }
            else
            {
                var retry = job.Options.Copy();
                retry.Seed = 734;
                retry.Difficulties = new[] { "hard" };
                queue.Retry(job.Id, retry);
            }
            await WaitFor(queue, ImportStage.Registration);
            var complete = queue.FindByTrack(track);
            if (id == "retrymedia1")
                Check(complete.Options.Seed == 734 && complete.Options.Difficulties.SequenceEqual(new[] { "hard" }) &&
                    complete.Id == job.Id,
                    "edited failed import reuses the original job and persists replacement settings");
            Check(SafePath.FileHash(Path.Combine(complete.SongDirectory, "video.webm")) == videoHash &&
                File.GetLastWriteTimeUtc(Path.Combine(complete.SongDirectory, "video.webm")) == videoTime,
                "retry reuses the encoded video byte-for-byte without re-encoding");
            Check(File.ReadAllText(Path.Combine(isolated.ModelRoot, id)) == (id == "retrychart1" ? "1" : "2"),
                "retry invokes inference only if a validated completed chart was not available");
            if (chartHash != null)
                Check(SafePath.FileHash(Path.Combine(complete.SongDirectory, "notes.chart")) == chartHash,
                    "packaging failure retains the exact generated chart");
            queue.MarkRegistered(job.Id);
        }
        var localTrack = new RemoteTrack { VideoId = "localcache1", Title = "Local source cache" };
        var localPath = Path.Combine(Root, "local-cache-original.mkv");
        File.Copy(original, localPath, true);
        isolated.LocalVideos[localTrack.Identity] = localPath;
        var sourceWorkspace = Path.Combine(Root, "local-source-cache");
        Directory.CreateDirectory(sourceWorkspace);
        var source = await acquisition.Acquire(localTrack, sourceWorkspace, null, Token, 720);
        var firstHash = SafePath.FileHash(source);
        File.AppendAllText(source, "corrupt");
        await acquisition.Acquire(localTrack, sourceWorkspace, null, Token, 720);
        Check(SafePath.FileHash(source) == firstHash, "corrupt acquired media is replaced");
        File.AppendAllText(localPath, "changed source");
        await acquisition.Acquire(localTrack, sourceWorkspace, null, Token, 720);
        Check(SafePath.FileHash(source) == SafePath.FileHash(localPath) && SafePath.FileHash(source) != firstHash,
            "changed authorized local source invalidates acquisition cache");
    }

    private sealed class ConcurrentAcquisition : IMediaAcquisition
    {
        public int Started;
        public readonly TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token, int maxHeight = 0)
        {
            Interlocked.Increment(ref Started);
            await Release.Task.WaitAsync(token);
            throw new OperationCanceledException();
        }
    }

    private static async Task TestParallelAcquisition(RemoteLibrarySettings settings)
    {
        settings.StorageRoot = Path.Combine(Root, "parallel-import-state");
        var acquisition = new ConcurrentAcquisition();
        var queue = new SongImportQueue(settings, new ChartPlugins(settings), acquisition);
        var jobs = Enumerable.Range(1, 4).Select(i => queue.Enqueue(new RemoteTrack { VideoId = "parallel00" + i, Title = "Parallel " + i })).ToArray();
        for (int attempt = 0; attempt < 50 && Volatile.Read(ref acquisition.Started) < 3; attempt++) await Task.Delay(25);
        Check(Volatile.Read(ref acquisition.Started) == 3, "three downloads run concurrently while the fourth waits");
        foreach (var job in jobs) queue.Cancel(job.Id);
        acquisition.Release.TrySetResult(true);
        for (int attempt = 0; attempt < 50 && queue.Snapshot().Any(job => job.Stage != ImportStage.Cancelled); attempt++) await Task.Delay(25);
        Check(queue.Snapshot().All(job => job.Stage == ImportStage.Cancelled), "parallel downloads and a waiting download cancel cleanly");
        var discarded = queue.Enqueue(new RemoteTrack { VideoId = "parallel005", Title = "Discarded" });
        queue.Cancel(discarded.Id, discard: true);
        for (int attempt = 0; attempt < 50 && queue.Snapshot().Any(job => job.Id == discarded.Id); attempt++) await Task.Delay(25);
        Check(!queue.Snapshot().Any(job => job.Id == discarded.Id) &&
            !File.Exists(Path.Combine(settings.StorageRoot, "Jobs", discarded.Id + ".json")) &&
            !Directory.Exists(Path.Combine(settings.StorageRoot, "Jobs", discarded.Id)), "inline cancellation discards the row, journal and partial files");
    }

    private sealed class PausingAcquisition : IMediaAcquisition
    {
        public int Started;
        public int Stopping;
        public int ReusedPartial;
        public readonly TaskCompletionSource<bool> AllowStop = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress,
            CancellationToken token, int maxHeight = 0)
        {
            var partial = Path.Combine(workspace, "source.part");
            if (File.Exists(partial)) Interlocked.Increment(ref ReusedPartial);
            else File.WriteAllText(partial, track.VideoId);
            Interlocked.Increment(ref Started);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                Interlocked.Increment(ref Stopping);
                await AllowStop.Task;
            }
            throw new InvalidOperationException("Expected acquisition cancellation.");
        }
    }

    private static async Task TestPauseAndResumeImports(RemoteLibrarySettings settings)
    {
        settings.StorageRoot = Path.Combine(Root, "paused-import-state");
        var plugins = new ChartPlugins(settings);
        var initialQueue = new SongImportQueue(settings, plugins, new ConcurrentAcquisition());
        var cancelled = initialQueue.Enqueue(new RemoteTrack { VideoId = "stopsong000", Title = "Explicitly cancelled" });
        initialQueue.Cancel(cancelled.Id);
        await WaitForCondition(() => initialQueue.Snapshot().Single().Stage == ImportStage.Cancelled);

        var acquisition = new PausingAcquisition();
        var queue = new SongImportQueue(settings, plugins, acquisition);
        await queue.Recovery;

        var started = acquisition.Started;
        for (int i = 1; i <= 4; i++)
            queue.Enqueue(new RemoteTrack { VideoId = "pausesong0" + i, Title = "Pause " + i });
        await WaitForCondition(() => Volatile.Read(ref acquisition.Started) == started + 3);
        var visible = queue.SearchJobs(new HashSet<string> { "pausesong01" }, out int activeCount);
        Check(activeCount == 4 && visible.Count == 1 && visible.ContainsKey("pausesong01"),
            "search rows copy matching jobs and count active downloads across the queue");
        var stopped = acquisition.Stopping;
        queue.PauseImports();
        await WaitForCondition(() => Volatile.Read(ref acquisition.Stopping) == stopped + 3);
        queue.ResumeImports();
        Check(acquisition.Started == started + 3, "reopening waits for in-flight downloads to stop before retrying them");
        acquisition.AllowStop.SetResult(true);
        await WaitForCondition(() => Volatile.Read(ref acquisition.Started) == started + 6);
        Check(acquisition.ReusedPartial > 0, "resumed downloads reuse their original partial workspace");

        queue.PauseImports();
        await WaitForCondition(() => queue.ActiveJobs == 0);
        Check(queue.Snapshot().Count(job => job.Stage == ImportStage.Interrupted && job.ResumeOnOpen) == 4,
            "closing pauses active and waiting downloads without discarding them");

        var recoveredAcquisition = new PausingAcquisition();
        var reopened = new SongImportQueue(settings, plugins, recoveredAcquisition, startPaused: true);
        reopened.ResumeImports();
        await reopened.Recovery;
        await WaitForCondition(() => Volatile.Read(ref recoveredAcquisition.Started) == 3);
        Check(reopened.Snapshot().Any(job => job.Id == cancelled.Id && job.Stage == ImportStage.Cancelled) &&
            reopened.Snapshot().Count(job => job.Stage is ImportStage.Queued or ImportStage.Acquisition) == 4,
            "opening during startup recovery retries paused downloads and leaves manual cancellations alone");
        reopened.PauseImports();
        recoveredAcquisition.AllowStop.SetResult(true);
        await WaitForCondition(() => reopened.ActiveJobs == 0);
    }

    private static async Task WaitForCondition(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Timed out waiting for the download queue.");
    }

    private static async Task TestGpuSwitch(RemoteLibrarySettings settings, string device = "webgpu", bool cpuOnly = false)
    {
        settings.StorageRoot = Path.Combine(Root, "gpu-switch-state-" + (cpuOnly ? "resolved" : device));
        var track = new RemoteTrack { VideoId = cpuOnly ? "auto-cpu000" : device == "auto" ? "auto-switc0" : "gpu-switch0", Title = "Device choice during gameplay" };
        string running = cpuOnly ? "cpu-fixture-running" : "gpu-fixture-running";
        settings.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
        var gameplay = false;
        settings.Generation.Device = device;
        try
        {
            var queue = new SongImportQueue(settings, new ChartPlugins(settings), new AuthorizedVideoAcquisition(settings),
                prioritizeGameplay: () => Volatile.Read(ref gameplay));
            queue.Enqueue(track);
            for (int attempt = 0; attempt < 200 && queue.Snapshot().Single().Detail != running; attempt++)
                await Task.Delay(50);
            Check(queue.Snapshot().Single().Detail == running, device + " reaches the worker unchanged in the menu");
            Volatile.Write(ref gameplay, true);
            await WaitFor(queue, ImportStage.Registration);
            Check(queue.Snapshot().Single().Options.Device == device, cpuOnly ?
                "gameplay keeps an Auto worker that has committed to CPU without restarting it" :
                "gameplay switches a running GPU job to CPU without changing the saved device preference");
        }
        finally { settings.Generation.Device = "auto"; }
    }
    private static async Task TestSharedImports(RemoteLibrarySettings settings)
    {
        settings.StorageRoot = Path.Combine(Root, "shared-import-state");
        settings.SharedSongFolder = Path.Combine(Root, "YARG and Clone Hero songs");
        Directory.CreateDirectory(settings.SharedSongFolder);
        var track = new RemoteTrack { VideoId = "SharedSong1", Title = "Shared Song", Artist = "Test artist" };
        settings.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
        var plugins = new ChartPlugins(settings);
        var acquisition = new AuthorizedVideoAcquisition(settings);
        var queue = new SongImportQueue(settings, plugins, acquisition, RemoteLibraryRuntime.ValidateChart);
        var job = queue.Enqueue(track);
        await WaitFor(queue, ImportStage.Registration);
        var parent = settings.SharedSongFolder;
        Check(Path.GetDirectoryName(job.SongDirectory) == Path.Combine(parent, "RemoteSongs", "Songs"),
            "generated package lands in the folder scanned by both games");
        var scratch = Path.Combine(Root, "private-package");
        var published = Path.Combine(Root, "verified-move");
        Directory.CreateDirectory(scratch);
        foreach (var file in Directory.GetFiles(job.SongDirectory))
            File.Copy(file, Path.Combine(scratch, Path.GetFileName(file)));
        var privateFile = Path.Combine(scratch, "private.tmp");
        File.WriteAllText(privateFile, "worker scratch");
        Check(!SongImportQueue.TryMoveVerifiedPackage(scratch, published, "video.webm") &&
            File.Exists(privateFile) && !Directory.Exists(published), "extra worker files prevent bulk publication");
        File.Delete(privateFile);
        Check(SongImportQueue.TryMoveVerifiedPackage(scratch, published, "video.webm") && !Directory.Exists(scratch),
            "verified shared song publishes by same-volume rename");
        SongImportQueue.VerifyCompleted(published, job.Fingerprint);
        Scan(parent, 1);
        Check(!Directory.Exists(Path.Combine(parent, "RemoteSongs", "Jobs")),
            "downloads, journals and inference work stay outside the shared song folder");

        queue.SetSharedSongFolder(Path.Combine(Root, "New destination"));
        Check(queue.Enqueue(track).Id == job.Id, "changing the destination live preserves deduplication");
        var secondTrack = new RemoteTrack { VideoId = "SharedSong2", Title = "Second Shared Song", Artist = "Test artist" };
        settings.LocalVideos[secondTrack.Identity] = Path.Combine(Root, "original.mkv");
        var second = queue.Enqueue(secondTrack);
        Check(Path.GetDirectoryName(second.SongDirectory) == queue.SongsRoot && second.SongDirectory != job.SongDirectory,
            "new imports use the newly selected folder without restarting");
        await WaitFor(queue, ImportStage.Registration);
        queue.MarkRegistered(second.Id);
        queue.Remove(second.Id);

        // Simulate a stop after the destination rename but before chart publication.
        var chart = Path.Combine(job.SongDirectory, "notes.chart");
        File.Move(chart, Path.Combine(job.SongDirectory, "chart.pending"));
        Scan(parent, 0);
        settings.SharedSongFolder = Path.Combine(Root, "New destination");
        var recovered = new SongImportQueue(settings, plugins, acquisition);
        await recovered.Recovery;
        Check(recovered.Snapshot().Single().SongDirectory == job.SongDirectory && File.Exists(chart),
            "restart finishes a pending publication in its original destination");
        Check(recovered.PendingRegistration().Single().Id == job.Id,
            "a recovered publication still requests registration");
        Scan(parent, 1);
        Check(recovered.Enqueue(track).Id == job.Id, "switching scan folders does not duplicate the same video");
        recovered.MarkRegistered(job.Id);
        var manual = Path.Combine(parent, "Manual Song");
        Directory.CreateDirectory(manual);
        File.WriteAllText(Path.Combine(manual, "keep"), "untouched");
        recovered.Remove(job.Id);
        Check(!Directory.Exists(job.SongDirectory) && File.Exists(Path.Combine(manual, "keep")),
            "shared import removal preserves other files in the scan folder");
    }

    private static void TestDestinationSettings()
    {
        PathHelper.PersistentDataPath = Path.Combine(Root, "runtime-settings");
        PathHelper.StreamingAssetsPath = Path.Combine(Root, "streaming-assets");
        var scanFolders = SettingsManager.Settings.SongFolders;
        scanFolders.Add(Path.Combine(Root, "first scanned folder"));
        scanFolders.Add(Path.Combine(Root, "second scanned folder"));
        var runtime = RemoteLibraryRuntime.Instance;
        Check(runtime.Queue.SongsRoot == Path.Combine(scanFolders[0], "RemoteSongs", "Songs"),
            "charting defaults to the first configured scan folder");
        runtime.SetSharedSongFolder(scanFolders[1]);
        var saved = JObject.Parse(File.ReadAllText(Path.Combine(PathHelper.PersistentDataPath, "remote-library.json")));
        Check((string)saved["SharedSongFolder"] == scanFolders[1] &&
            runtime.Queue.SongsRoot == Path.Combine(scanFolders[1], "RemoteSongs", "Songs"),
            "chosen scan folder is applied immediately and persisted");
    }

    private static async Task TestOffsetPreparation(RemoteLibrarySettings settings)
    {
        var original = Path.Combine(Root, "delayed-video.mkv");
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-itsoffset", "0.5", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=20",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "3", "-c:v", "libvpx", "-c:a", "libvorbis", original }, Root, null, null, Token, 60);
        var output = Path.Combine(Root, "delayed-package"); Directory.CreateDirectory(output);
        var prepared = await new MediaPreparation(settings).Prepare(original, output, Token);
        Check(Math.Abs(prepared.VideoStartMilliseconds + 500) <= 20, "source video delay preserved through native millisecond offset");
        Check(prepared.VideoEndMilliseconds > 2000 && prepared.VideoEndMilliseconds <= 3000, "normalized video end time measures actual prepared video");
        async Task<string> DecodedVideoHash(string input) => await WorkerProcess.Run("ffmpeg", new[]
        {
            "-nostdin", "-v", "error", "-i", input, "-map", "0:V:0", "-an", "-f", "hash", "-"
        }, Root, null, null, Token, 30);
        var copied = Path.Combine(output, "video.webm");
        Check(await DecodedVideoHash(original) == await DecodedVideoHash(copied),
            "compatible delayed VP8 is copied without changing decoded frames");
        var probe = JObject.Parse(await WorkerProcess.Run("ffprobe", new[]
        { "-v", "error", "-show_streams", "-of", "json", copied }, Root, null, null, Token, 30));
        Check(Math.Abs((double?)probe["streams"][0]["start_time"] ?? double.MaxValue) < 0.001,
            "copied video starts at the normalized timeline origin");
    }
    private static async Task TestEarlyAudioPreparation(RemoteLibrarySettings settings)
    {
        var original = Path.Combine(Root, "delayed-video.mkv");
        var sequential = Path.Combine(Root, "delayed-package");
        var output = Path.Combine(Root, "early-audio-package");
        Directory.CreateDirectory(output);
        string readyHash = null;
        var progress = new List<double>();
        var prepared = await new MediaPreparation(settings).Prepare(original, output, Token,
            (stage, fraction) => progress.Add(fraction), audioReady: () =>
        {
            Check(readyHash == null, "audio readiness signals exactly once");
            readyHash = SafePath.FileHash(Path.Combine(output, "song.ogg"));
        });
        Check(progress.Count > 1 && progress.SequenceEqual(progress.OrderBy(value => value)) && progress.All(x => x >= 0 && x <= 1),
            "overlapping audio and video preparation reports monotone progress");
        Check(readyHash == SafePath.FileHash(Path.Combine(output, "song.ogg")) && Math.Abs(prepared.VideoStartMilliseconds + 500) <= 20,
            "early signal exposes complete final audio and retains video delay");
        async Task<string> Hash(string directory, string name) => await WorkerProcess.Run("ffmpeg", new[]
        { "-nostdin", "-v", "error", "-i", Path.Combine(directory, name), "-f", "hash", "-" },
            Root, null, null, Token, 30);
        Check(await Hash(sequential, "song.ogg") == await Hash(output, "song.ogg") &&
            await Hash(sequential, "video.webm") == await Hash(output, "video.webm"),
            "split preparation preserves decoded audio and video exactly");
        Check(SafePath.FileHash(Path.Combine(sequential, "song.ogg")) == SafePath.FileHash(Path.Combine(output, "song.ogg")),
            "rebuilding prepared audio preserves the exact file identity used by inference checkpoints");
    }

    private static async Task TestNativeVideoPreparation(RemoteLibrarySettings settings)
    {
        foreach (var (codec, encoder) in new[] { ("vp9", "libvpx-vp9"), ("av1", "libaom-av1") })
        {
            var source = Path.Combine(Root, "native-" + codec + ".mkv");
            var output = Path.Combine(Root, "native-" + codec + "-package");
            Directory.CreateDirectory(output);
            await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=12",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "2",
                "-c:v", encoder, "-cpu-used", "6", "-threads", "2", "-c:a", "libvorbis", source }, Root, null, null, Token, 60);
            var prepared = await new MediaPreparation(settings).Prepare(source, output, Token, videoMode: VideoPreparationMode.Native);
            var video = Path.Combine(output, prepared.VideoFile);
            var probe = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] { "-v", "error", "-show_streams", "-of", "json", video },
                Root, null, null, Token, 30));
            async Task<string> Hash(string file) => await WorkerProcess.Run("ffmpeg", new[] {
                "-v", "error", "-i", file, "-map", "0:v:0", "-f", "hash", "-" }, Root, null, null, Token, 30);
            Check(prepared.VideoFile == "video.webm" && (string)probe["streams"][0]["codec_name"] == codec &&
                await Hash(source) == await Hash(video), "native " + codec + " remux retains decoded original frames");
        }

        var h264 = Path.Combine(Root, "delayed-h264.mkv");
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-itsoffset", "0.5", "-f", "lavfi",
            "-i", "testsrc2=size=160x120:rate=24", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "3",
            "-c:v", "libx264", "-bf", "3", "-threads", "2", "-c:a", "libvorbis", h264 }, Root, null, null, Token, 60);
        async Task<string> Frames(string file) => await WorkerProcess.Run("ffmpeg", new[] {
            "-v", "error", "-i", file, "-map", "0:v:0", "-vf", "setpts=PTS-STARTPTS", "-f", "hash", "-" }, Root, null, null, Token, 30);
        var native = Directory.CreateDirectory(Path.Combine(Root, "native-mp4")).FullName;
        var copy = await new MediaPreparation(settings).Prepare(h264, native, Token, videoMode: VideoPreparationMode.Native);
        var mp4 = Path.Combine(native, copy.VideoFile);
        var info = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] {
            "-v", "error", "-show_streams", "-of", "json", mp4 }, Root, null, null, Token, 30));
        Check(copy.VideoFile == "video.mp4" && (string)info["streams"].Single()["codec_name"] == "h264" &&
            await Frames(h264) == await Frames(mp4), "native H.264 keeps original frames in a silent MP4");
        Check(Math.Abs((double)info["streams"][0]["start_time"]) < 0.001 && Math.Abs(copy.VideoStartMilliseconds + 500) < 20,
            "H.264 B-frame reordering preserves the original video offset");
        var compatible = Directory.CreateDirectory(Path.Combine(Root, "compatible-mp4")).FullName;
        var old = await new MediaPreparation(settings).Prepare(h264, compatible, Token, videoMode: VideoPreparationMode.Compatible);
        Check(old.VideoFile == "video.webm" && SafePath.FileHash(Path.Combine(compatible, "song.ogg")) ==
            SafePath.FileHash(Path.Combine(native, "song.ogg")), "compatible mode retains VP8 with identical gameplay audio");

        var fallback = Path.Combine(Root, "hardware-fallback");
        Directory.CreateDirectory(fallback);
        WorkerProcess.FrameBudget.SetGameplay(true);
        try
        {
            var prepared = await new MediaPreparation(settings).Prepare(Path.Combine(Root, "four-k.mkv"), fallback,
                Token, maxHeight: 480, videoMode: VideoPreparationMode.Hardware);
            Check(prepared.VideoFile == "video.webm" && File.Exists(Path.Combine(fallback, "video.webm")) &&
                !File.Exists(Path.Combine(fallback, "video.mp4")), "gameplay suppresses hardware encoding and preserves a compatible fallback");
        }
        finally { WorkerProcess.FrameBudget.SetGameplay(false); }
    }

    private static async Task TestLargeVideoPreparation(RemoteLibrarySettings settings)
    {
        var original = Path.Combine(Root, "four-k.mkv");
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=3840x2160:rate=1",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "1", "-c:v", "ffv1", "-threads", "2", "-c:a", "libvorbis", original }, Root, null, null, Token, 60);
        var output = Path.Combine(Root, "four-k-package"); Directory.CreateDirectory(output);
        double fraction = 0;
        await new MediaPreparation(settings).Prepare(original, output, Token, (stage, value) => fraction = Math.Max(fraction, value));
        var probe = JObject.Parse(await WorkerProcess.Run("ffprobe", new[] { "-v", "error", "-show_streams", "-of", "json", Path.Combine(output, "video.webm") }, Root, null, null, Token, 30));
        var stream = probe["streams"].Single(s => (string)s["codec_type"] == "video");
        Check((int)stream["width"] == 1920 && (int)stream["height"] == 1080 && (string)stream["sample_aspect_ratio"] == "1:1",
            "4K original prepares as a bounded 1080p native video with preserved display aspect ratio");
        Check(fraction > 0 && fraction <= 1, "real FFmpeg conversion reports bounded preparation progress");
    }
    private static void Scan(string songsRoot, int expected)
    {
        var cache = CacheHandler.RunScan(false, Path.Combine(Root, "cache.bin"), Path.Combine(Root, "badsongs.txt"), false, new List<string> { songsRoot });
        var songs = cache.Entries.Values.SelectMany(s => s).ToArray();
        Check(songs.Length == expected, "real YARG.Core scanner registers packaged song (" + songs.Length + ")");
        foreach (var song in songs)
        {
            Check(!song.LoadChart().FiveFretGuitar.IsEmpty, "real YARG chart loader finds playable guitar notes");
            using var background = song.LoadBackground(false, false);
            Check(background?.Type == BackgroundType.Video && Math.Abs(song.VideoStartTimeMilliseconds) < 50 && song.VideoEndTimeMilliseconds > 0 && song.VideoLoop == false, "existing YARG background system selects video with correct timing metadata");
        }
    }
    private static async Task RemoteImport(bool mediaOnly)
    {
        var pluginRoot = Environment.GetEnvironmentVariable("YARG_REAL_PLUGIN_ROOT") ?? throw new Exception("Set YARG_REAL_PLUGIN_ROOT.");
        var modelRoot = Environment.GetEnvironmentVariable("YARG_REAL_MODEL_ROOT") ?? throw new Exception("Set YARG_REAL_MODEL_ROOT.");
        var downloader = Environment.GetEnvironmentVariable("YARG_YTDLP") ?? "yt-dlp";
        var wanted = Environment.GetEnvironmentVariable("YARG_TEST_VIDEO_ID") ?? "HOfdboHvshg";
        RemoteTrack track = null;
        if (mediaOnly)
        {
            var metadataFile = Environment.GetEnvironmentVariable("YARG_TRACK_METADATA") ?? throw new Exception("Set YARG_TRACK_METADATA to the actual yt-dlp metadata JSONL.");
            var metadata = File.ReadLines(metadataFile).Select(JObject.Parse).Single(item => (string)item["id"] == wanted);
            track = new RemoteTrack { VideoId = wanted, Title = (string)metadata["title"], Artist = (string)metadata["channel"], DurationSeconds = (int?)metadata["duration"] ?? 0 };
            Check(track.VideoId == wanted, "actual resolved metadata preserves the authorized selected video's exact identity (catalog search checked separately)");
        }
        else
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            var provider = new YouTubeMusicProvider(http);
            var query = Environment.GetEnvironmentVariable("YARG_TEST_QUERY") ?? "Sintel";
            var page = await provider.Search(query, null, Token);
            for (int i = 0; i < 4; i++)
            {
                track = page.Tracks.SingleOrDefault(t => t.VideoId == wanted);
                if (track != null || page.Continuation == null) break;
                page = await provider.Search(query, page.Continuation, Token);
            }
            Check(track != null, "live search returns the exact authorized Blender trailer selected for the integration test");
        }
        var settings = new RemoteLibrarySettings
        {
            PluginRoot = pluginRoot, ModelRoot = modelRoot, StorageRoot = Path.Combine(Root, "remote-import"),
            NodePath = Node, YtDlpPath = downloader, DownloadPermissionConfirmed = true
        };
        settings.Generation.Device = "cpu";
        var plugins = new ChartPlugins(settings);
        var plugin = plugins.Discover().Single(p => p.Id == settings.Generation.PluginId);
        settings.TrustedPlugins[plugin.Id] = plugin.Digest;
        var queue = new SongImportQueue(settings, plugins, new AuthorizedVideoAcquisition(settings), RemoteLibraryRuntime.ValidateChart);
        var lastStatus = "";
        queue.Changed += () =>
        {
            var job = queue.Snapshot().LastOrDefault();
            if (job == null) return;
            var status = job.Stage + " " + job.Detail;
            if (status != lastStatus) { lastStatus = status; Console.WriteLine("REMOTE " + status); }
        };
        await queue.Recovery;
        var prior = queue.Snapshot().LastOrDefault(job => job.Track.Identity == track.Identity);
        ImportJob selected;
        if (prior != null && (prior.Stage == ImportStage.Failed || prior.Stage == ImportStage.Interrupted))
        {
            queue.Retry(prior.Id); selected = prior;
        }
        else selected = queue.Enqueue(track);
        await WaitFor(queue, ImportStage.Registration);
        var finished = queue.Snapshot().Single();
        SongImportQueue.VerifyCompleted(finished.SongDirectory, finished.Fingerprint);
        var cache = CacheHandler.RunScan(false, Path.Combine(Root, "remote-cache.bin"), Path.Combine(Root, "remote-badsongs.txt"), false, new List<string> { queue.SongsRoot });
        var song = cache.Entries.Values.SelectMany(list => list).Single();
        Check(!song.LoadChart().FiveFretGuitar.IsEmpty, "real downloaded-video chart loads into the normal YARG Core library");
        using var background = song.LoadBackground(false, false);
        Check(background?.Type == BackgroundType.Video, "the exact downloaded video's prepared original visuals are selected by the normal background loader");
        queue.MarkRegistered(selected.Id);
        File.WriteAllText(Path.Combine(Root, "ATTRIBUTION.txt"), "Sintel Trailer — (c) copyright Blender Foundation | durian.blender.org. CC BY 3.0. https://durian.blender.org/sharing/\nPrepared audio/video and generated gameplay chart are derivatives used for this local integration test. Source video: https://www.youtube.com/watch?v=" + wanted + "\n");
        Console.WriteLine((mediaOnly ? "Resolved metadata" : "Remote search") + " -> exact video acquisition -> preparation -> real Fretformer inference -> Core song/chart/video loading passed. Unity gameplay remains a separate test.");
        Console.WriteLine("Imported song: " + finished.SongDirectory);
    }
    private static async Task RealQueueBenchmark()
    {
        var pluginRoot = Environment.GetEnvironmentVariable("YARG_REAL_PLUGIN_ROOT") ?? throw new Exception("Set YARG_REAL_PLUGIN_ROOT.");
        var modelRoot = Environment.GetEnvironmentVariable("YARG_REAL_MODEL_ROOT") ?? throw new Exception("Set YARG_REAL_MODEL_ROOT.");
        var demo = Path.Combine(pluginRoot, "Autochart", "runtime", "autochart", "fixtures", "demo", "autochart-demo-30s.wav");
        var settings = new RemoteLibrarySettings { PluginRoot = pluginRoot, ModelRoot = modelRoot,
            StorageRoot = Path.Combine(Root, "queue-benchmark"), NodePath = Node };
        settings.Generation.Device = "cpu";
        settings.Generation.Difficulties = new[] { "expert" };
        var plugins = new ChartPlugins(settings);
        var plugin = plugins.Discover().Single(p => p.Id == "org.yarg.autochart");
        settings.TrustedPlugins[plugin.Id] = plugin.Digest;
        var tracks = new List<RemoteTrack>();
        var durations = new[] { 120, 180, 240 };
        for (int i = 0; i < durations.Length; i++)
        {
            var track = new RemoteTrack { VideoId = "QueueTest" + (i + 1).ToString("00"),
                Title = "Queue " + durations[i] + " seconds", Artist = "Procedural fixture" };
            var video = Path.Combine(Root, track.VideoId + ".mkv");
            await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=12", "-stream_loop", "-1", "-i", demo,
                "-t", durations[i].ToString(CultureInfo.InvariantCulture), "-c:v", "libvpx", "-deadline", "realtime",
                "-cpu-used", "8", "-threads", "2", "-b:v", "200k", "-c:a", "libvorbis", video },
                Root, null, null, Token, 180);
            settings.LocalVideos[track.Identity] = video;
            tracks.Add(track);
        }
        var queue = new SongImportQueue(settings, plugins, new AuthorizedVideoAcquisition(settings), RemoteLibraryRuntime.ValidateChart);
        await queue.Recovery;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var stages = new Dictionary<string, Dictionary<string, double>>();
        var warnings = new Dictionary<string, HashSet<string>>();
        var metricsGate = new object();
        void Record()
        {
            var snapshot = queue.Snapshot();
            lock (metricsGate)
            {
                foreach (var job in snapshot)
                {
                    if (!stages.TryGetValue(job.Id, out var times))
                        stages[job.Id] = times = new Dictionary<string, double>();
                    if (!times.ContainsKey(job.Stage.ToString()))
                    {
                        times[job.Stage.ToString()] = clock.Elapsed.TotalSeconds;
                        Console.WriteLine("QUEUE " + job.Track.VideoId + " " + job.Stage + " " + clock.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture));
                    }
                    if (job.Detail.Contains("model coverage warning", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!warnings.TryGetValue(job.Id, out var details))
                            warnings[job.Id] = details = new HashSet<string>();
                        details.Add(job.Detail);
                    }
                }
            }
        }
        queue.Changed += Record;
        var ids = tracks.Select(track => queue.Enqueue(track).Id).ToArray();
        while (true)
        {
            Record();
            var jobs = queue.Snapshot();
            if (jobs.Any(j => j.Stage is ImportStage.Failed or ImportStage.Cancelled or ImportStage.Interrupted))
                throw new Exception("Queue benchmark failed: " + string.Join("; ", jobs.Select(j => j.Track.Title + ": " + j.Stage + " " + j.Error)));
            if (jobs.Length == tracks.Count && jobs.All(j => j.Stage == ImportStage.Registration))
                break;
            if (clock.Elapsed > TimeSpan.FromMinutes(45)) throw new TimeoutException("Queue benchmark exceeded 45 minutes.");
            await Task.Delay(100);
        }
        var packageSeconds = clock.Elapsed.TotalSeconds;
        Scan(queue.SongsRoot, tracks.Count);
        foreach (var id in ids) queue.MarkRegistered(id);
        Record();
        queue.Changed -= Record;
        var seconds = clock.Elapsed.TotalSeconds;
        var result = new
        {
            case_name = "sustained-host-queue",
            fixture_seconds = durations,
            network_downloads = false,
            seconds,
            package_seconds = packageSeconds,
            songs_per_hour = tracks.Count * 3600.0 / seconds,
            audio_seconds_per_second = durations.Sum() / seconds,
            jobs = ids.Select((id, i) => new { id, audio_seconds = durations[i],
                first_observed_stage_seconds = stages[id],
                coverage_warnings = warnings.TryGetValue(id, out var details) ? details.ToArray() : Array.Empty<string>() }).ToArray()
        };
        File.WriteAllText(Path.Combine(Root, "queue-benchmark.json"), JsonConvert.SerializeObject(result, Formatting.Indented));
        Console.WriteLine(JsonConvert.SerializeObject(result));
    }

    private static async Task RealImport()
    {
        var pluginsRoot = Environment.GetEnvironmentVariable("YARG_REAL_PLUGIN_ROOT") ?? throw new Exception("Set YARG_REAL_PLUGIN_ROOT.");
        var modelsRoot = Environment.GetEnvironmentVariable("YARG_REAL_MODEL_ROOT") ?? throw new Exception("Set YARG_REAL_MODEL_ROOT.");
        // Use upstream's original procedural music fixture for difficulty-conditioned inference.
        // A pure test tone can legitimately produce an empty easier difficulty and must be rejected.
        var demo = Path.Combine(pluginsRoot, "Autochart", "runtime", "autochart", "fixtures", "demo", "autochart-demo-30s.wav");
        if (!File.Exists(demo)) throw new FileNotFoundException("Install the pinned Autochart source including its procedural demo fixture.", demo);
        await WorkerProcess.Run("ffmpeg", new[] { "-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-i", demo,
            "-shortest", "-c:v", "libvpx", "-b:v", "200k", "-c:a", "libvorbis", Path.Combine(Root, "original.mkv") }, Root, null, null, Token, 120);
        var settings = new RemoteLibrarySettings { PluginRoot = pluginsRoot, ModelRoot = modelsRoot, StorageRoot = Path.Combine(Root, "real-import"), NodePath = Node };
        settings.SharedSongFolder = Environment.GetEnvironmentVariable("YARG_REAL_SONG_FOLDER");
        settings.Generation.Device = "cpu";
        settings.Generation.Difficulties = new[] { "hard", "expert" };
        var plugins = new ChartPlugins(settings); var plugin = plugins.Discover().Single(p => p.Id == "org.yarg.autochart");
        settings.TrustedPlugins[plugin.Id] = plugin.Digest;
        var track = new RemoteTrack { VideoId = "RealTest001", Title = "Synthetic model test", Artist = "Procedural fixture" };
        settings.LocalVideos[track.Identity] = Path.Combine(Root, "original.mkv");
        var queue = new SongImportQueue(settings, plugins, new AuthorizedVideoAcquisition(settings), RemoteLibraryRuntime.ValidateChart);
        queue.Changed += () => { var j = queue.Snapshot().LastOrDefault(); if (j != null) Console.WriteLine("REAL " + j.Stage + " " + j.OverallPercent + "% " + j.Detail); };
        var imported = queue.Enqueue(track);
        await WaitFor(queue, ImportStage.Registration);
        Scan(settings.SharedSongFolder ?? queue.SongsRoot, 1);
        Check(queue.Snapshot().Single().OverallPercent == 98, "real import reaches registration but not premature completion");
        queue.MarkRegistered(imported.Id);
        Check(queue.Snapshot().Single().OverallPercent == 100, "real scanned import reaches 100 percent");
        Check(true, "real Autochart CPU inference -> original video package -> YARG scanner/loader");
    }

    private static async Task RealLocalChartGeneration(string source)
    {
        var pluginRoot = Environment.GetEnvironmentVariable("YARG_REAL_PLUGIN_ROOT");
        var settings = new RemoteLibrarySettings
        {
            PluginRoot = pluginRoot,
            ModelRoot = Environment.GetEnvironmentVariable("YARG_REAL_MODEL_ROOT"),
            StorageRoot = Path.Combine(Root, "real-local-state"), NodePath = Node
        };
        var plugins = new ChartPlugins(settings);
        var plugin = plugins.Discover().Single(p => p.Id == "org.yarg.autochart");
        plugins.SetTrust(plugin, true);
        var queue = new SongImportQueue(settings, plugins, new AuthorizedVideoAcquisition(settings), RemoteLibraryRuntime.ValidateChart);
        await queue.Recovery;
        var songs = Path.Combine(Root, "real-local-songs");
        var folder = Path.Combine(songs, "manual");
        Directory.CreateDirectory(folder);
        var chart = Path.Combine(folder, "notes.chart");
        var manual = File.ReadAllText(source).TrimEnd() +
            "\n[Events]\n{\n}\n[ExpertSingle]\n{\n 192 = N 0 0\n 384 = N 1 0\n 576 = N 2 0\n 768 = N 3 0\n 960 = N 4 0\n}\n";
        File.WriteAllText(chart, manual);
        File.WriteAllText(Path.Combine(folder, "song.ini"),
            "[song]\nname = Real local fixture\nartist = Procedural fixture\ncharter = Test fixture\nsong_length = 30000\n");
        var demo = Path.Combine(pluginRoot, "Autochart", "runtime", "autochart", "fixtures", "demo", "autochart-demo-30s.wav");
        var audio = Path.Combine(folder, "song.wav");
        File.Copy(demo, audio);
        var audioHash = SafePath.FileHash(audio);
        YARG.Core.Song.SongEntry ScanLocal()
        {
            var badSongs = Path.Combine(Root, "real-local-badsongs.txt");
            var entries = CacheHandler.RunScan(false, Path.Combine(Root, Guid.NewGuid().ToString("N") + ".bin"),
                badSongs, false, new List<string> { songs }).Entries.Values.SelectMany(group => group).ToArray();
            if (entries.Length != 1) throw new InvalidDataException("Real local scan returned " + entries.Length + " songs. " +
                (File.Exists(badSongs) ? File.ReadAllText(badSongs) : "No bad-song report."));
            return entries[0];
        }
        var song = ScanLocal();
        Check(LocalChartGeneration.Available(song).SequenceEqual(new[] { "easy", "medium", "hard" }),
            "real scanner recognizes missing lower difficulties");
        var options = new GenerationOptions { Device = "cpu", Seed = 12345, Difficulties = new[] { "easy", "hard" } };
        var fractions = new List<double>();
        void Progress(string stage, double fraction)
        {
            fractions.Add(fraction);
            Console.WriteLine("REAL LOCAL " + stage + " " + fraction.ToString("F3", CultureInfo.InvariantCulture));
        }
        await LocalChartGeneration.Generate(song, options, queue, settings, plugins, Progress, Token);
        song = ScanLocal();
        var merged = File.ReadAllText(chart);
        Check(merged.StartsWith(manual, StringComparison.Ordinal) && File.ReadAllText(Path.Combine(folder, ".yarg-original.chart.bak")) == manual &&
            SafePath.FileHash(audio) == audioHash && LocalChartGeneration.Badge(song) == "[AI+]" + " ",
            "real Fretformer generation preserves manual sections, backup, audio and mixed provenance");
        Check(LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Easy) &&
            LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Hard) &&
            !LocalChartGeneration.IsGenerated(song, Instrument.FiveFretGuitar, Difficulty.Expert),
            "real Fretformer results identify generated but not manual difficulties");
        Check(fractions.Count > 2 && fractions.Last() == 1 && fractions.Zip(fractions.Skip(1), (a, b) => a <= b).All(x => x),
            "real imported sync reports monotonic progress through host publication");
        var saved = LocalChartGeneration.SavedOptions(song, "easy");
        Check(saved.Autochart.Temperature == 0.95 && saved.Autochart.TopP == 0.98,
            "real generated difficulty records explicit Standard sampling defaults");
        saved.Seed++;
        await LocalChartGeneration.Generate(song, saved, queue, settings, plugins, null, Token);
        song = ScanLocal();
        string HardSection(string value) => System.Text.RegularExpressions.Regex.Match(value, @"\[HardSingle\]\s*\{[^}]*\}").Value;
        var regenerated = File.ReadAllText(chart);
        Check(regenerated.StartsWith(manual, StringComparison.Ordinal) && HardSection(merged).Length > 0 &&
            HardSection(merged) == HardSection(regenerated) &&
            LocalChartGeneration.SavedOptions(song, "easy").Seed == saved.Seed &&
            LocalChartGeneration.SavedOptions(song, "hard").Seed == options.Seed &&
            SafePath.FileHash(audio) == audioHash, "real Fretformer regeneration changes only the requested generated difficulty");
    }
}
