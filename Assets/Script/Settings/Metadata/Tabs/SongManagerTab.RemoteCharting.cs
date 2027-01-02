using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using YARG.Helpers;
using YARG.Menu.Data;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.Menu.Settings.Visuals;
using YARG.Settings.Types;
using YARG.RemoteLibrary;
using Object = UnityEngine.Object;

namespace YARG.Settings.Metadata
{
    public partial class SongManagerTab
    {
        private static GameObject _chartButtonPrefab;
        private static GameObject _chartTextPrefab;
        private static GameObject _chartDropdownPrefab;
        private GameObject _chartStatusRow;
        private TextMeshProUGUI _chartStatus;
        private string _chartStatusText = "";
        private CancellationTokenSource _chartOperation;

        private void BuildRemoteCharting(Transform container, NavigationGroup navigation)
        {
            _chartButtonPrefab ??= Addressables.LoadAssetAsync<GameObject>("SettingTab/Button").WaitForCompletion();
            _chartTextPrefab ??= Addressables.LoadAssetAsync<GameObject>("SettingTab/Text").WaitForCompletion();
            _chartStatusRow = Object.Instantiate(_chartTextPrefab, container);
            _chartStatus = _chartStatusRow.GetComponentInChildren<TextMeshProUGUI>();
            ShowChartStatus(_chartStatusText);

            void Button(string label, Action action)
            {
                var row = Object.Instantiate(_chartButtonPrefab, container).GetComponent<SettingsButton>();
                row.SetCustomButtons(new[] { new SettingsButton.CustomButton(PlainText(label), () =>
                {
                    try { action(); }
                    catch (Exception ex) { ShowChartStatus(ex.Message); }
                }) });
                navigation.AddNavigatable(row);
            }

            RemoteLibraryRuntime runtime;
            try { runtime = RemoteLibraryRuntime.Instance; }
            catch (Exception ex) { ShowChartStatus(ex.Message); return; }

            var settings = runtime.Settings;
            void Save()
            {
                runtime.Save();
                SettingsMenu.Instance.RefreshSettingsKeepPosition();
            }

            void Dropdown(string caption, string[] labels, int selected, Action<int> action)
            {
                if (labels.Length == 0) return;
                _chartDropdownPrefab ??= Addressables.LoadAssetAsync<GameObject>("Setting/Dropdown").WaitForCompletion();
                var row = Object.Instantiate(_chartDropdownPrefab, container);
                var visual = row.GetComponent<DropdownSettingVisual>();
                var setting = new DropdownSetting<string>(labels[Math.Max(0, selected)], label =>
                {
                    // The native visual finishes its change callback before the settings rows are rebuilt.
                    ApplyDropdownSelection(() => action(Array.IndexOf(labels, label))).Forget();
                }, localizable: false);
                foreach (var label in labels) setting.Add(label);
                visual.AssignPresetSetting("RemoteCharting", false, setting, caption);
                navigation.AddNavigatable(RuntimeNavigatable.Attach(row,
                    () => RuntimeNavigatable.OpenDropdownList(row.GetComponentInChildren<TMP_Dropdown>())));
            }

            var diagnostics = new List<string>();
            var plugins = runtime.Plugins.Discover(diagnostics.Add);
            if (diagnostics.Count != 0) ShowChartStatus(string.Join("\n", diagnostics));
            Button("Manage charting plugins", () => ManageChartPlugins(runtime));
            var autochart = plugins.FirstOrDefault(plugin => plugin.Id == "org.yarg.autochart");
            if (autochart != null && !runtime.Plugins.IsTrusted(autochart))
                Button("Enable Autochart " + autochart.Version, () => ManageChartPlugins(runtime));
            if (!string.IsNullOrEmpty(runtime.BundledAdapterStatus))
                Button("Bundled Autochart update status", () => DialogManager.Instance.ShowMessage(
                    "Autochart adapter", runtime.BundledAdapterStatus));
            if (_chartOperation != null)
                Button("Cancel model setup", () => _chartOperation?.Cancel());

            var models = plugins.Where(runtime.Plugins.IsTrusted)
                .SelectMany(plugin => ImportModels(plugin).Select(model => (Plugin: plugin, Model: model))).ToArray();
            var modelIndex = Array.FindIndex(models, pair =>
                pair.Plugin.Id == settings.Generation.PluginId && pair.Model.Id == settings.Generation.ModelId);
            Dropdown("Charting model", models.Select(pair => PlainText(ModelLabel(pair.Model))).ToArray(), modelIndex, index =>
            {
                var pair = models[index];
                settings.Generation.SelectModel(pair.Plugin, pair.Model);
                Save();
            });
            if (modelIndex >= 0)
            {
                var (plugin, model) = models[modelIndex];
                foreach (var difficulty in model.Difficulties)
                {
                    bool enabled = settings.Generation.Difficulties.Contains(difficulty);
                    Button((enabled ? "✓  " : "○  ") + char.ToUpperInvariant(difficulty[0]) + difficulty.Substring(1), () =>
                    {
                        if (enabled && settings.Generation.Difficulties.Length == 1) return;
                        settings.Generation.Difficulties = enabled
                            ? settings.Generation.Difficulties.Where(value => value != difficulty).ToArray()
                            : settings.Generation.Difficulties.Append(difficulty).ToArray();
                        Save();
                        if (!enabled && runtime.Queue.SongsMissingDifficulties().Length != 0)
                            PromptDifficultyUpdates(runtime);
                    });
                }
                if (runtime.Queue.SongsMissingDifficulties().Length != 0)
                    Button("Add default difficulties to existing songs", () => PromptDifficultyUpdates(runtime));
                if (model.Instruments.Length > 1)
                {
                    foreach (var instrument in model.Instruments)
                    {
                        bool enabled = settings.Generation.Instruments.Contains(instrument);
                        Button((enabled ? "✓  " : "○  ") + instrument, () =>
                        {
                            if (enabled && settings.Generation.Instruments.Length == 1) return;
                            settings.Generation.Instruments = enabled
                                ? settings.Generation.Instruments.Where(value => value != instrument).ToArray()
                                : settings.Generation.Instruments.Append(instrument).ToArray();
                            Save();
                        });
                    }
                }
                Dropdown("Inference device", model.Devices.Select(device => RemoteChartingOptionsMenu.DeviceLabel(plugin, device)).ToArray(), Array.IndexOf(model.Devices, settings.Generation.Device), index =>
                {
                    settings.Generation.Device = model.Devices[index];
                    Save();
                });
                Button("Chart seed: " + settings.Generation.SeedLabel, () =>
                    RemoteChartingOptionsMenu.EditSeed(settings.Generation, Save, () => { }));
                if (model.AutochartOptionsVersion is 1 or 2)
                    Button("Advanced Autochart options", () =>
                        RemoteChartingOptionsMenu.EditAdvanced(settings.Generation, model, runtime.Save,
                            () => SettingsMenu.Instance.RefreshSettingsKeepPosition()));
                else if (plugin.Id == "org.yarg.autochart")
                    Button("Advanced options unavailable in adapter " + plugin.Version, () => DialogManager.Instance.ShowMessage(
                        "Autochart adapter", runtime.BundledAdapterStatus ??
                        "Install and launch an updated YARG build. Known bundled adapters update automatically on startup; custom adapters are preserved."));
                if (plugin.Id == "org.yarg.autochart")
                    Button("Built with Autochart", () => UnityEngine.Application.OpenURL("https://github.com/dvar0/autochart"));
                Button("Install or repair " + ModelLabel(model), () => InstallChartModel(runtime, plugin, model));
            }

            var heights = new[] { 480, 720, 1080, 1440, 2160 };
            Dropdown("Video quality", heights.Select(height => height + "p").ToArray(),
                Array.IndexOf(heights, AuthorizedVideoAcquisition.NormalizeVideoHeight(settings.VideoMaxHeight)), index =>
                {
                    settings.VideoMaxHeight = heights[index];
                    Save();
                });

            Dropdown("Video preparation", new[] { "Compatible VP8 (default)", "Native VP9 / AV1 / H.264 (VLC, experimental)",
                "Native + hardware H.264 (Linux VA-API, experimental)" }, (int)settings.VideoMode >= 0 && (int)settings.VideoMode <= 2 ? (int)settings.VideoMode : 0, index =>
                {
                    settings.VideoMode = (VideoPreparationMode)index;
                    Save();
                });

            var folders = new[] { "" }.Concat(SettingsManager.Settings.SongFolders.Distinct().Where(folder => folder != "")).ToArray();
            Dropdown("Save songs to", folders.Select(folder => folder == "" ? "YARG managed storage" : FolderLabel(folder)).ToArray(),
                Array.IndexOf(folders, settings.SharedSongFolder ?? ""), index =>
                {
                    runtime.SetSharedSongFolder(folders[index]);
                    SettingsMenu.Instance.RefreshSettingsKeepPosition();
                });
            Button("Open song download folder", () => FileExplorerHelper.OpenFolder(runtime.Queue.SongsRoot));
            Button("Preview selected song " + (settings.PreviewOnSelection ? "on" : "off"), () =>
            {
                settings.PreviewOnSelection = !settings.PreviewOnSelection;
                Save();
            });
            Button("Authorized downloads " + (settings.DownloadPermissionConfirmed ? "on" : "off"), () =>
            {
                settings.DownloadPermissionConfirmed = !settings.DownloadPermissionConfirmed;
                Save();
            });
            Button(string.IsNullOrEmpty(settings.YtDlpCookiesFile) ? "Choose YouTube cookies file (optional)" : "Replace YouTube cookies file", () =>
                FileExplorerHelper.OpenChooseFile(PathHelper.PersistentDataPath, "txt", file =>
                {
                    settings.YtDlpCookiesFile = file;
                    Save();
                }));
            if (!string.IsNullOrEmpty(settings.YtDlpCookiesFile))
                Button("Clear YouTube cookies file", () => { settings.YtDlpCookiesFile = ""; Save(); });
        }

