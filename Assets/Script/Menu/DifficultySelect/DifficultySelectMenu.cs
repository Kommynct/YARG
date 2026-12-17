using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using YARG.Core;
using YARG.Core.Logging;
using YARG.Core.Song;
using YARG.Core.Utility;
using YARG.Helpers;
using YARG.Helpers.Extensions;
using YARG.Localization;
using YARG.Menu.Data;
using YARG.Menu.Dialogs;
using YARG.Menu.Filters;
using YARG.Menu.MusicLibrary;
using YARG.Menu.Overshell;
using YARG.Menu.Persistent;
using YARG.Playlists;
using YARG.RemoteLibrary;
using YARG.Song;

namespace YARG.Menu.DifficultySelect
{
    public class DifficultySelectMenu : MonoBehaviour
    {
        private const float MIN_SPEED_PERCENT = 10f;
        private const float MAX_SPEED_PERCENT = 5000f;
        private const float DEFAULT_SPEED_PERCENT = 100f;

        /// <summary>
        /// The saved song speed value
        /// </summary>
        private static float _songSpeed = 1f;

        [SerializeField]
        private TextMeshProUGUI _subHeader;
        [SerializeField]
        private DifficultyRing _difficultyRing;
        [SerializeField]
        private TMP_InputField _speedInput;
        [SerializeField]
        private TextMeshProUGUI _loadingPhrase;

        [Space]
        [SerializeField]
        private TextMeshProUGUI _songTitleText;
        [SerializeField]
        private TextMeshProUGUI _artistText;
        [SerializeField]
        private Image _sourceIcon;

        [Space]
        [SerializeField]
        private TextMeshProUGUI _headerText;

        private void OnEnable()
        {
            var state = GlobalVariables.State;
            var song = state.CurrentSong;

            string subHeaderKey = state.IsPractice ? "Practice" : "Quickplay";
            _subHeader.text = Localize.Key("Menu.Main.Options", subHeaderKey);
            _headerText.text = Localize.Key("Menu.DifficultySelect", "Band.Title");

            int speedPercent = Mathf.RoundToInt(_songSpeed * 100f);
            _speedInput.text = $"{speedPercent}%";

            _songTitleText.text = song.Name;
            _artistText.text = song.Artist;
            _loadingPhrase.text = RichTextUtils.StripRichTextTags(song.LoadingPhrase, RichTextTags.BadTags | RichTextTags.Subscript | RichTextTags.Superscript);

            _sourceIcon.sprite = SongSources.SourceToIcon(song.Source);
            bool hasSourceIcon = _sourceIcon.sprite != null;
            _sourceIcon.gameObject.SetActive(hasSourceIcon);

            var songs = Setlist.IsPlaying
                ? Setlist.ResolveRemainingSongs()
                : new List<SongEntry> { song };
            bool isCareer = state.CurrentCareer is not null;
            MenuManager.Instance.Overshell.OpenSong(
                new SongChoice(songs, song, isCareer, this),
                ringTemplate: _difficultyRing,
                startSong: LoadGameplay,
                exitMenu: MenuManager.Instance.PopMenu);
        }

        private void OnDisable()
        {
            _difficultyGeneration?.Cancel();
            if (_generationDialog != null && DialogManager.Instance != null)
                DialogManager.Instance.TryClearDialog(_generationDialog);
            MenuManager.Instance.Overshell.CloseStrip();
        }

        private CancellationTokenSource _difficultyGeneration;
        private MessageDialog _generationDialog;

        private sealed class GenerationOffer
        {
            public RemoteLibraryRuntime Runtime;
            public PluginManifest Plugin;
            public ChartModel Model;
            public GenerationOptions Options;
            public ImportJob Managed;
            public string[] Levels;
        }

