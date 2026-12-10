using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.EventSystems;
using YARG.Core;
using YARG.Core.Input;
using YARG.Input;
using YARG.Menu.Persistent;
using YARG.Player;

namespace YARG.Menu.Navigation
{
    public readonly struct NavigationContext
    {
        /// <summary>
        /// The type of navigation.
        /// </summary>
        public readonly MenuAction Action;

        /// <summary>
        /// The <see cref="YargPlayer"/> that this event was invoked from.
        /// </summary>
        public readonly YargPlayer Player;

        /// <summary>
        /// Whether or not this action is a repeat.
        /// </summary>
        public readonly bool IsRepeat;

        public NavigationContext(MenuAction action, YargPlayer player, bool repeat = false)
        {
            Action = action;
            Player = player;
            IsRepeat = repeat;
        }

        public bool IsSameAs(NavigationContext other)
        {
            return other.Action == Action && other.Player == Player;
        }

        public NavigationContext AsRepeat()
        {
            return new NavigationContext(Action, Player, true);
        }
    }

    [DefaultExecutionOrder(-10)]
    public class Navigator : MonoSingleton<Navigator>
    {
        private const float INPUT_REPEAT_TIME = 0.035f;
        private const float KEYBOARD_REPEAT_TIME = 0.055f;
        private const float KEYBOARD_REPEAT_DELAY = 0.38f;
        private const float INPUT_REPEAT_COOLDOWN = 0.5f;

        private static readonly HashSet<MenuAction> RepeatActions = new()
        {
            MenuAction.Up,
            MenuAction.Down,
            MenuAction.Left,
            MenuAction.Right,
        };

        /// <summary>
        /// Tracks a held directional input so we can repeat it.
        /// </summary>
        private class RepeatContext
        {
            public readonly NavigationContext Context;
            public float Timer;

            public RepeatContext(NavigationContext context)
            {
                Context = context;
                Timer = INPUT_REPEAT_COOLDOWN;
            }
        }

        /// <summary>
        /// Tracks a held action
        /// </summary>
        private class NavigationHold
        {
            public readonly NavigationContext Context;
            public readonly HoldTracker Tracker;

            public NavigationHold(NavigationContext context, HoldTracker tracker)
            {
                Context = context;
                Tracker = tracker;
            }
        }

        public class HoldContext
        {
            public readonly NavigationContext Context;
            public float Timer;

            public HoldContext(NavigationContext context)
            {
                Context = context;
                Timer = INPUT_REPEAT_COOLDOWN;
            }
        }

        public bool MusicPlayerActive => HelpBar.Instance.MusicPlayer.isActiveAndEnabled;

        private bool _disableMenuInputs;

        public bool DisableMenuInputs
        {
            get => _disableMenuInputs;
            set => SetDisableMenuInputs(value);
        }

        public event Action<NavigationContext> NavigationEvent;

        private readonly List<RepeatContext> _repeatInputs = new();
        private readonly List<NavigationHold> _holdInputs = new();
        private readonly Stack<NavigationScheme> _schemeStack = new();

        private readonly struct SearchTarget
        {
            public readonly TMP_InputField Field;
            public readonly Action Clear;
            public readonly Func<bool> HasQuery;
            public readonly TMP_InputField.OnValidateInput PreviousValidator;
            public readonly TMP_InputField.OnValidateInput FilterValidator;
            public readonly bool PreviousSelectAll;

            public SearchTarget(TMP_InputField field, Action clear, Func<bool> hasQuery)
            {
                Field = field;
                Clear = clear;
                HasQuery = hasQuery;
                PreviousValidator = field.onValidateInput;
                var previousValidator = PreviousValidator;
                FilterValidator = (text, index, character) =>
                    IsSpuriousMetaText(character) ? '\0' :
                    previousValidator?.Invoke(text, index, character) ?? character;
                PreviousSelectAll = field.onFocusSelectAll;
                field.onFocusSelectAll = false;
                field.onValidateInput = FilterValidator;
            }

            public void Restore()
            {
                if (Field == null) return;
                if (Field.onValidateInput == FilterValidator)
                    Field.onValidateInput = PreviousValidator;
                Field.onFocusSelectAll = PreviousSelectAll;
            }
        }

        private static readonly List<SearchTarget> SearchTargets = new();