        private async UniTaskVoid ApplyDropdownSelection(Action change)
        {
            await UniTask.Yield();
            try { change(); }
            catch (Exception ex) { ShowChartStatus(ex.Message); }
        }

        private static string ModelLabel(ChartModel model) => string.IsNullOrWhiteSpace(model.Label) ? model.Id : model.Label;

        internal static IEnumerable<ChartModel> ImportModels(PluginManifest plugin) =>
            plugin.Models.Where(model => model.InputFormats.Contains("audio/ogg"));

        private void ManageChartPlugins(RemoteLibraryRuntime runtime, int focus = 0)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList("Charting plugins");
            dialog.ClearButtons();
            dialog.BackAction = () => manager.TryClearDialog(dialog);
            dialog.AddNavigatableListButton("Open plugin folder", () =>
            {
                try
                {
                    Directory.CreateDirectory(runtime.Settings.PluginRoot);
                    FileExplorerHelper.OpenFolder(runtime.Settings.PluginRoot);
                }
                catch (Exception ex) { ShowChartStatus(ex.Message); }
            });
            dialog.AddNavigatableListButton("Rescan plugins", () => { manager.ClearDialog(); ManageChartPlugins(runtime, dialog.ListIndex); });
            foreach (var plugin in runtime.Plugins.Discover())
            {
                bool enabled = runtime.Plugins.IsTrusted(plugin);
                var label = string.Join(", ", ImportModels(plugin).Select(ModelLabel));
                label = (label == "" ? plugin.Id : label + " (" + plugin.Id + ")") + " · " + plugin.Version;
                dialog.AddNavigatableListButton((enabled ? "Disable " : "Enable ") + PlainText(label), () =>
                {
                    focus = dialog.ListIndex;
                    manager.ClearDialog();
                    if (enabled)
                    {
                        runtime.Plugins.SetTrust(plugin, false);
                        Finish();
                    }
                    else
                    {
                        var warning = manager.ShowMessage("Enable charting plugin", PlainText(plugin.Id + " runs code on your computer. Enable it if you trust its source."));
                        warning.ClearButtons();
                        var confirm = warning.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                        {
                            manager.ClearDialog();
                            runtime.Plugins.SetTrust(plugin, true);
                            Finish();
                        });
                        confirm.Text.text = "Enable";
                        void ReturnToPlugins()
                        {
                            if (manager.TryClearDialog(warning)) ManageChartPlugins(runtime, focus);
                        }
                        warning.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, ReturnToPlugins);
                        warning.FocusDismiss(ReturnToPlugins);
                    }
                });
            }
            dialog.AddNavigatableListButton("Back", () => dialog.BackAction());
            dialog.SelectFirstListButton(focus);
            void Finish()
            {
                var settings = runtime.Settings;
                var enabled = runtime.Plugins.Discover().Where(runtime.Plugins.IsTrusted).ToArray();
                if (!enabled.Any(plugin => plugin.Id == settings.Generation.PluginId && ImportModels(plugin).Any(model => model.Id == settings.Generation.ModelId)))
                {
                    var plugin = enabled.FirstOrDefault(item => ImportModels(item).Any());
                    if (plugin != null) settings.Generation.SelectModel(plugin, ImportModels(plugin).First());
                }
                runtime.Save();
                SettingsMenu.Instance.RefreshSettingsKeepPosition();
                ManageChartPlugins(runtime, focus);
            }
        }

        private void PromptDifficultyUpdates(RemoteLibraryRuntime runtime)
        {
            var ids = runtime.Queue.SongsMissingDifficulties();
            if (ids.Length == 0) return;
            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage("Update existing downloads?", $"Add the selected difficulties to {ids.Length} saved songs. YARG will reuse their audio and video.");
            dialog.ClearButtons();
            var confirm = dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
            {
                manager.ClearDialog();
                var queued = runtime.Queue.AddMissingDifficulties(ids);
                ShowChartStatus($"Queued {queued} of {ids.Length} chart updates.");
            });
            confirm.Text.text = "Update charts";
            dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, manager.ClearDialog).Text.text = "Later";
            dialog.FocusDismiss();
        }

        private void InstallChartModel(RemoteLibraryRuntime runtime, PluginManifest plugin, ChartModel model)
        {
            if (runtime.Plugins.HasModelConsent(plugin, model))
            {
                RunChartOperation(runtime, plugin, model).Forget();
                return;
            }

            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage(PlainText("Install " + model.Label), PlainText(model.License + "\n\n" + model.Requirements));
            dialog.ClearButtons();
            var confirm = dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
            {
                manager.ClearDialog();
                runtime.Plugins.AcceptModelLicense(plugin, model);
                runtime.Save();
                RunChartOperation(runtime, plugin, model).Forget();
            });
            confirm.Text.text = "Agree and install";
            dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, manager.ClearDialog);
            dialog.FocusDismiss();
        }

        private async UniTaskVoid RunChartOperation(RemoteLibraryRuntime runtime, PluginManifest plugin, ChartModel model)
        {
            if (_chartOperation != null) return;

            using var cancellation = new CancellationTokenSource();
            _chartOperation = cancellation;
            var progress = new Progress<string>(ShowChartStatus);
            ShowChartStatus("Setting up " + model.Label + "…");
            SettingsMenu.Instance.RefreshSettingsKeepPosition();
            try
            {
                await runtime.Plugins.ManageModels(plugin, "installModel", model,
                    (stage, fraction) => ((IProgress<string>)progress).Report(fraction > 0 ? $"{stage} {fraction:P0}" : stage), cancellation.Token);
                ShowChartStatus(model.Label + " is ready.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { ShowChartStatus("Setup cancelled."); }
            catch (Exception ex) { ShowChartStatus(ex.Message); }
            finally
            {
                _chartOperation = null;
                if (SettingsMenu.Instance?.CurrentSection == "RemoteCharting")
                    SettingsMenu.Instance.RefreshSettingsKeepPosition();
            }
        }

        private void ShowChartStatus(string message)
        {
            _chartStatusText = message;
            if (_chartStatus != null)
            {
                _chartStatusRow.SetActive(!string.IsNullOrEmpty(message));
                _chartStatus.text = PlainText(message);
            }
        }

        private static string FolderLabel(string folder)
        {
            var path = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(path);
            var label = string.IsNullOrEmpty(parent) ? folder : Path.Combine(Path.GetFileName(parent), Path.GetFileName(path));
            return label.Length > 48 ? "…" + label.Substring(label.Length - 47) : label;
        }

        private static string PlainText(string value) => (value ?? "").Replace("<", "‹").Replace(">", "›");
    }

    internal static class RemoteChartingOptionsMenu
    {
        private static string Plain(string value) => (value ?? "").Replace("<", "‹").Replace(">", "›");
        private static string Format(double value) => value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        internal static string DeviceLabel(PluginManifest plugin, string device)
        {
            if (plugin.Id != "org.yarg.autochart") return device;
            return device switch
            {
                "auto" => "Auto (probe WebGPU, CPU fallback)",
                "cpu" => "CPU",
                "webgpu" => "WebGPU (requires compatible runtime)",
                "cuda" => "CUDA (requires compatible runtime)",
                _ => device
            };
        }

        internal static string KnobLabel(string name) => name switch
        {
            "speed" => "Note density (sparse to dense)",
            "chords" => "Chord share (singles to chords)",
            "movement" => "Fret movement (narrow to wide)",
            "hopos" => "HOPOs (strums to HOPOs)",
            "taps" => "Taps (none to many)",
            "technique" => "Technique (plain to taps)",
            "repetition" => "Riff repetition (varied to repeated)",
            _ => name
        };

        internal static void Choose(string title, string[] labels, Action<int> select, Action back)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(Plain(title));
            dialog.ClearButtons();
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                dialog.AddNavigatableListButton(Plain(labels[i]), () =>
                {
                    if (manager.TryClearDialog(dialog)) select(index);
                });
            }
            dialog.BackAction = () => { if (manager.TryClearDialog(dialog)) back(); };
            dialog.AddNavigatableListButton("Back", () => dialog.BackAction());
            dialog.SelectFirstListButton();
        }

        private static void EnterDigits(string title, bool fraction, Func<string, bool> accept, Action back)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(title);
            dialog.ClearButtons();
            string value = "";
            void UpdateValue(string text)
            {
                value = text;
                dialog.Title.text = title + "  " + value + "_";
            }
            dialog.BackAction = () => { if (manager.TryClearDialog(dialog)) back(); };
            dialog.AddNavigatableListButton("Confirm", () =>
            {
                if (accept(value)) dialog.BackAction();
                else dialog.Title.text = title + " — invalid value: " + value;
            });
            foreach (char digit in fraction ? "0123456789." : "0123456789")
            {
                dialog.AddNavigatableListButton(digit.ToString(), () =>
                {
                    if (value.Length < (fraction ? 18 : 10) && (digit != '.' || !value.Contains(".")))
                        UpdateValue(value + digit);
                });
            }
            dialog.AddNavigatableListButton("Delete last digit", () =>
            {
                if (value.Length > 0) UpdateValue(value[..^1]);
            });
            dialog.AddNavigatableListButton("Cancel", () => dialog.BackAction());
            UpdateValue("");
            dialog.SelectFirstListButton(1);
        }

        private static void EnterValue(string title, Func<string, bool> accept, Action back,
            bool controller, bool fraction = false)
        {
            if (controller)
            {
                EnterDigits(title, fraction, accept, back);
                return;
            }
            var manager = DialogManager.Instance;
            var dialog = manager.ShowRenameDialog(title, _ => { });
            dialog.RenameAction = value =>
            {
                if (!accept(value))
                {
                    dialog.Title.text = title + " — invalid value";
                    return;
                }
                if (manager.TryClearDialog(dialog)) back();
            };
            dialog.ClearButtons();
            dialog.BackAction = () => { if (manager.TryClearDialog(dialog)) back(); };
            dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, () => dialog.BackAction());
            dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, dialog.Submit);
        }

        internal static void EditSeed(GenerationOptions options, Action changed, Action back)
        {
            Choose("Chart seed: " + options.SeedLabel, new[] { "Enter fixed seed", "Generate new fixed seed", "Random for each generation", "Enter fixed seed with controller" }, index =>
            {
                if (index is 0 or 3)
                {
                    EnterValue("Seed (0–2147483646)", value =>
                    {
                        if (!int.TryParse(value, out int seed) || seed < 0 || seed >= int.MaxValue) return false;
                        options.Seed = seed;
                        return true;
                    }, () => { changed(); back(); }, controller: index == 3);
                    return;
                }
                options.Seed = index == 1 ? new System.Random().Next(1, int.MaxValue) : -1;
                changed();
                back();
            }, back);
        }

        internal static void EditAdvanced(GenerationOptions options, ChartModel model, Action changed, Action back, int focus = 0, bool importedTiming = false)
        {
            if (model.AutochartOptionsVersion is not (1 or 2)) { back(); return; }
            var manager = DialogManager.Instance;
            var current = options.Autochart ?? AutochartGenerationOptions.Defaults(model);
            var dialog = manager.ShowList("Autochart generation options");
            dialog.ClearButtons();
            dialog.BackAction = () => { if (manager.TryClearDialog(dialog)) back(); };

            void Reopen() => EditAdvanced(options, model, changed, back, focus, importedTiming);
            void Apply(Action<AutochartGenerationOptions> edit)
            {
                var next = current.Copy();
                edit(next);
                next.ValidateFor(model);
                options.Autochart = next;
                changed();
                Reopen();
            }
            void Button(string label, Action action)
            {
                dialog.AddNavigatableListButton(Plain(label), () =>
                {
                    focus = dialog.ListIndex;
                    if (manager.TryClearDialog(dialog)) action();
                });
            }
            void Number(string caption, double? value, double[] choices, Action<AutochartGenerationOptions, double?> set, bool auto = false)
            {
                Button(caption + ": " + (value.HasValue ? Format(value.Value) : "Auto"), () =>
                    Choose(caption, (auto ? new[] { "Auto" } : Array.Empty<string>()).Concat(choices.Select(Format)).Append("Enter custom value").Append("Enter custom value with controller").ToArray(), index =>
                    {
                        if (auto && index-- == 0) { Apply(next => set(next, null)); return; }
                        if (index < choices.Length) { Apply(next => set(next, choices[index])); return; }
                        AutochartGenerationOptions edited = null;
                        EnterValue(caption + " (" + Format(choices.First()) + "–" + Format(choices.Last()) + ")", input =>
                        {
                            if (!double.TryParse(input, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double number) ||
                                !(number >= choices.First() && number <= choices.Last())) return false;
                            edited = current.Copy();
                            set(edited, number);
                            return true;
                        }, () =>
                        {
                            if (edited != null)
                            {
                                edited.ValidateFor(model);
                                options.Autochart = edited;
                                changed();
                            }
                            Reopen();
                        }, controller: index > choices.Length, fraction: true);
                    }, Reopen));
            }
            void Explain(string title, string text)
            {
                var info = manager.ShowMessage(title, text);
                void Return() { if (manager.TryClearDialog(info)) Reopen(); }
                info.ClearButtons();
                info.AddDialogButton("Menu.Common.Back", MenuData.Colors.CancelButton, Return);
                info.FocusDismiss(Return);
            }
            if (model.SupportsDifficultyProfiles)
            {
                Button("Chart style: " + (current.AutoByDifficulty ? "Auto by difficulty" : "Manual"), () =>
                    Choose("Chart style", new[] { "Auto by difficulty", "Manual settings" },
                        index => Apply(next => next.AutoByDifficulty = index == 0), Reopen));
                if (current.AutoByDifficulty && model.SupportsPhraseReview)
                    Button("Phrase checks: " + (current.SkipPhraseReview ? "Off" : "On"), () =>
                        Apply(next => next.SkipPhraseReview = !next.SkipPhraseReview));
                if (current.AutoByDifficulty)
                    Button("How Auto works", () => Explain("Auto by difficulty",
                        "Easy uses three frets and single notes. Medium uses four frets and simpler chords. " +
                        "Hard keeps all five frets with up to two notes per chord. " +
                        (model.SupportsPhraseReview
                            ? "Phrase checks ease long chord repeats and can retry one missing passage per song, including on Expert. " +
                              "A retry takes extra time. Saved parts stay intact. "
                            : "Expert keeps the model’s notes. ") +
                        "Select Manual settings to adjust sampling and style controls."));
            }
            if (importedTiming)
                Button("Beat timing: Saved chart (locked)", () => Explain("Saved chart timing",
                    "New parts must match this chart’s tempo map and audio offset. Your timing preference still applies to new songs."));
            else if (model.SupportsPreciseTiming)
            {
                var timing = !current.TimingSmoothing ? "Raw" : current.PreciseTiming ? "Precise" : "Standard";
                Button("Beat timing: " + timing, () =>
                    Choose("Beat timing", new[] { "Precise (recommended)", "Standard", "Raw detections" },
                        index => Apply(next =>
                        {
                            next.TimingSmoothing = index != 2;
                            next.PreciseTiming = index == 0;
                        }), Reopen));
                Button("How beat timing works", () => Explain("Beat timing",
                    "Precise smooths detector jitter and keeps fine tempo changes. Standard uses the same smoothing with rounded tempos. " +
                    "Raw follows each detected beat directly and may sound uneven. All parts share one grid. " +
                    "Adding a part keeps the saved timing. For a consistent delay while playing, use calibration."));
            }
            else
                Button("Timing smoothing: " + (current.TimingSmoothing ? "On" : "Off"), () =>
                    Apply(next => next.TimingSmoothing = !next.TimingSmoothing));
            if (!current.AutoByDifficulty)
            {
                Button("Sampling preset (Tight / Standard / Wild)", () =>
                    Choose("Sampling preset", new[] { "Tight (0.90 / 0.95)", "Standard (default: 0.95 / 0.98)", "Wild (1.00 / 1.00)" },
                        index => Apply(next =>
                        {
                            next.Temperature = new[] { 0.9, 0.95, 1.0 }[index];
                            next.TopP = new[] { 0.95, 0.98, 1.0 }[index];
                        }), Reopen));
                Number("Temperature", current.Temperature, new[] { 0.05, 0.25, 0.5, 0.75, 0.9, 0.95, 1.0, 1.25, 1.5, 2.0 }, (next, value) => next.Temperature = value.Value);
                Number("Top-p", current.TopP, new[] { 0.01, 0.1, 0.25, 0.5, 0.75, 0.9, 0.95, 0.98, 1.0 }, (next, value) => next.TopP = value.Value);
                foreach (var knob in model.StyleKnobs)
                {
                    var value = current.Knobs.TryGetValue(knob, out var bin) ? bin.ToString() : "Auto";
                    Button(KnobLabel(knob) + ": " + value, () =>
                        Choose(KnobLabel(knob), new[] { "Auto", "0 (lowest)", "1", "2", "3", "4", "5", "6 (highest)" },
                            index => Apply(next =>
                            {
                                if (index == 0) next.Knobs.Remove(knob);
                                else next.Knobs[knob] = index - 1;
                            }), Reopen));
                }
                Number("Style guidance strength", current.GuidanceScale ?? (model.AutochartOptionsVersion == 1 ? (double?)2.5 : null), new[] { 1.0, 1.5, 2.0, 2.5, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0 }, (next, value) => next.GuidanceScale = value, model.AutochartOptionsVersion == 2);
                if (model.SupportsNps)
                    Number("Notes per second", current.Nps, Enumerable.Range(2, 23).Select(i => i / 2.0).ToArray(), (next, value) => next.Nps = value, true);
            }
            if (model.SupportsSoloMarkers)
            {
                Button("Solo markers: " + (current.Solos ? "On" : "Off"), () => Apply(next =>
                {
                    next.Solos = !next.Solos;
                    if (!next.Solos) next.ForceSolo = false;
                }));
                if (current.Solos && model.Id != "autochart.fretformer.v3-guitar-onnx")
                    Button("Force a solo (may increase generation time): " + (current.ForceSolo ? "On" : "Off"), () =>
                        Apply(next => next.ForceSolo = !next.ForceSolo));
            }
            Button("Reset Autochart options", () => { options.Autochart = null; changed(); Reopen(); });
            Button("Back", back);
            dialog.SelectFirstListButton(focus);
        }
    }

}