        private bool CanOfferGeneration(Card card) =>
            this != null && isActiveAndEnabled && card.Screen == ScreenId.Difficulty &&
            card.Band.Songs.ChartMenu == this && card.Band.Songs.Songs.Count == 1 &&
            ReferenceEquals(card.Band.Songs.CurrentSong, GlobalVariables.State.CurrentSong) &&
            ReferenceEquals(card.Band.CardFor(card.Player), card) && !card.Band.IsSongStarting &&
            !Setlist.IsPlaying && !card.Band.Songs.IsCareer && !GlobalVariables.State.IsReplay &&
            !GlobalVariables.State.PlayingWithReplay &&
            card.Player.Profile.CurrentInstrument == Instrument.FiveFretGuitar;

        // Offers are display actions. Only scanned difficulties can change a profile.
        internal Dictionary<Difficulty, string> MissingDifficultyActions(Card card)
        {
            var actions = new Dictionary<Difficulty, string>();
            try
            {
                var offer = GetGenerationOffer(card);
                if (offer == null) return actions;
                foreach (var level in offer.Levels)
                {
                    if (!Enum.TryParse<Difficulty>(level, true, out var difficulty) ||
                        card.Options.Difficulties.Contains(difficulty)) continue;
                    var action = offer.Managed?.ActionForMissingDifficulty(level) ?? MissingDifficultyAction.Generate;
                    actions[difficulty] = action == MissingDifficultyAction.Busy ? "Waiting" : action.ToString();
                }
            }
            catch (Exception ex) { YargLogger.LogException(ex); }
            return actions;
        }

        private GenerationOffer GetGenerationOffer(Card card)
        {
            if (!CanOfferGeneration(card)) return null;
            var song = card.Band.Songs.CurrentSong;
            var missing = LocalChartGeneration.Missing(song);
            bool remote = LocalChartGeneration.IsFullyGenerated(song);
            if (!remote && missing.Length == 0) return null;

            var runtime = RemoteLibraryRuntime.Instance;
            var managed = remote ? runtime.Queue.FindBySongDirectory(song.ActualLocation) : null;
            if (remote && managed == null) return null;
            var options = (managed?.Options ?? runtime.Settings.Generation).Copy();
            var models = runtime.Plugins.Discover()
                .Where(plugin => !runtime.Plugins.IsDisabled(plugin) && (managed != null ? plugin.Id == options.PluginId : plugin.SupportsImportedChartSync))
                .SelectMany(plugin => plugin.Models.Where(model => model.Instruments.Contains("five-fret-guitar") &&
                    model.InputFormats.Contains("audio/ogg") &&
                    (managed == null || model.Revision == managed.ModelRevision))
                    .Select(model => (Plugin: plugin, Model: model))).ToArray();
            var choice = models.FirstOrDefault(pair => pair.Plugin.Id == options.PluginId && pair.Model.Id == options.ModelId);
            if (choice.Model == null && managed == null)
                choice = models.FirstOrDefault(pair => pair.Plugin.Id == "org.yarg.autochart" &&
                    pair.Model.Id == "autochart.fretformer.v3-guitar-onnx");
            if (choice.Model == null) return null;
            if (managed == null)
            {
                options.SelectModel(choice.Plugin, choice.Model);
                options.Instruments = new[] { "five-fret-guitar" };
            }
            return new GenerationOffer
            {
                Runtime = runtime, Plugin = choice.Plugin, Model = choice.Model,
                Options = options, Managed = managed,
                Levels = (remote ? LocalChartGeneration.Levels : missing).Intersect(choice.Model.Difficulties).ToArray()
            };
        }

        private static string LevelName(Difficulty difficulty) => difficulty.ToString().ToLowerInvariant();

        private static string SafeText(string value) =>
            (value ?? "").Replace("<", "‹").Replace(">", "›");