        private static bool IsSpuriousMetaText(char character)
        {
            // Some Linux backends leak the Super keycode as text (LeftMeta=310=U+0136).
            bool linux = Application.platform is RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor;
            return linux && (character == (char)KeyCode.LeftMeta ||
                character == (char)KeyCode.RightMeta);
        }

        private Keyboard _textKeyboard;
        private TMP_InputField _pendingSearchFocus;
        private string _pendingSearchText = string.Empty;
        private GameObject _lastSelectedTextOwner;
        private TMP_InputField _otherTextField;
        private TMP_InputField.OnValidateInput _otherPreviousValidator;
        private TMP_InputField.OnValidateInput _otherFilterValidator;
        private bool _selectSearchText;
        private Key _heldKeyboardDirection = Key.None;
        private float _nextKeyboardRepeat;

        public static void RegisterSearchField(TMP_InputField field, Action clear, Func<bool> hasQuery)
        {
            if (field == null) return;
            field.restoreOriginalTextOnEscape = false;
            UnregisterSearchField(field);
            SearchTargets.Add(new SearchTarget(field, clear, hasQuery));
        }

        public static void UnregisterSearchField(TMP_InputField field)
        {
            for (int i = SearchTargets.Count - 1; i >= 0; i--)
            {
                var target = SearchTargets[i];
                if (target.Field != null && target.Field != field) continue;
                target.Restore();
                SearchTargets.RemoveAt(i);
            }
        }

        public static bool IsRegisteredSearchField(TMP_InputField field)
        {
            return field != null && SearchTargets.Exists(target => target.Field == field);
        }

        private void SetDisableMenuInputs(bool value)
        {
            if (_disableMenuInputs == value) return;

            _disableMenuInputs = value;

            if (_disableMenuInputs)
            {
                _repeatInputs.Clear();

                for (int i = _holdInputs.Count - 1; i >= 0; i--)
                {
                    _holdInputs[i].Tracker.StopHolding();
                    _holdInputs[i].Tracker.ClearEvents();
                }

                _holdInputs.Clear();
            }
        }

        private void Start()
        {
            InputManager.MenuInput += ProcessInput;
            UpdateDesktopTextKeyboard();
            UpdateHelpBar().Forget();
        }

        protected override void SingletonDestroy()
        {
            InputManager.MenuInput -= ProcessInput;
            if (_textKeyboard != null)
                _textKeyboard.onTextInput -= OnTextInput;
            RestoreOtherTextFieldValidator();
            foreach (var target in SearchTargets)
                target.Restore();
            SearchTargets.Clear();
        }

        private void Update()
        {
            UpdateOtherTextFieldValidator();
            UpdateDesktopKeyboard();
            if (ShouldBlockInputs())
            {
                if (_repeatInputs.Count > 0 || _holdInputs.Count > 0)
                {
                    _repeatInputs.Clear();
                    for (int i = _holdInputs.Count - 1; i >= 0; i--)
                    {
                        _holdInputs[i].Tracker.StopHolding();
                        _holdInputs[i].Tracker.ClearEvents();
                    }
                    _holdInputs.Clear();
                }
                return;
            }

            foreach (var hold in _holdInputs)
            {
                hold.Tracker.Tick();
            }

            foreach (var repeat in _repeatInputs)
            {
                repeat.Timer -= Time.unscaledDeltaTime;

                if (repeat.Timer <= 0f)
                {
                    repeat.Timer = INPUT_REPEAT_TIME;
                    InvokeNavigationEvent(repeat.Context.AsRepeat());
                }
            }
        }


        private SearchTarget? ActiveSearchTarget()
        {
            if (DialogManager.Instance != null && DialogManager.Instance.IsDialogShowing)
                return null;

            if (YARG.Menu.Filters.FiltersMenu.Instance is { isActiveAndEnabled: true })
                return null;

            bool settingsOpen = YARG.Menu.Settings.SettingsMenu.Instance is { isActiveAndEnabled: true };
            for (int i = SearchTargets.Count - 1; i >= 0; i--)
            {
                var target = SearchTargets[i];
                if (target.Field == null || !target.Field.gameObject.activeInHierarchy)
                    continue;

                if (settingsOpen &&
                    target.Field.GetComponentInParent<YARG.Menu.Settings.SettingsMenu>() == null)
                    continue;

                // The library search is not available while its context menu is open.
                if (target.Field.GetComponentInParent<YARG.Menu.MusicLibrary.MusicLibraryMenu>() is { } library &&
                    library.HasDesktopSearchOverlay)
                    continue;

                return target;
            }

            return null;
        }

