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
                visual.AssignPresetSetting("RemoteCharting", false, setting);
                visual.SettingLabel.text = caption;
                navigation.AddNavigatable(RuntimeNavigatable.Attach(row,
                    () => RuntimeNavigatable.OpenDropdownList(row.GetComponentInChildren<TMP_Dropdown>())));
            }

            var diagnostics = new List<string>();
            var plugins = runtime.Plugins.Discover(diagnostics.Add);
            if (diagnostics.Count != 0) ShowChartStatus(string.Join("\n", diagnostics));
            Button("Manage charting plugins", () => ManageChartPlugins(runtime));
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
                Dropdown("Inference device", model.Devices, Array.IndexOf(model.Devices, settings.Generation.Device), index =>
                {
                    settings.Generation.Device = model.Devices[index];
                    Save();
                });
                Button("Install or repair " + ModelLabel(model), () => InstallChartModel(runtime, plugin, model));
            }

            var heights = new[] { 480, 720, 1080, 1440, 2160 };
            Dropdown("Video quality", heights.Select(height => height + "p").ToArray(),
                Array.IndexOf(heights, AuthorizedVideoAcquisition.NormalizeVideoHeight(settings.VideoMaxHeight)), index =>
                {
                    settings.VideoMaxHeight = heights[index];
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

        private static IEnumerable<ChartModel> ImportModels(PluginManifest plugin) =>
            plugin.Models.Where(model => model.InputFormats.Contains("audio/ogg") &&
                (plugin.Id != "org.yarg.autochart" || model.Id != "autochart.fretformer.v1-onnx"));

        private void ManageChartPlugins(RemoteLibraryRuntime runtime)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList("Charting plugins");
            dialog.AddListButton("Open plugin folder", () => FileExplorerHelper.OpenFolder(runtime.Settings.PluginRoot), false);
            dialog.AddListButton("Rescan plugins", () => { manager.ClearDialog(); ManageChartPlugins(runtime); }, false);
            foreach (var plugin in runtime.Plugins.Discover())
            {
                bool enabled = runtime.Plugins.IsTrusted(plugin);
                var label = string.Join(", ", ImportModels(plugin).Select(ModelLabel));
                dialog.AddListButton((enabled ? "Disable " : "Enable ") + PlainText(label == "" ? plugin.Id : label), () =>
                {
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
                        warning.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, manager.ClearDialog);
                    }
                }, false);
            }
            void Finish()
            {
                var settings = runtime.Settings;
                var enabled = runtime.Plugins.Discover().Where(runtime.Plugins.IsTrusted).ToArray();
                if (!enabled.Any(plugin => plugin.Id == settings.Generation.PluginId))
                {
                    var plugin = enabled.FirstOrDefault(item => ImportModels(item).Any());
                    if (plugin != null) settings.Generation.SelectModel(plugin, ImportModels(plugin).First());
                }
                runtime.Save();
                SettingsMenu.Instance.RefreshSettingsKeepPosition();
                ManageChartPlugins(runtime);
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
}