        internal void OfferDifficulty(Card card, Difficulty difficulty)
        {
            if (_difficultyGeneration != null || DialogManager.Instance.IsDialogShowing) return;
            try
            {
                var offer = GetGenerationOffer(card);
                string level = LevelName(difficulty);
                if (offer == null || !offer.Levels.Contains(level) || card.Options.Difficulties.Contains(difficulty))
                    throw new InvalidOperationException("This difficulty cannot be generated for the selected song.");
                var song = card.Band.Songs.CurrentSong;
                var job = offer.Managed;
                var missingAction = job?.ActionForMissingDifficulty(level) ?? MissingDifficultyAction.Generate;
                bool saved = missingAction == MissingDifficultyAction.Refresh;
                bool pending = missingAction == MissingDifficultyAction.Generating;
                if (missingAction is MissingDifficultyAction.Resolve or MissingDifficultyAction.Busy)
                {
                    var dialogs = DialogManager.Instance;
                    bool failed = missingAction == MissingDifficultyAction.Resolve;
                    var blocked = dialogs.ShowMessage(failed ? "Previous chart update failed" : "Chart generation in progress",
                        failed ? SafeText(job.Error) + "\n\nEdit the failed generation settings, or keep the saved chart and discard the failed update request." :
                        "Another difficulty is being updated. Existing difficulties remain playable.");
                    blocked.ClearButtons();
                    blocked.BackAction = () => dialogs.TryClearDialog(blocked);
                    if (failed)
                    {
                        var keep = blocked.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                        {
                            if (!dialogs.TryClearDialog(blocked)) return;
                            try
                            {
                                offer.Runtime.Queue.KeepSavedChart(job.Id);
                                card.RefreshDifficulty(difficulty);
                            }
                            catch (Exception ex) { ShowGenerationError(ex); }
                        });
                        keep.Text.text = "Keep saved chart";
                        var edit = blocked.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                        {
                            if (dialogs.TryClearDialog(blocked)) OpenGenerationSettings(song);
                        });
                        edit.Text.text = "Edit settings and retry";
                    }
                    blocked.AddDialogButton("Menu.Common.Back", MenuData.Colors.CancelButton, () => dialogs.TryClearDialog(blocked));
                    return;
                }

                var options = offer.Options.Copy();
                if (job == null)
                {
                    options.Difficulties = new[] { level };
                    options.ApplyModelDefaults(offer.Model);
                    options.ValidateFor(offer.Model);
                }
                bool needsTrust = !saved && !offer.Runtime.Plugins.IsTrusted(offer.Plugin);
                bool needsLicense = !saved && offer.Plugin.CanInstallModelOnDemand &&
                    !offer.Runtime.Plugins.HasModelConsent(offer.Plugin, offer.Model);
                string label = difficulty.ToLocalizedName();
                string action = saved ? "Refresh" : pending ? "View progress" :
                    missingAction == MissingDifficultyAction.Retry ? "Retry" : "Generate";
                string message = saved ? "Reload the saved chart to select this difficulty." :
                    pending ? "This difficulty is already being generated." :
                    "Generate " + label + " using " + SafeText(offer.Model.Label) +
                    ". Existing difficulties, timing, audio and video are kept.";
                if (needsTrust)
                    message += "\n\nEnable " + SafeText(offer.Plugin.Id) + " only if you trust its executable code.";
                if (needsLicense)
                    message += "\n\nModel license: " + SafeText(offer.Model.License) + ". " + SafeText(offer.Model.Requirements);