        private void RestoreOtherTextFieldValidator()
        {
            if (_otherTextField != null && _otherTextField.onValidateInput == _otherFilterValidator)
                _otherTextField.onValidateInput = _otherPreviousValidator;
            _otherTextField = null;
            _otherPreviousValidator = null;
            _otherFilterValidator = null;
        }

        private void UpdateOtherTextFieldValidator()
        {
            if (Application.platform is not (RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor))
                return;

            var selected = EventSystem.current?.currentSelectedGameObject;
            if (selected == _lastSelectedTextOwner)
                return;

            _lastSelectedTextOwner = selected;
            RestoreOtherTextFieldValidator();
            var field = selected?.GetComponentInParent<TMP_InputField>();
            if (field == null || IsRegisteredSearchField(field))
                return;

            _otherTextField = field;
            _otherPreviousValidator = field.onValidateInput;
            var previousValidator = _otherPreviousValidator;
            _otherFilterValidator = (text, index, character) =>
                IsSpuriousMetaText(character) ? '\0' :
                previousValidator?.Invoke(text, index, character) ?? character;
            field.onValidateInput = _otherFilterValidator;
        }

        private static bool EditingOtherTextField()
        {
            var selected = EventSystem.current?.currentSelectedGameObject;
            if (selected == null)
                return false;

            var field = selected.GetComponentInParent<TMP_InputField>();
            return field != null && field.isFocused && !IsRegisteredSearchField(field);
        }

        private bool KeyboardCaptureActive()
        {
            return InputControlBindingHelper.Instance != null &&
                InputControlBindingHelper.Instance.IsCapturing;
        }

        private void MarkDesktopInput(bool keyboard)
        {
            if (HelpBar.Instance != null)
                HelpBar.Instance.SetDesktopKeyboardMode(keyboard);
        }

        private YARG.Menu.MusicLibrary.MusicLibraryMenu ActiveDesktopLibrary()
        {
            if (DialogManager.Instance is { IsDialogShowing: true } ||
                YARG.Menu.Settings.SettingsMenu.Instance is { isActiveAndEnabled: true } ||
                YARG.Menu.Filters.FiltersMenu.Instance is { isActiveAndEnabled: true })
                return null;

            var library = FindFirstObjectByType<YARG.Menu.MusicLibrary.MusicLibraryMenu>();
            return library != null && library.isActiveAndEnabled && !library.HasDesktopSearchOverlay
                ? library
                : null;
        }

        private void UpdateDesktopTextKeyboard()
        {
            var keyboard = Keyboard.current;
            if (_textKeyboard == keyboard)
                return;

            if (_textKeyboard != null)
                _textKeyboard.onTextInput -= OnTextInput;
            _textKeyboard = keyboard;
            if (_textKeyboard != null)
                _textKeyboard.onTextInput += OnTextInput;
        }

        private bool InvokeDesktopShortcut(DesktopShortcutAction action)
        {
            if (action == DesktopShortcutAction.FocusSearch)
            {
                var target = ActiveSearchTarget();
                if (target is not { } search) return false;

                _pendingSearchFocus = search.Field;
                _selectSearchText = true;
                _pendingSearchText = string.Empty;
                MarkDesktopInput(true);
                return true;
            }

            var library = ActiveDesktopLibrary();
            if (library == null || !library.ExecuteDesktopShortcut(action))
                return false;

            MarkDesktopInput(true);
            return true;
        }

