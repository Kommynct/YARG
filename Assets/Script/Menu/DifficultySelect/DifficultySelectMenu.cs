using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Extensions;
using YARG.Core.Game;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Core.Song;
using YARG.Core.Utility;
using YARG.Helpers;
using YARG.Helpers.Extensions;
using YARG.Localization;
using YARG.Menu.Data;
using YARG.Menu.Dialogs;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;
using YARG.Menu.ProfileList;
using YARG.Menu.Filters;
using YARG.Menu.MusicLibrary;
using YARG.Player;
using YARG.Playlists;
using YARG.Song;
using YARG.RemoteLibrary;
using static YARG.Menu.DifficultySelect.PlayerSelectionRules;

namespace YARG.Menu.DifficultySelect
{
    public class DifficultySelectMenu : MonoBehaviour
    {
        /// <summary>
        /// The saved song speed value
        /// </summary>
        private static float _songSpeed = 1f;

        private enum State
        {
            Main,
            Instrument,
            Difficulty,
            Adjustments,
            Modifiers,
            OpenLane,
            Accessibility
        }

        // Done buttons: the ready/sit-out treatment in blue — blue text on the
        // normal row, and while selected a solid blue fill of the whole row
        // behind near-black text.
        private static          Color DONE_TEXT_COLOR => new Color32(0x00, 0xD3, 0xFF, 0xFF);
        private static readonly Color DONE_SELECTED_TEXT_COLOR = new Color32(0x01, 0x22, 0x27, 0xFF);
        private static readonly Color DONE_SELECTED_FILL_COLOR = new Color32(0x00, 0xD3, 0xFF, 0xFF);

        [SerializeField]
        private TextMeshProUGUI _subHeader;
        [SerializeField]
        private Transform _container;
        [SerializeField]
        private NavigationGroup _navGroup;
        [SerializeField]
        private TextMeshProUGUI _text;
        [SerializeField]
        private DifficultyRing _difficultyRing;
        [SerializeField]
        private TMP_InputField _speedInput;
        [SerializeField]
        private TextMeshProUGUI _loadingPhrase;
        [SerializeField]
        private TextMeshProUGUI _warningMessage;
        [SerializeField]
        private GameObject _warningMessageContainer;

        [Space]
        [SerializeField]
        private TextMeshProUGUI _songTitleText;
        [SerializeField]
        private TextMeshProUGUI _artistText;
        [SerializeField]
        private Image _sourceIcon;

        [Space]
        [SerializeField]
        private DifficultyItem _difficultyItemPrefab;
        [SerializeField]
        private DifficultyItem _difficultyGreenPrefab;
        [SerializeField]
        private DifficultyItem _difficultyRedPrefab;
        [SerializeField]
        private DifficultyItem _difficultyItemSmallRedPrefab;
        [SerializeField]
        private GameObject _coloredItemPrefab;
        [SerializeField]
        private GameObject _ringsItemPrefab;
        [SerializeField]
        private ModifierItem _modifierItemPrefab;
        [SerializeField]
        private TextMeshProUGUI _headerText;

        private int _playerIndex;
        private int _vocalModifierSelectIndex = -1;

        private State _lastMenuState;
        private State _menuState;

        private readonly List<Instrument> _possibleInstruments  = new();
        private readonly List<Difficulty> _possibleDifficulties = new();
        private readonly List<Modifier>   _possibleModifiers    = new();

        [NonSerialized]
        private Modifier _excusableModifiers;


        private readonly List<ModifierItem> _modifierItems = new();
        private readonly List<Modifier> _itemModifiers = new();

        private List<SongEntry> _songList;
        private Difficulty? _difficultyFocus;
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

        private YargPlayer CurrentPlayer => PlayerContainer.Players[_playerIndex];

        private ScrollRect _scrollRect;
        private Scrollbar _scrollbar;

        private string _classicHeaderText;

