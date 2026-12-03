using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using YARG.Helpers;
using YARG.Menu.Navigation;
using YARG.Menu.Settings;
using YARG.RemoteLibrary;
using Object = UnityEngine.Object;

namespace YARG.Settings.Metadata
{
    public partial class SongManagerTab
    {
        private static GameObject _chartButtonPrefab;
        private static GameObject _chartTextPrefab;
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

            Button("Open chart plugin folder", () => FileExplorerHelper.OpenFolder(settings.PluginRoot));
            Button("Refresh chart plugins", () => SettingsMenu.Instance.RefreshSettingsKeepPosition());
            if (_chartOperation != null)
                Button("Cancel charting setup operation", () => _chartOperation?.Cancel());

            var destination = settings.SharedSongFolder;
            Button("Import destination: " + (string.IsNullOrEmpty(destination) ? "YARG managed storage" : FolderLabel(destination)),
                () => FileExplorerHelper.OpenFolder(runtime.Queue.SongsRoot));
            foreach (var folder in SettingsManager.Settings.SongFolders.Distinct())
            {
                Button("Use scanned folder: " + FolderLabel(folder), () =>
                {
                    runtime.SetSharedSongFolder(folder);
                    ShowChartStatus("New imports will go to " + runtime.Queue.SongsRoot + ".");
                    SettingsMenu.Instance.RefreshSettingsKeepPosition();
                });
            }
            if (!string.IsNullOrEmpty(destination))
            {
                Button("Use YARG managed storage", () =>
                {
                    runtime.SetSharedSongFolder("");
                    ShowChartStatus("New imports will go to YARG managed storage.");
                    SettingsMenu.Instance.RefreshSettingsKeepPosition();
                });
            }

            Button("Authorized downloads: " + (settings.DownloadPermissionConfirmed ? "enabled" : "disabled"), () =>
            {
                settings.DownloadPermissionConfirmed = !settings.DownloadPermissionConfirmed;
                Save();
                ShowChartStatus(settings.DownloadPermissionConfirmed
                    ? "Only select videos you have permission to download."
                    : "Local original video mappings remain available.");
            });
            Button(string.IsNullOrEmpty(settings.YtDlpCookiesFile) ? "Choose YouTube cookies file (optional)" : "Replace YouTube cookies file", () =>
                FileExplorerHelper.OpenChooseFile(PathHelper.PersistentDataPath, "txt", file =>
                {
                    settings.YtDlpCookiesFile = file;
                    Save();
                }));
            if (!string.IsNullOrEmpty(settings.YtDlpCookiesFile))
                Button("Clear YouTube cookies file", () => { settings.YtDlpCookiesFile = ""; Save(); });

            var diagnostics = new List<string>();
            var plugins = runtime.Plugins.Discover(diagnostics.Add);
            if (diagnostics.Count != 0) ShowChartStatus(string.Join("\n", diagnostics));
            foreach (var plugin in plugins)
            {
                var trusted = runtime.Plugins.IsTrusted(plugin);
                Button(trusted ? "Disable " + plugin.Id : "Trust and enable " + plugin.Id + " (runs local code)", () =>
                {
                    if (trusted) settings.TrustedPlugins.Remove(plugin.Id);
                    else settings.TrustedPlugins[plugin.Id] = plugin.Digest;

                    var enabled = plugins.Where(runtime.Plugins.IsTrusted).ToArray();
                    if (enabled.Length == 1)
                    {
                        var onlyPlugin = enabled[0];
                        var defaultModel = onlyPlugin.Models.FirstOrDefault(m =>
                            m.Id == settings.Generation.ModelId && m.InputFormats.Contains("audio/ogg"))
                            ?? onlyPlugin.Models.FirstOrDefault(m => m.InputFormats.Contains("audio/ogg"));
                        if (defaultModel != null) settings.Generation.SelectModel(onlyPlugin, defaultModel);
                    }
                    Save();
                });
                if (!trusted) continue;

                if (plugin.SupportsRuntimeInstall)
                    Button("Install or repair runtime for " + plugin.Id,
                        () => RunChartOperation(runtime, plugin, "installRuntime").Forget());
                Button("Check installed models for " + plugin.Id,
                    () => RunChartOperation(runtime, plugin, "listModels").Forget());
                foreach (var model in plugin.Models)
                {
                    var selected = settings.Generation.PluginId == plugin.Id && settings.Generation.ModelId == model.Id;
                    var label = string.IsNullOrWhiteSpace(model.Label) ? model.Id : model.Label;
                    if (model.InputFormats.Contains("audio/ogg"))
                    {
                        Button((selected ? "Selected: " : "Select ") + label, () =>
                        {
                            settings.Generation.SelectModel(plugin, model);
                            Save();
                            ShowChartStatus(model.Requirements);
                        });
                    }
                    Button("Install or update " + label + " (" + model.License + ")",
                        () => RunChartOperation(runtime, plugin, "installModel", model).Forget());
                    if (!selected) continue;

                    foreach (var instrument in model.Instruments)
                        AddOption(instrument, settings.Generation.Instruments, values => settings.Generation.Instruments = values);
                    foreach (var difficulty in model.Difficulties)
                        AddOption(difficulty, settings.Generation.Difficulties, values => settings.Generation.Difficulties = values);

                    var devices = model.Devices;
                    if (devices.Length > 1)
                        Button("Inference device: " + settings.Generation.Device, () =>
                        {
                            settings.Generation.Device = devices[(Array.IndexOf(devices, settings.Generation.Device) + 1) % devices.Length];
                            Save();
                        });
                }
            }

            void AddOption(string option, string[] values, Action<string[]> assign)
            {
                bool selected = values.Contains(option);
                Button(option + (selected ? " ✓" : " ○"), () =>
                {
                    if (!selected) assign(values.Append(option).ToArray());
                    else if (values.Length > 1) assign(values.Where(v => v != option).ToArray());
                    Save();
                });
            }
        }

        private async UniTaskVoid RunChartOperation(RemoteLibraryRuntime runtime, PluginManifest plugin, string method, ChartModel model = null)
        {
            if (_chartOperation != null) return;

            using var cancellation = new CancellationTokenSource();
            _chartOperation = cancellation;
            var progress = new Progress<string>(ShowChartStatus);
            ShowChartStatus("Starting " + plugin.Id + "…");
            SettingsMenu.Instance.RefreshSettingsKeepPosition();
            try
            {
                var result = await runtime.Plugins.Invoke(plugin, method, new JObject
                {
                    ["modelRoot"] = runtime.Settings.ModelRoot,
                    ["modelId"] = model?.Id,
                    ["licenseAccepted"] = model != null,
                }, (stage, fraction) => ((IProgress<string>)progress).Report($"{stage} {fraction:P0}"), cancellation.Token);

                if (method == "listModels" && result["models"] is JArray models)
                    ShowChartStatus(string.Join("\n", models.Select(m => $"{m["id"]} — {((bool?)m["installed"] == true ? "installed" : "missing")}")));
                else
                    ShowChartStatus(method == "installRuntime" ? "Plugin runtime installed." : "Model is ready.");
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