        private void UpdateDesktopKeyboard()
        {
            UpdateDesktopTextKeyboard();
            var keyboard = Keyboard.current;
            if (DesktopKeyboardShortcuts.ProcessCapture(keyboard))
            {
                _heldKeyboardDirection = Key.None;
                return;
            }
            bool inMenu = GlobalVariables.Instance != null &&
                GlobalVariables.Instance.CurrentScene == SceneIndex.Menu;
            bool inGameplayPause = GlobalVariables.Instance != null &&
                GlobalVariables.Instance.CurrentScene == SceneIndex.Gameplay &&
                Time.timeScale == 0f && _schemeStack.Count > 0;
            if (keyboard == null || !Application.isFocused ||
                (!inMenu && !inGameplayPause) ||
                ShouldBlockInputs() || KeyboardCaptureActive())
            {
                _heldKeyboardDirection = Key.None;
                return;
            }

            var search = ActiveSearchTarget();
            for (int i = 0; i < SearchTargets.Count; i++)
            {
                var field = SearchTargets[i].Field;
                if (field != null && field.isFocused &&
                    (search is not { } active || active.Field != field))
                    field.DeactivateInputField();
            }

            bool ctrl = keyboard.ctrlKey.isPressed;
            bool alt = keyboard.altKey.isPressed;

            if (ctrl && !alt && keyboard.vKey.wasPressedThisFrame && search is { } pasteTarget &&
                !pasteTarget.Field.isFocused && !EditingOtherTextField())
            {
                string text = GUIUtility.systemCopyBuffer;
                if (!string.IsNullOrEmpty(text))
                {
                    pasteTarget.Field.text += text.Replace('\r', ' ').Replace('\n', ' ');
                    _pendingSearchFocus = pasteTarget.Field;
                    _selectSearchText = false;
                    MarkDesktopInput(true);
                }
                return;
            }

            if (EditingOtherTextField())
                return;

            if (!inGameplayPause && DesktopKeyboardShortcuts.ProcessShortcuts(keyboard,
                search?.HasQuery() ?? false, search?.Field.isFocused ?? false, search != null, InvokeDesktopShortcut))
                return;

            if (keyboard.escapeKey.wasPressedThisFrame)
            {
                // Gameplay owns the pause/resume key; do not also navigate Back.
                if (inGameplayPause)
                    return;

                var selected = EventSystem.current?.currentSelectedGameObject;
                if (search is { } active &&
                    (active.HasQuery() || active.Field.isFocused ||
                        (selected != null && selected.GetComponentInParent<TMP_InputField>() == active.Field)))
                {
                    if (active.HasQuery())
                        active.Clear();

                    active.Field.DeactivateInputField();
                    if (selected != null && selected.GetComponentInParent<TMP_InputField>() == active.Field)
                        EventSystem.current.SetSelectedGameObject(null);

                    _pendingSearchFocus = null;
                    _pendingSearchText = string.Empty;
                }
                else if (DialogManager.Instance != null && DialogManager.Instance.IsDialogShowing)
                {
                    DialogManager.Instance.ClearDialog();
                }
                else
                {
                    InvokeDesktopNavigation(MenuAction.Red);
                }
                return;
            }

            if (ctrl || alt || (keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed))
                return;

            if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
            {
                if (search is not null &&
                    YARG.Menu.Settings.SettingsMenu.Instance is { SearchResultsPending: true })
                    return;

                InvokeDesktopNavigation(MenuAction.Green);
                return;
            }

            if (keyboard.tabKey.wasPressedThisFrame)
            {
                InvokeDesktopNavigation(keyboard.shiftKey.isPressed ? MenuAction.Up : MenuAction.Down);
                return;
            }

            bool paging = keyboard.pageUpKey.wasPressedThisFrame || keyboard.pageDownKey.wasPressedThisFrame;
            bool edge = !(search?.Field.isFocused ?? false) &&
                (keyboard.homeKey.wasPressedThisFrame || keyboard.endKey.wasPressedThisFrame);
            if (paging || edge)
            {
                var activeLibrary = ActiveDesktopLibrary();
                if (activeLibrary != null)
                {
                    if (paging)
                        activeLibrary.DesktopNavigatePage(keyboard.pageDownKey.wasPressedThisFrame ? 10 : -10);
                    else
                        activeLibrary.DesktopNavigateEdge(keyboard.endKey.wasPressedThisFrame);

                    MarkDesktopInput(true);
                    return;
                }
            }

            if (keyboard.spaceKey.wasPressedThisFrame && !(search?.Field.isFocused ?? false))
            {
                InvokeDesktopNavigation(MenuAction.Green);
                return;
            }

            if (search is { } target && (target.Field.isFocused || target.HasQuery()))
            {
                if (keyboard.leftArrowKey.wasPressedThisFrame || keyboard.rightArrowKey.wasPressedThisFrame)
                {
                    if (!target.Field.isFocused)
                        _pendingSearchFocus = target.Field;
                    return;
                }
            }

            Key direction = Key.None;
            MenuAction action = MenuAction.Up;
            if (keyboard.upArrowKey.isPressed)
            {
                direction = Key.UpArrow;
                action = MenuAction.Up;
            }
            else if (keyboard.downArrowKey.isPressed)
            {
                direction = Key.DownArrow;
                action = MenuAction.Down;
            }
            else if (keyboard.leftArrowKey.isPressed)
            {
                direction = Key.LeftArrow;
                action = MenuAction.Left;
            }
            else if (keyboard.rightArrowKey.isPressed)
            {
                direction = Key.RightArrow;
                action = MenuAction.Right;
            }

            if (direction == Key.None)
            {
                _heldKeyboardDirection = Key.None;
                return;
            }

            bool repeated = _heldKeyboardDirection == direction;
            if (repeated && Time.unscaledTime < _nextKeyboardRepeat)
                return;

            _nextKeyboardRepeat = Time.unscaledTime +
                (repeated ? KEYBOARD_REPEAT_TIME : KEYBOARD_REPEAT_DELAY);
            _heldKeyboardDirection = direction;
            InvokeDesktopNavigation(action, repeated);
        }