        private void OnEnable()
        {
            string subHeaderKey = GlobalVariables.State.IsPractice ? "Practice" : "Quickplay";
            _subHeader.text = Localize.Key("Menu.Main.Options", subHeaderKey);

            bool useBand = MenuManager.IsOvershellEnabled;

            bool useClassicMenu = !useBand;
            var classicMenuPanel = _container.GetComponentInParent<ScrollRect>(true).transform.parent.gameObject;

            _classicHeaderText ??= _headerText.text;
            _headerText.text = useBand ? LocalizeHeader("Band.Title") : _classicHeaderText;
            classicMenuPanel.SetActive(useClassicMenu);

            if (useBand)
            {
                OpenBand();
                return;
            }

            // Set navigation scheme
            _ = Navigator.Instance.PushScheme(new NavigationScheme(new()
            {
                NavigationScheme.Entry.NavigateUp,
                NavigationScheme.Entry.NavigateDown,
                NavigationScheme.Entry.NavigateSelect,
                new NavigationScheme.Entry(MenuAction.Red, "Menu.Common.Back", () =>
                {
                    if (_menuState == State.Main)
                    {
                        if (_playerIndex == 0)
                        {
                            MenuManager.Instance.PopMenu();
                        }
                        else
                        {
                            ChangePlayer(-1);
                        }
                    }
                    else
                    {
                        // Nested menus back out one level at a time:
                        // OpenLane -> Modifiers -> Adjustments -> Main.
                        _menuState = _menuState switch
                        {
                            State.OpenLane => State.Modifiers,
                            State.Modifiers or State.Accessibility => State.Adjustments,
                            _ => State.Main,
                        };
                        UpdateForPlayer();
                    }
                })
            }, false));

            _speedInput.text = $"{Mathf.RoundToInt(_songSpeed * 100f)}%";
            _songTitleText.text = GlobalVariables.State.CurrentSong.Name;
            _artistText.text = GlobalVariables.State.CurrentSong.Artist;

            if (Setlist.IsPlaying)
            {
                _songList = Setlist.ResolveSongs();
            }
            else
            {
                _songList = new List<SongEntry> { GlobalVariables.State.CurrentSong };
            }

            // Starting a fresh selection session: discard any session-scoped modifiers
            // imposed by a previous song (see ApplySessionModifiers) so each player's
            // own saved selection is what shows and is edited here.
            foreach (var player in PlayerContainer.Players)
            {
                player.Profile.RestoreSavedModifiers();
            }

            // ChangePlayer(0) will update for the current player
            _playerIndex = 0;
            _difficultyFocus = null;
            _vocalModifierSelectIndex = -1;
            ChangePlayer(0);

            _loadingPhrase.text = RichTextUtils.StripRichTextTags(
                GlobalVariables.State.CurrentSong.LoadingPhrase, RichTextTags.BadTags);

            _sourceIcon.sprite = SongSources.SourceToIcon(GlobalVariables.State.CurrentSong.Source);
            _sourceIcon.gameObject.SetActive(_sourceIcon.sprite != null);

            // The header ring is only a template for the per-row rings now (the
            // header shows just the game-mode sprite and name); keep it inactive.
            if (_difficultyRing != null)
            {
                _difficultyRing.gameObject.SetActive(false);
            }

            _scrollRect = GetComponentInChildren<ScrollRect>();
            _scrollbar = GetComponentInChildren<Scrollbar>();
            _navGroup.SelectionChanged += UpdateForSelectionChanged;
        }

        private void UpdateForSelectionChanged(NavigatableBehaviour navigatableBehaviour,
            SelectionOrigin selectionOrigin)
        {
            UpdateScrollbarForSelection();
        }

        private void UpdateScrollbarForSelection()
        {
            if (!_scrollbar)
            {
                return;
            }

            int? index = _navGroup.SelectedIndex;
            if (index is not { } i) return;

            int count = _navGroup.Count;
            if (count <= 0)
            {
                return;
            }

            if (Mathf.Approximately(_scrollbar.size, 1f))
            {
                _scrollbar.value = 1f;
                return;
            }

            float highScrollBound = _scrollbar.size + (1 - _scrollbar.size) * _scrollbar.value;
            float lowScrollBound = (1 - _scrollbar.size) * _scrollbar.value;
            float indexHighBound = 1 - (1 / (float) count) * i;
            float indexLowBound = 1 - (1 / (float) count) * (i + 1);
            if (highScrollBound < indexHighBound)
            {
                _scrollbar.value = (indexHighBound - _scrollbar.size) / (1 - _scrollbar.size);
            }
            else if (lowScrollBound > indexLowBound)
            {
                _scrollbar.value = indexLowBound / (1 - _scrollbar.size);
            }
        }

        private void UpdateForPlayer()
        {
            // Set player text
            var profile = CurrentPlayer.Profile;
            _text.text = $"<sprite name=\"{profile.GameMode.ToResourceName()}\"> {profile.Name}";

            // Reset content
            _navGroup.ClearNavigatables();
            _container.DestroyChildren();
            StatsManager.Instance.UpdateActivePlayers();

            // Create the menu
            switch (_menuState)
            {
                case State.Main:
                    CreateMainMenu();
                    break;
                case State.Instrument:
                    CreateInstrumentMenu();
                    break;
                case State.Difficulty:
                    CreateDifficultyMenu();
                    break;
                case State.Adjustments:
                    CreateAdjustmentsMenu();
                    break;
                case State.Modifiers:
                    CreateModifierMenu();
                    break;
                case State.OpenLane:
                    CreateOpenLaneMenu();
                    break;
                case State.Accessibility:
                    CreateAccessibilityMenu();
                    break;
            }

            _lastMenuState = _menuState;
            RefreshScrollbar();
        }