                var manager = DialogManager.Instance;
                var confirm = manager.ShowMessage(action + " " + label + "?", SafeText(song.Name.Original) + "\n\n" + message);
                confirm.ClearButtons();
                confirm.BackAction = () => manager.TryClearDialog(confirm);
                var button = confirm.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                {
                    if (!manager.TryClearDialog(confirm) || !CanOfferGeneration(card) ||
                        !ReferenceEquals(card.Band.Songs.CurrentSong, song)) return;
                    try
                    {
                        if (needsTrust) offer.Runtime.Plugins.TrustForGeneration(offer.Plugin);
                        if (needsLicense) offer.Runtime.Plugins.AcceptModelLicense(offer.Plugin, offer.Model);
                        if (needsTrust || needsLicense) offer.Runtime.Save();
                        GenerateDifficulty(card, song, difficulty, offer, options).Forget();
                    }
                    catch (Exception ex) { ShowGenerationError(ex); }
                });
                button.Text.text = action;
                if (!saved && !pending)
                {
                    var edit = confirm.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                    {
                        if (manager.TryClearDialog(confirm)) OpenGenerationSettings(song);
                    });
                    edit.Text.text = "Edit generation settings";
                }
                confirm.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, () => manager.TryClearDialog(confirm));
            }
            catch (Exception ex) { ShowGenerationError(ex); }
        }

        private void OpenGenerationSettings(SongEntry song)
        {
            var library = MenuManager.Instance.GetComponentInChildren<MusicLibraryMenu>(true);
            if (library == null)
            {
                ShowGenerationError(new InvalidOperationException("Open chart actions from the music library to edit generation settings."));
                return;
            }
            MenuManager.Instance.PopMenu();
            library.OpenSongChartActions(song);
        }

        private static void ShowGenerationError(Exception ex, Action edit = null)
        {
            YargLogger.LogException(ex);
            if (!DialogManager.Instance.IsDialogShowing)
            {
                var manager = DialogManager.Instance;
                var error = manager.ShowMessage("Could not generate difficulty", SafeText(ex.Message));
                error.BackAction = () => manager.TryClearDialog(error);
                if (edit != null)
                {
                    var button = error.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                    {
                        if (manager.TryClearDialog(error)) edit();
                    });
                    button.Text.text = "Edit settings and retry";
                }
            }
        }

        private async UniTaskVoid GenerateDifficulty(Card card, SongEntry original, Difficulty difficulty, GenerationOffer offer,
            GenerationOptions options)
        {
            if (_difficultyGeneration != null) return;
            var choice = card.Band.Songs;
            using var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage("Generating " + difficulty.ToLocalizedName(), "Preparing chart…");
            _difficultyGeneration = cancellation;
            _generationDialog = dialog;
            dialog.ClearButtons();
            bool refreshing = false, ownsUpdate = false;
            void Cancel()
            {
                if (refreshing) return;
                cancellation.Cancel();
                if (dialog.IsOpen) dialog.Message.text = "Cancelling…";
            }
            dialog.BackAction = Cancel;
            var cancelButton = dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, Cancel);

            string level = LevelName(difficulty);
            var runtime = offer.Runtime;
            var queue = runtime.Queue;
            try
            {
                await queue.Recovery;
                token.ThrowIfCancellationRequested();
                if (offer.Managed == null)
                {
                    var progress = new Progress<string>(message =>
                    {
                        if (!token.IsCancellationRequested && !refreshing && dialog.IsOpen)
                            dialog.Message.text = SafeText(message);
                    });
                    await Task.Run(() => LocalChartGeneration.Generate(original, options, queue, runtime.Settings,
                        runtime.Plugins, (stage, fraction) => ((IProgress<string>)progress).Report(
                            "~" + (int)Math.Floor(fraction * 100) + "% · " + stage), token), token);
                }
                else
                {
                    var job = queue.FindBySongDirectory(original.ActualLocation) ??
                        throw new InvalidOperationException("The saved import no longer exists.");
                    if (!job.Options.Difficulties.Contains(level))
                    {
                        if (job.Stage == ImportStage.Completed)
                        {
                            queue.AddDifficulty(job.Id, level);
                            ownsUpdate = true;
                        }
                        else if (job.UpdateOptions?.Difficulties.Contains(level) == true)
                        {
                            if (job.Stage is ImportStage.Failed or ImportStage.Interrupted or ImportStage.Cancelled)
                            {
                                queue.Retry(job.Id);
                                ownsUpdate = true;
                            }
                        }
                        else throw new InvalidOperationException("Another chart update is pending.");
                    }

                    bool cancelSent = false;
                    while (true)
                    {
                        job = queue.FindBySongDirectory(original.ActualLocation) ??
                            throw new InvalidOperationException("The saved import no longer exists.");
                        if (job.Stage is ImportStage.Completed or ImportStage.Registration)
                        {
                            if (job.Options.Difficulties.Contains(level)) break;
                            token.ThrowIfCancellationRequested();
                            throw new InvalidOperationException("The requested difficulty was not saved.");
                        }
                        if (job.Stage is ImportStage.Failed or ImportStage.Interrupted or ImportStage.Cancelled)
                        {
                            token.ThrowIfCancellationRequested();
                            throw new InvalidOperationException(string.IsNullOrWhiteSpace(job.Error) ?
                                "Chart generation was interrupted." : job.Error);
                        }
                        if (token.IsCancellationRequested)
                        {
                            if (!ownsUpdate) token.ThrowIfCancellationRequested();
                            if (!cancelSent && job.Stage != ImportStage.Packaging)
                            {
                                queue.Cancel(job.Id);
                                cancelSent = true;
                            }
                        }
                        else if (dialog.IsOpen)
                            dialog.Message.text = SafeText("~" + job.OverallPercent + "% · " +
                                (string.IsNullOrWhiteSpace(job.Detail) ? job.Stage.ToString() : job.Detail));
                        await UniTask.Delay(200, ignoreTimeScale: true);
                    }
                }

                // Only the scanner can turn an offer into a playable difficulty.
                refreshing = true;
                if (dialog.IsOpen)
                {
                    cancelButton.DisableButton();
                    dialog.Message.text = "Refreshing saved chart…";
                }
                if (this == null || !isActiveAndEnabled || !ReferenceEquals(card.Band.Songs, choice)) return;
                await SongContainer.RunRefresh(false);
                FiltersMenu.RefreshActiveFilterPredicate();
                var refreshed = SongContainer.UnfilteredSongs.FirstOrDefault(song =>
                    song.SubType == original.SubType && string.Equals(song.ActualLocation, original.ActualLocation, StringComparison.Ordinal));
                if (refreshed == null || !refreshed[Instrument.FiveFretGuitar][difficulty] ||
                    !LocalChartGeneration.IsGenerated(refreshed, Instrument.FiveFretGuitar, difficulty))
                    throw new InvalidOperationException("The saved chart could not be verified by the song scanner.");

                if (offer.Managed != null)
                {
                    var job = queue.FindBySongDirectory(original.ActualLocation);
                    if (job?.Stage == ImportStage.Registration) queue.MarkRegistered(job.Id);
                }
                if (this != null && isActiveAndEnabled &&
                    ReferenceEquals(GlobalVariables.State.CurrentSong, original) &&
                    ReferenceEquals(card.Band.Songs, choice))
                {
                    GlobalVariables.State.CurrentSong = refreshed;
                    card.Band.RefreshGeneratedSong(refreshed, card, difficulty);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                manager.TryClearDialog(dialog);
                if (this != null && isActiveAndEnabled) ShowGenerationError(ex, () => OpenGenerationSettings(original));
                else YargLogger.LogException(ex);
            }
            finally
            {
                manager.TryClearDialog(dialog);
                _generationDialog = null;
                _difficultyGeneration = null;
                // A cancellation or failure must not leave a stale Generate/Retry
                // label or move focus away from the attempted difficulty.
                if (this != null && isActiveAndEnabled && ReferenceEquals(card.Band.Songs, choice) &&
                    ReferenceEquals(card.Band.CardFor(card.Player), card))
                {
                    card.RefreshDifficulty(difficulty);
                }
            }
        }

        private void LoadGameplay()
        {
            _songSpeed = ParseSpeedPercent(_speedInput.text) / 100f;
            GlobalVariables.State.SongSpeed = _songSpeed;

            GlobalVariables.Instance.LoadScene(SceneIndex.Gameplay);
        }

        private static float ParseSpeedPercent(string text)
        {
            string typed = text.TrimEnd('%');
            bool parsed = float.TryParse(typed, NumberStyles.Number, null, out float typedPercent);
            float percent = parsed ? typedPercent : DEFAULT_SPEED_PERCENT;
            return Mathf.Clamp(percent, MIN_SPEED_PERCENT, MAX_SPEED_PERCENT);
        }

        public void SongSpeedEndEdit(string text)
        {
            int wholePercent = (int) ParseSpeedPercent(text);

            _speedInput.SetTextWithoutNotify($"{wholePercent}%");
        }
    }
}