        private void InvokeDesktopNavigation(MenuAction action, bool isRepeat = false)
        {
            if (ShouldBlockInputs() || _schemeStack.Count == 0)
                return;

            MarkDesktopInput(true);
            var context = new NavigationContext(action, null, isRepeat);
            InvokeNavigationEvent(context);
        }

        private void OnTextInput(char character)
        {
            if (char.IsControl(character) || IsSpuriousMetaText(character) ||
                DesktopKeyboardShortcuts.IsCapturing || !Application.isFocused || ShouldBlockInputs() || KeyboardCaptureActive() ||
                GlobalVariables.Instance == null || GlobalVariables.Instance.CurrentScene != SceneIndex.Menu)
                return;

            var keyboard = Keyboard.current;
            bool altGr = keyboard != null && keyboard.rightAltKey.isPressed &&
                !keyboard.leftAltKey.isPressed;
            if (keyboard == null ||
                (!altGr && (keyboard.ctrlKey.isPressed || keyboard.altKey.isPressed)) ||
                keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed)
                return;

            if (EditingOtherTextField())
                return;

            MarkDesktopInput(true);
            var target = ActiveSearchTarget();
            if (target is not { } search || search.Field.isFocused ||
                (character == ' ' && !search.HasQuery()))
                return;

            // Defer the first character until the field is selected and activated.
            if (_pendingSearchFocus != search.Field || _selectSearchText)
                _pendingSearchText = string.Empty;
            _pendingSearchFocus = search.Field;
            _pendingSearchText += character;
            _selectSearchText = false;
        }

        private void LateUpdate()
        {
            var field = _pendingSearchFocus;
            if (field == null)
                return;

            bool selectAll = _selectSearchText;
            string pendingText = _pendingSearchText;
            _pendingSearchFocus = null;
            _pendingSearchText = string.Empty;
            _selectSearchText = false;
            if (!field.gameObject.activeInHierarchy)
                return;

            field.Select();
            field.ActivateInputField();
            if (selectAll)
            {
                field.selectionStringAnchorPosition = 0;
                field.selectionStringFocusPosition = field.text.Length;
            }
            else
            {
                field.MoveTextEnd(false);
                if (pendingText.Length > 0)
                    field.text += pendingText;
                field.MoveTextEnd(false);
            }
        }

        private void ProcessInput(YargPlayer player, ref GameInput input)
        {
            if (ShouldBlockInputs()) return;
            if (input.Button)
                MarkDesktopInput(false);

            var action = (MenuAction) input.Action;

            // Swap up and down for lefty flip
            if (player?.Profile.LeftyFlip == true)
            {
                action = action switch
                {
                    MenuAction.Up    => MenuAction.Down,
                    MenuAction.Down  => MenuAction.Up,
                    MenuAction.Left  => MenuAction.Right,
                    MenuAction.Right => MenuAction.Left,
                    _                => action
                };
            }

            var context = new NavigationContext(action, player);

            if (input.Button)
            {
                StartNavigationHold(context);
            }
            else
            {
                EndNavigationHold(context);
            }
        }