        private void RefreshScrollbar()
        {
            if (_scrollRect == null)
            {
                UpdateScrollbarForSelection();
                return;
            }

            Canvas.ForceUpdateCanvases();
            _scrollRect.Rebuild(CanvasUpdate.PostLayout);

            if (_scrollRect.ScrollableHeight() <= 0f)
            {
                _scrollRect.verticalNormalizedPosition = 1f;
                return;
            }

            UpdateScrollbarForSelection();
        }

        private void CreateMainMenu()
        {
            var player = CurrentPlayer;

            bool vocalist = IsVocalMode(player);
            var leader = vocalist ? GetVocalChartLeader() : null;
            var requested = vocalist ? VocalChartSelector.ForPreference(leader.Profile.PartyVocalsChartPreference) : default;
            bool vocalChartAvailable = !vocalist || CanPlayVocalChart(_songList, requested);
            bool tooManyMics = vocalist && ExceedsVocalMicLimit(player);
            if (tooManyMics)
            {
                ShowWarning(LocalizeHeader("PartyMicLimit"));
            }
            else if (!vocalChartAvailable && _possibleInstruments.Count > 0)
            {
                ShowWarning(LocalizeHeader("ChartUnavailable"));
            }
            else if (!player.IsReplay && !player.Profile.IsBot &&
                player.Profile.GameMode is (GameMode.Vocals or GameMode.PartyVocals) &&
                player.DeviceInfo.UnresolvedMicrophones.Count > 0)
            {
                int available = player.DeviceInfo.Microphones.Count;
                var missing = player.DeviceInfo.UnresolvedMicrophones;
                ShowWarning(Localize.KeyFormat("Menu.DifficultySelect.WarningMissingBoundMicrophones",
                    available, available + missing.Count, string.Join(", ", missing.Select(mic => mic.Name))));
            }
            else if (player.IsMissingMicrophone)
            {
                ShowWarning(Localize.Key("Menu.DifficultySelect.WarningVocalistNoMicrophone"));
            }
            else if (player.IsMissingController)
            {
                ShowWarning(Localize.Key("Menu.DifficultySelect.WarningPlayerNoInputDevice"));
            }
            else
            {
                ShowWarning(null);
            }

            // Only show all these options if there are instruments available
            if (_possibleInstruments.Count > 0)
            {
                // Ready button
                CreateItem(null, LocalizeHeader("Ready"), _lastMenuState == State.Main, _difficultyGreenPrefab, () =>
                {
                    if (tooManyMics || !vocalChartAvailable)
                        return;
                    // If the player just selected vocal modifiers, don't show them again
                    if (player.Profile.GameMode is (GameMode.Vocals or GameMode.PartyVocals) &&
                        _vocalModifierSelectIndex == -1)
                    {
                        _vocalModifierSelectIndex = _playerIndex;
                    }

                    ChangePlayer(1);
                }, interactable: !tooManyMics && vocalChartAvailable);

                var song = GlobalVariables.State.CurrentSong;
                var currentInstrument = player.Profile.CurrentInstrument;
                IReadOnlyList<Instrument> displayInstruments = _possibleInstruments;
                var instrumentName = GetInstrumentDisplayName(currentInstrument, player.Profile.GameMode);
                bool canChooseInstrument = true;
                if (vocalist)
                {
                    bool resolved = VocalChartSelector.TryResolve(song, requested, out var effective);
                    currentInstrument = (resolved ? effective : requested).ToSourceInstrument();
                    displayInstruments = new[] { Instrument.Harmony, Instrument.Vocals }
                        .Where(song.HasInstrument).ToArray();
                    instrumentName = (resolved ? effective : requested).ToLocalizedName();
                    if (resolved && effective != requested)
                        instrumentName += " " + LocalizeHeader("ChartFallback");
                    canChooseInstrument = leader == player;
                    if (!canChooseInstrument)
                        instrumentName += " " + string.Format(LocalizeHeader("ChartFollowing"), leader.Profile.Name);
                }

                var instrumentItem = CreateItem(LocalizeHeader("Instrument"),
                    instrumentName,
                    _lastMenuState == State.Instrument, _ringsItemPrefab, () =>
                {
                    _menuState = State.Instrument;
                    UpdateForPlayer();
                }, interactable: canChooseInstrument);

                // Show every available instrument's tier wheel on its own row
                // within the item (localized instrument names can be long, so a
                // ring column beside the text doesn't reliably fit). The selected
                // instrument gets a backdrop circle behind its ring; the rest
                // are dimmed, deeper while another field has focus (the black
                // unfocused row hides the circle and shrinks the dim contrast).
                if (_difficultyRing != null && displayInstruments.Count > 0)
                {
                    instrumentItem.GetComponent<DifficultyItemRings>().ShowInstrumentTiers(_difficultyRing,
                        displayInstruments, currentInstrument, song);
                }

                var difficultyItem = CreateItem(LocalizeHeader("Difficulty"),
                    player.Profile.CurrentDifficulty.ToLocalizedName(),
                    _lastMenuState == State.Difficulty, () =>
                {
                    _menuState = State.Difficulty;
                    UpdateForPlayer();
                });
                MarkChartProvenance(difficultyItem, player.Profile.CurrentInstrument, player.Profile.CurrentDifficulty);

                // Only allow vocal modifiers to be selected once (so they don't conflict)
                if (player.Profile.GameMode is not (GameMode.Vocals or GameMode.PartyVocals) ||
                    _vocalModifierSelectIndex == -1 ||
                    _vocalModifierSelectIndex == _playerIndex)
                {
                    var adjustmentsItem = CreateItem(LocalizeHeader("Adjustments"),
                        BuildAdjustmentsSummary(player.Profile, _possibleModifiers, _excusableModifiers, out int optionCount),
                        _lastMenuState is State.Adjustments or State.Modifiers or State.Accessibility, () =>
                    {
                        _menuState = State.Adjustments;
                        UpdateForPlayer();
                    });

                    // With a single active option (or none) the summary fits at
                    // the normal body size; longer lists drop to the header size
                    // to keep the row compact.
                    if (optionCount >= 2)
                    {
                        adjustmentsItem.UseSmallBodyText();
                    }
                }
            }

            // Only show if there is more than one play, only if there is instruments available
            if (_possibleInstruments.Count <= 0 || PlayerContainer.Players.Count != 1)
            {
                // Sit out button
                CreateItem(LocalizeHeader("SitOut"), _possibleInstruments.Count <= 0, _difficultyItemSmallRedPrefab, () =>
                {
                    // If the user went back to sit out, and the vocal modifiers were selected,
                    // deselect them.
                    if (_vocalModifierSelectIndex == _playerIndex)
                    {
                        _vocalModifierSelectIndex = -1;
                    }

                    player.SittingOut = true;
                    ChangePlayer(1);
                });

                // Disconnect button
                CreateItem(LocalizeHeader("Disconnect"), _possibleInstruments.Count <= 0, _difficultyItemSmallRedPrefab, () =>
                {
                    // If the user disconnected, and the vocal modifiers were selected,
                    // deselect them.
                    if (_vocalModifierSelectIndex == _playerIndex)
                    {
                        _vocalModifierSelectIndex = -1;
                    }

                    PlayerContainer.DisposePlayer(player);

                    // Since we're removing one player from the active players list, don't increment the player index.
                    ChangePlayer(0);
                });
            }
        }

        private static bool IsVocalMode(YargPlayer player) =>
            player.Profile.GameMode is GameMode.Vocals or GameMode.PartyVocals;

        private YargPlayer GetVocalChartLeader()
        {
            for (int i = 0; i < _playerIndex; i++)
            {
                var player = PlayerContainer.Players[i];
                if (!player.SittingOut && !player.IsReplay && IsVocalMode(player))
                    return player;
            }
            return CurrentPlayer;
        }

        private void CreateVocalChartMenu()
        {
            var song = GlobalVariables.State.CurrentSong;
            foreach (var preference in new[] { PartyVocalsChartPreference.Solo, PartyVocalsChartPreference.Harmony })
            {
                var requested = VocalChartSelector.ForPreference(preference);
                bool available = CanPlayVocalChart(_songList, requested);
                string label = GetVocalChartLabel(song, requested, available);
                CreateItem(null, label, CurrentPlayer.Profile.PartyVocalsChartPreference == preference, () =>
                {
                    CurrentPlayer.Profile.PartyVocalsChartPreference = preference;
                    _menuState = State.Main;
                    UpdateForPlayer();
                }, interactable: available);
            }
        }

        private void ShowWarning(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                _warningMessageContainer.SetActive(false);
                _warningMessage.text = "";
            }
            else
            {
                _warningMessageContainer.SetActive(true);
                _warningMessage.text = message;
            }
        }

        private void CreateInstrumentMenu()
        {
            if (IsVocalMode(CurrentPlayer))
            {
                CreateVocalChartMenu();
                return;
            }

            var song = GlobalVariables.State.CurrentSong;

            foreach (var instrument in _possibleInstruments)
            {
                bool selected = CurrentPlayer.Profile.CurrentInstrument == instrument;
                string label = GetInstrumentLabelWithTier(song, instrument, CurrentPlayer.Profile.GameMode);

                CreateItem(label, selected, () =>
                {
                    PickInstrument(CurrentPlayer.Profile, instrument, _possibleInstruments);
                    FiltersMenu.ResetIntensityFiltersForProfile(CurrentPlayer.Profile);
                    UpdatePossibleDifficulties();
                    UpdatePossibleModifiers();

                    _menuState = State.Main;
                    UpdateForPlayer();
                });
            }
        }