        private void StartNavigationHold(NavigationContext context)
        {
            // Skip if the input is already being tracked as a hold
            if (_holdInputs.Any(i => i.Context.IsSameAs(context)))
            {
                return;
            }

            // Skip if the input is already being tracked as a repeat
            if (_repeatInputs.Any(i => i.Context.IsSameAs(context)))
            {
                return;
            }

            if (_schemeStack.Count > 0 &&
                _schemeStack.Peek().TryGetHoldSeconds(context.Action, out var holdSeconds))
            {
                var tracker = new HoldTracker(holdSeconds);
                var navHold = new NavigationHold(context, tracker);

                var ctx = context;
                tracker.OnClick += () => InvokeNavigationEvent(ctx);
                tracker.OnHoldComplete += () => InvokeHoldEvent(ctx);

                tracker.StartHolding();
                _holdInputs.Add(navHold);
                return;
            }

            InvokeNavigationEvent(context);

            if (RepeatActions.Contains(context.Action))
            {
                _repeatInputs.Add(new RepeatContext(context));
            }
        }

        private void EndNavigationHold(NavigationContext context)
        {
            for (int i = _holdInputs.Count - 1; i >= 0; i--)
            {
                if (!_holdInputs[i].Context.IsSameAs(context))
                {
                    continue;
                }

                _holdInputs[i].Tracker.StopHolding();
                _holdInputs[i].Tracker.ClearEvents();
                _holdInputs.RemoveAt(i);
            }

            // Remove matching repeat inputs
            for (int i = _repeatInputs.Count - 1; i >= 0; i--)
            {
                if (_repeatInputs[i].Context.IsSameAs(context))
                {
                    _repeatInputs.RemoveAt(i);
                }
            }

            InvokeHoldOffEvent(context);
        }

        public float GetHoldProgress(MenuAction action)
        {
            float progress = -1f;
            foreach (var hold in _holdInputs)
            {
                if (hold.Context.Action == action)
                {
                    progress = Mathf.Max(progress, hold.Tracker.HoldProgress);
                }
            }
            return progress;
        }

        private void InvokeNavigationEvent(NavigationContext ctx)
        {
            if (ShouldBlockInputs())
            {
                return;
            }

            NavigationEvent?.Invoke(ctx);

            if (_schemeStack.Count > 0)
            {
                _schemeStack.Peek().InvokeFuncs(ctx);
            }
        }

        private void InvokeHoldOffEvent(NavigationContext ctx)
        {
            if (ShouldBlockInputs())
            {
                return;
            }

            if (_schemeStack.Count > 0)
            {
                _schemeStack.Peek().InvokeHoldOffFuncs(ctx);
            }
        }

        private void InvokeHoldEvent(NavigationContext ctx)
        {
            if (ShouldBlockInputs())
            {
                return;
            }

            if (_schemeStack.Count > 0)
            {
                _schemeStack.Peek().InvokeHoldFuncs(ctx);
            }
        }

        public void PushScheme(NavigationScheme scheme)
        {
            _schemeStack.Push(scheme);
            UpdateHelpBar().Forget();
        }

        public void PopScheme()
        {
            var scheme = _schemeStack.Pop();
            scheme.PopCallback?.Invoke();
            UpdateHelpBar().Forget();
        }

        public void PopAllSchemes()
        {
            // Pop all one by one so we can call each callback (instead of clearing)
            while (_schemeStack.Count >= 1)
            {
                var scheme = _schemeStack.Pop();
                scheme.PopCallback?.Invoke();
            }

            UpdateHelpBar().Forget();
        }

        private async UniTask UpdateHelpBar()
        {
            // Wait one frame to update, in case another one gets pushed.
            // This prevents the music player from resetting across schemes.
            await UniTask.WaitForEndOfFrame(this);

            if (_schemeStack.Count <= 0)
            {
                HelpBar.Instance.Reset();
            }
            else
            {
                HelpBar.Instance.SetInfoFromScheme(_schemeStack.Peek());
            }
        }

        private bool ShouldBlockInputs()
        {
            return DisableMenuInputs || LoadingScreen.IsActive;
        }
    }
}