        private void MarkChartProvenance(DifficultyItem item, Instrument instrument, Difficulty difficulty)
        {
            if (_songList.Any(song => LocalChartGeneration.IsGenerated(song, instrument, difficulty)))
                item.SetChartIndicator("AI");
            else if (instrument == Instrument.FiveFretGuitar && _songList.Any(LocalChartGeneration.HasUnverifiedProvenance))
                item.SetChartIndicator("AI?");
        }

        private bool CanOfferGeneration => _songList?.Count == 1 && !Setlist.IsPlaying &&
            GlobalVariables.State.CurrentCareer == null && !GlobalVariables.State.IsReplay &&
            !GlobalVariables.State.PlayingWithReplay && CurrentPlayer.Profile.CurrentInstrument == Instrument.FiveFretGuitar;

        private GenerationOffer GetGenerationOffer()
        {
            if (!CanOfferGeneration) return null;
            var song = _songList[0];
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

        private void CreateDifficultyMenu()
        {
            var instrument = CurrentPlayer.Profile.CurrentInstrument;
            GenerationOffer offer = null;
            try { offer = GetGenerationOffer(); }
            catch (Exception ex) { YargLogger.LogException(ex); }

            var choices = _possibleDifficulties.AsEnumerable();
            if (offer != null)
                choices = choices.Concat(offer.Levels.Select(level => (Difficulty)Enum.Parse(typeof(Difficulty), level, true))).Distinct();
            // Expert above lower levels; no model-only Beginner or Expert+ rows.
            if (instrument == Instrument.FiveFretGuitar)
                choices = choices.OrderByDescending(difficulty => (int)difficulty);

            var focus = _difficultyFocus ?? CurrentPlayer.Profile.CurrentDifficulty;
            _difficultyFocus = null;
            foreach (var difficulty in choices)
            {
                bool selected = focus == difficulty;
                string label = difficulty.ToLocalizedName();
                if (_possibleDifficulties.Contains(difficulty))
                {
                    var item = CreateItem(label, selected, () =>
                    {
                        CurrentPlayer.Profile.CurrentDifficulty
                            = CurrentPlayer.Profile.DifficultyFallback
                            = difficulty;
                        _menuState = State.Main;
                        UpdateForPlayer();
                    });
                    MarkChartProvenance(item, instrument, difficulty);
                    continue;
                }

                var job = offer?.Managed;
                var level = LevelName(difficulty);
                var action = job?.ActionForMissingDifficulty(level) ?? MissingDifficultyAction.Generate;
                string status = action == MissingDifficultyAction.Busy ? "Waiting" : action.ToString();
                var row = CreateItem(label, selected, () => OfferDifficulty(difficulty));
                // The AI badge is reserved for verified playable results.
                row.SetChartIndicator(action is MissingDifficultyAction.Generating or MissingDifficultyAction.Busy ? "…" : "+",
                    status, offer: true);
            }
        }

        private static string SafeText(string value) =>
            (value ?? "").Replace("<", "‹").Replace(">", "›");

        private void OfferDifficulty(Difficulty difficulty)
        {
            if (_difficultyGeneration != null || DialogManager.Instance.IsDialogShowing) return;
            try
            {
                var offer = GetGenerationOffer();
                string level = LevelName(difficulty);
                if (offer == null || !offer.Levels.Contains(level) || _possibleDifficulties.Contains(difficulty))
                    throw new InvalidOperationException("This difficulty cannot be generated for the selected song.");
                var song = _songList[0];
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
                                _difficultyFocus = difficulty;
                                UpdateForPlayer();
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
                    if (!manager.TryClearDialog(confirm) || !isActiveAndEnabled) return;
                    try
                    {
                        if (needsTrust) offer.Runtime.Plugins.TrustForGeneration(offer.Plugin);
                        if (needsLicense) offer.Runtime.Plugins.AcceptModelLicense(offer.Plugin, offer.Model);
                        if (needsTrust || needsLicense) offer.Runtime.Save();
                        GenerateDifficulty(song, difficulty, offer, options).Forget();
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

        private async UniTaskVoid GenerateDifficulty(SongEntry original, Difficulty difficulty, GenerationOffer offer,
            GenerationOptions options)
        {
            if (_difficultyGeneration != null) return;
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
                if (this == null || !isActiveAndEnabled) return;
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
                if (this != null && isActiveAndEnabled && ReferenceEquals(GlobalVariables.State.CurrentSong, original))
                {
                    GlobalVariables.State.CurrentSong = refreshed;
                    _songList[0] = refreshed;
                    var previous = CurrentPlayer.Profile.CurrentDifficulty;
                    UpdatePossibleDifficulties();
                    if (_possibleDifficulties.Contains(previous)) CurrentPlayer.Profile.CurrentDifficulty = previous;
                    UpdatePossibleModifiers();
                    _difficultyFocus = difficulty;
                    _menuState = State.Difficulty;
                    UpdateForPlayer();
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
                if (this != null && isActiveAndEnabled && _menuState == State.Difficulty &&
                    ReferenceEquals(GlobalVariables.State.CurrentSong, original))
                {
                    _difficultyFocus = difficulty;
                    UpdateForPlayer();
                }
            }
        }

        // Intermediate menu grouping the Modifiers and Accessibility sub-menus,
        // each previewing its active options in its body text.
        private void CreateAdjustmentsMenu()
        {
            var profile = CurrentPlayer.Profile;

            CreateItem(LocalizeHeader("Modifiers"),
                BuildModifierSummary(profile, _possibleModifiers, _excusableModifiers),
                _lastMenuState != State.Accessibility, () =>
            {
                _menuState = State.Modifiers;
                UpdateForPlayer();
            });

            if (HasAccessibilityOptions(profile, _possibleModifiers))
            {
                CreateItem(LocalizeHeader("Accessibility"),
                    BuildAccessibilitySummary(profile, _possibleModifiers),
                    _lastMenuState == State.Accessibility, () =>
                {
                    _menuState = State.Accessibility;
                    UpdateForPlayer();
                });
            }

            // Create done button
            CreateDoneItem(() =>
            {
                _menuState = State.Main;
                UpdateForPlayer();
            });
        }

        private void CreateDoneItem(UnityAction action)
        {
            var btn = Instantiate(_coloredItemPrefab, _container).GetComponent<DifficultyItem>();
            btn.Initialize(LocalizeHeader("Done"), action);
            btn.SetInteractable(true);
            _navGroup.AddNavigatable(btn.Button);

            var colorizer = btn.GetComponent<DifficultyItemColorizer>();
            colorizer.SetButtonColor(DONE_TEXT_COLOR, DONE_SELECTED_TEXT_COLOR);
            colorizer.SetSelectionFill(DONE_SELECTED_FILL_COLOR);
        }

        private void CreateModifierMenu()
        {
            var profile = CurrentPlayer.Profile;

            _modifierItems.Clear();
            _itemModifiers.Clear();

            foreach (var modifier in _possibleModifiers)
            {
                // Accessibility-relocated modifiers live in the Accessibility menu
                if (IsAccessibilityModifier(modifier)) continue;

                AddModifierToggle(profile, modifier);
            }

            // Five-lane keys: the three-state OpenLaneDisplayType gets its own
            // sub-menu with the options laid out explicitly (a pair of dependent
            // toggles read poorly, especially once localized).
            if (profile.GameMode == GameMode.ProKeys)
            {
                CreateItem(LocalizeHeader("DedicatedOpenLane"),
                    profile.OpenLaneDisplayType.ToLocalizedName(),
                    _lastMenuState == State.OpenLane, () =>
                {
                    _menuState = State.OpenLane;
                    UpdateForPlayer();
                });
            }

            // Create done button (back to the Adjustments menu these nest under)
            CreateDoneItem(() =>
            {
                _menuState = State.Adjustments;
                UpdateForPlayer();
            });

            _navGroup.SelectFirst();
        }

        private void CreateOpenLaneMenu()
        {
            var profile = CurrentPlayer.Profile;

            // Title row (same string as the Modifiers-menu row that leads here)
            // so the menu identifies itself; not part of the nav group.
            Instantiate(_difficultyItemPrefab, _container)
                .InitializeAsTitle(LocalizeHeader("DedicatedOpenLane"));

            foreach (var displayType in ProfileSettingsCatalog.OPEN_LANE_DISPLAY_TYPES)
            {
                var capture = displayType;
                bool selected = profile.OpenLaneDisplayType == displayType;
                CreateItem(displayType.ToLocalizedName(), selected, () =>
                {
                    profile.OpenLaneDisplayType = capture;

                    _menuState = State.Modifiers;
                    UpdateForPlayer();
                });
            }
        }

        private void CreateAccessibilityMenu()
        {
            var profile = CurrentPlayer.Profile;

            _modifierItems.Clear();
            _itemModifiers.Clear();

            if (SupportsLeftyFlip(profile.GameMode))
            {
                // Takes effect at track build time since this menu precedes gameplay.
                AddProfileToggle(LocalizeHeader("LeftyFlip"), profile.LeftyFlip,
                    on => profile.LeftyFlip = on);
            }

            if (SupportsRangeShifts(profile.GameMode))
            {
                AddProfileToggle(LocalizeHeader("NoRangeShifts"), HasNoRangeShifts(profile, _possibleModifiers),
                    on => SetNoRangeShifts(profile, _possibleModifiers, on));
            }

            foreach (var modifier in _possibleModifiers)
            {
                if (!IsAccessibilityModifier(modifier)) continue;
                if (modifier == Modifier.RangeCompress) continue; // folded in above

                AddModifierToggle(profile, modifier);
            }

            // Create done button (back to the Adjustments menu these nest under)
            CreateDoneItem(() =>
            {
                _menuState = State.Adjustments;
                UpdateForPlayer();
            });

            _navGroup.SelectFirst();
        }

        // A ModifierItem toggle bound to arbitrary state (profile flags, display
        // types) rather than a Modifier enum value.
        private ModifierItem AddProfileToggle(string label, bool active, Action<bool> onChanged)
        {
            var btn = Instantiate(_modifierItemPrefab, _container);
            btn.Initialize(label, active, onChanged);
            _navGroup.AddNavigatable(btn);
            return btn;
        }

        private void AddModifierToggle(YargProfile profile, Modifier modifier)
        {
            var btn = AddProfileToggle(modifier.ToLocalizedName(),
                profile.IsModifierActive(modifier), active =>
            {
                // Enable/disable the modifier
                if (active)
                {
                    profile.AddSingleModifier(modifier);
                }
                else
                {
                    profile.RemoveModifiers(modifier);
                }

                UpdateModifierMenu();
            });

            _modifierItems.Add(btn);
            _itemModifiers.Add(modifier);
        }

        private void UpdateModifierMenu()
        {
            var profile = CurrentPlayer.Profile;

            for (int i = 0; i < _modifierItems.Count; i++)
            {
                var item = _modifierItems[i];
                var modifier = _itemModifiers[i];

                item.Active = profile.IsModifierActive(modifier);
            }
        }

        private void UpdatePossibleModifiers()
        {
            var profile = CurrentPlayer.Profile;

            // Get the possible modifiers (split the enum into multiple) and
            // make sure current modifiers are valid, and remove the invalid ones
            _excusableModifiers = CollectPossibleModifiers(profile, _possibleModifiers);
        }

        private void ChangePlayer(int add)
        {
            _playerIndex += add;
            _menuState = State.Main;

            if (GlobalVariables.State.CurrentCareer is not null)
            {
                // A career run never includes bots - a game played with them cannot commit career
                // progress at all - so they are forced to sit out and never get a selection screen.
                while (_playerIndex >= 0 && _playerIndex < PlayerContainer.Players.Count &&
                       PlayerContainer.Players[_playerIndex].Profile.IsBot)
                {
                    PlayerContainer.Players[_playerIndex].SittingOut = true;
                    _playerIndex += add >= 0 ? 1 : -1;
                }

                if (_playerIndex < 0)
                {
                    // Everything before the first playable player is a bot, so there is nowhere to
                    // step back to; leaving the menu is the only way out, same as on the first player.
                    _playerIndex = 0;
                    MenuManager.Instance.PopMenu();
                    return;
                }
            }

            // When the user(s) have selected all of their difficulties, move on
            if (_playerIndex >= PlayerContainer.Players.Count)
            {
                // If everyone is sitting out, show a warning and boot back to music library
                if (PlayerContainer.Players.All(i => i.SittingOut))
                {
                    MenuManager.Instance.PopMenu();

                    DialogManager.Instance.ShowMessage("Nobody's Playing!",
                        "You tried to play a song with every player sitting out.");

                    return;
                }

                // Ensure all vocal players have the same modifiers active
                if (_vocalModifierSelectIndex != -1)
                {
                    // Call the player with the selected modifiers, the "primary player"
                    var primaryPlayer = PlayerContainer.Players[_vocalModifierSelectIndex];
                    ShareVocalModifiers(primaryPlayer, PlayerContainer.Players);
                }

                LoadGameplay();
                return;
            }

            var profile = CurrentPlayer.Profile;
            var song = GlobalVariables.State.CurrentSong;

            // Get the possible instruments for this show and player
            // TODO: We should probably allow players to select instruments that are not in
            //  all songs and have them sit out songs that don't have that instrument
            // TODO: We should also let Ekit users choose an option that switches them between
            // each song's native drum format
            _possibleInstruments.Clear();
            var allowedInstruments = IsVocalMode(CurrentPlayer)
                ? new[] { Instrument.PartyVocals }
                : profile.GameMode.PossibleInstrumentsForSong(song);

            foreach (var instrument in allowedInstruments)
            {
                bool invalidInstrument = false;
                foreach (var showSong in _songList)
                {
                    if (!SongHasInstrument(showSong, instrument))
                    {
                        invalidInstrument = true;
                        break;
                    }
                }

                if (!invalidInstrument)
                {
                    _possibleInstruments.Add(instrument);
                }
            }

            // If the player's preferred instrument is available, set CurrentInstrument to that
            if (_possibleInstruments.Contains(profile.PreferredInstrument))
            {
                profile.CurrentInstrument = profile.PreferredInstrument;
            }

            // Set the instrument to a valid one
            if (!_possibleInstruments.Contains(profile.CurrentInstrument) && _possibleInstruments.Count > 0)
            {
                profile.CurrentInstrument = _possibleInstruments[0];
            }

            UpdatePossibleModifiers();

            // Don't sit out by default
            CurrentPlayer.SittingOut = false;

            // Update the possible difficulties as well
            UpdatePossibleDifficulties();

            UpdateForPlayer();
        }

        private void UpdatePossibleDifficulties()
        {
            CollectPossibleDifficulties(CurrentPlayer.Profile, _songList, _possibleDifficulties);
        }

        private void OnDisable()
        {
            var overshell = MenuManager.Instance.Overshell;
            if (overshell.IsOpen)
            {
                overshell.Close();
                return;
            }

            _difficultyGeneration?.Cancel();
            if (_generationDialog != null && DialogManager.Instance != null)
                DialogManager.Instance.TryClearDialog(_generationDialog);
            Navigator.Instance.PopScheme();
        }

        private void OpenBand()
        {
            var state = GlobalVariables.State;
            var song = state.CurrentSong;

            _speedInput.text = $"{Mathf.RoundToInt(_songSpeed * 100f)}%";
            _songTitleText.text = song.Name;
            _artistText.text = song.Artist;
            _sourceIcon.sprite = SongSources.SourceToIcon(song.Source);
            bool hasSourceIcon = _sourceIcon.sprite != null;
            _sourceIcon.gameObject.SetActive(hasSourceIcon);
            _loadingPhrase.text = RichTextUtils.StripRichTextTags(song.LoadingPhrase, RichTextTags.BadTags);
            ShowWarning(null);

            if (_difficultyRing != null)
            {
                _difficultyRing.gameObject.SetActive(false);
            }

            _songList = Setlist.IsPlaying
                ? Setlist.ResolveSongs()
                : new List<SongEntry> { song };

            bool isCareer = state.CurrentCareer is not null;
            MenuManager.Instance.Overshell.Open(
                songs: _songList,
                currentSong: song,
                isCareer: isCareer,
                ringTemplate: _difficultyRing,
                startSong: LoadGameplay,
                exitMenu: MenuManager.Instance.PopMenu);
        }

        private void LoadGameplay()
        {
            const float MIN_SONG_SPEED = 0.1f;
            const float MAX_SONG_SPEED = 50.0f;

            // This will always work (as it's set up in the input field)
            // The max speed that the game can keep up with is 5000%
            float speed = float.Parse(_speedInput.text.TrimEnd('%')) / 100f;
            speed = Mathf.Clamp(speed, MIN_SONG_SPEED, MAX_SONG_SPEED);
            _songSpeed = speed;
            GlobalVariables.State.SongSpeed = speed;

            GlobalVariables.Instance.LoadScene(SceneIndex.Gameplay);
        }

        private DifficultyItem CreateItem(string header, string body, bool selected, DifficultyItem difficultyItem, UnityAction a, bool interactable = true)
        {
            var btn = Instantiate(difficultyItem, _container);
            return FinishCreateItem(btn, header, body, selected, a, interactable);
        }

        private DifficultyItem CreateItem(string header, string body, bool selected, GameObject itemPrefab, UnityAction a, bool interactable = true)
        {
            var btn = Instantiate(itemPrefab, _container).GetComponent<DifficultyItem>();
            return FinishCreateItem(btn, header, body, selected, a, interactable);
        }

        private DifficultyItem FinishCreateItem(DifficultyItem btn, string header, string body,
            bool selected, UnityAction a, bool interactable = true)
        {
            if (header is null)
            {
                btn.Initialize(body, a);
            }
            else
            {
                btn.Initialize(header, body, a);
            }

            btn.SetInteractable(interactable);

            // Non-interactable items (e.g. a forced single-chart choice) are shown dimmed and
            // kept out of the nav group so they can't be focused or activated.
            if (!interactable)
            {
                return btn;
            }

            _navGroup.AddNavigatable(btn.Button);

            if (selected)
            {
                _navGroup.SelectLast();
            }

            return btn;
        }

        private DifficultyItem CreateItem(string body, bool selected, DifficultyItem difficultyItem, UnityAction a)
        {
            return CreateItem(null, body, selected, difficultyItem, a);
        }

        private DifficultyItem CreateItem(string header, string body, bool selected, UnityAction a, bool interactable = true)
        {
            return CreateItem(header, body, selected, _difficultyItemPrefab, a, interactable);
        }

        private DifficultyItem CreateItem(string body, bool selected, UnityAction a)
        {
            return CreateItem(null, body, selected, a);
        }

        private string LocalizeHeader(string key)
        {
            return Localize.Key("Menu.DifficultySelect", key);
        }

        public void SongSpeedEndEdit(string text)
        {
            if (!float.TryParse(text.TrimEnd('%'), NumberStyles.Number, null, out var speed))
            {
                speed = 100;
            }

            int intSpeed = (int) Math.Clamp(speed, 10, 5000);

            _speedInput.SetTextWithoutNotify($"{intSpeed}%");
        }
    }
}
