using System.Collections.Generic;
using TMPro;
using UnityEngine;
using YARG.Core.Extensions;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Helpers.Extensions;
using YARG.Menu.Data;
using YARG.Menu.Navigation;
using YARG.Menu.MusicLibrary;
using YARG.Menu.Filters;
using YARG.Menu.Settings;

namespace YARG.Menu.Persistent
{
    [DefaultExecutionOrder(-25)]
    public class HelpBar : MonoSingleton<HelpBar>
    {
        [SerializeField]
        private Transform _buttonContainer;

        [Space]
        [SerializeField]
        private GameObject _buttonPrefab;

        [field: SerializeField]
        public MusicPlayer MusicPlayer { get; private set; }

        private readonly List<HelpBarButton> _buttons = new();

        private MusicLibraryMenu _shortcutLibrary;
        private NavigationScheme _activeScheme;
        private bool _showingLibraryShortcuts;
        private int _lastShortcutMask;
        private int _lastShortcutVersion;
        private int _lastShortcutCapacity;

        public bool DesktopKeyboardMode { get; private set; }

        public void SetMusicLibraryShortcutOwner(MusicLibraryMenu library)
        {
            _shortcutLibrary = library;
            RefreshCurrentScheme();
        }

        public void ClearMusicLibraryShortcutOwner(MusicLibraryMenu library)
        {
            if (_shortcutLibrary != library) return;
            _shortcutLibrary = null;
            RefreshCurrentScheme();
        }

        private void RefreshCurrentScheme()
        {
            if (_activeScheme != null)
                SetInfoFromScheme(_activeScheme);
        }

        private bool ShouldShowLibraryShortcuts()
        {
            return DesktopKeyboardMode && _activeScheme != null && !_activeScheme.SuppressHelpBar &&
                _shortcutLibrary != null && _shortcutLibrary.isActiveAndEnabled &&
                !_shortcutLibrary.HasDesktopSearchOverlay && _shortcutLibrary.DesktopShortcutHintMask != 0 &&
                SettingsMenu.Instance is not { isActiveAndEnabled: true } &&
                FiltersMenu.Instance is not { isActiveAndEnabled: true } &&
                DialogManager.Instance is not { IsDialogShowing: true };
        }

        private int ShortcutCapacity()
        {
            float width = ((RectTransform)transform).rect.width;
            float reserved = MusicPlayer.gameObject.activeSelf
                ? ((RectTransform)MusicPlayer.transform).rect.width
                : 0f;
            return Mathf.Clamp(Mathf.FloorToInt((width - reserved - 110f) / 155f),
                2, Mathf.Min(9, _buttons.Count));
        }

        private static string ShortcutLabel(DesktopShortcutAction action)
        {
            return action switch
            {
                DesktopShortcutAction.FocusSearch => "Search",
                DesktopShortcutAction.OpenSortMenu => "Sort",
                DesktopShortcutAction.OpenFilters => "Filters",
                DesktopShortcutAction.PlayShow => "Play show",
                DesktopShortcutAction.AddToSetlist => "Add to set",
                DesktopShortcutAction.StartSetlist => "Start set",
                DesktopShortcutAction.OpenMoreOptions => "More",
                DesktopShortcutAction.PreviousSection => "Prev section",
                DesktopShortcutAction.NextSection => "Next section",
                _ => string.Empty
            };
        }

        private void RenderLibraryShortcuts()
        {
            ResetHelpBar();
            int mask = _shortcutLibrary.DesktopShortcutHintMask;
            int capacity = ShortcutCapacity();
            int count = 0;
            foreach (var shortcut in DesktopKeyboardShortcuts.Entries)
            {
                if ((mask & (1 << (int)shortcut.Action)) == 0)
                    continue;

                string binding = DesktopKeyboardShortcuts.GetDisplay(shortcut.Action);
                if (binding == "Unbound")
                    continue;

                var button = _buttons[count++];
                button.gameObject.SetActive(true);
                button.SetShortcutHint(ShortcutLabel(shortcut.Action), binding);
                if (count >= capacity)
                    break;
            }

            _showingLibraryShortcuts = true;
            _lastShortcutMask = mask;
            _lastShortcutCapacity = capacity;
            _lastShortcutVersion = DesktopKeyboardShortcuts.Revision;
            gameObject.SetActive(true);
        }

        public void SetDesktopKeyboardMode(bool enabled)
        {
            if (DesktopKeyboardMode == enabled) return;

            DesktopKeyboardMode = enabled;
            if (_shortcutLibrary != null && _activeScheme != null)
            {
                RefreshCurrentScheme();
                return;
            }

            foreach (var button in _buttons)
                if (button.gameObject.activeSelf)
                    button.SetDesktopHint(enabled);
        }

        protected override void SingletonAwake()
        {
            // Cache help bar buttons
            foreach (var _ in EnumExtensions<MenuAction>.Values)
            {
                var buttonObj = Instantiate(_buttonPrefab, _buttonContainer);
                var button = buttonObj.GetComponent<HelpBarButton>();
                _buttons.Add(button);
            }
        }

        protected override void SingletonDestroy()
        {
            _shortcutLibrary = null;
            _activeScheme = null;
            _buttonContainer.DestroyChildren();
            _buttons.Clear();
        }

        private void ResetHelpBar()
        {
            foreach (var button in _buttons)
            {
                button.gameObject.SetActive(false);
            }
        }

        public void Reset()
        {
            _activeScheme = null;
            _showingLibraryShortcuts = false;
            ResetHelpBar();
            gameObject.SetActive(false);
        }

        public void SetInfoFromScheme(NavigationScheme scheme)
        {
            _activeScheme = scheme;

            // Show/hide music player
            if (GlobalVariables.Instance.CurrentScene == SceneIndex.Menu)
            {
                // Preserve music player state if value is not set
                if (scheme.AllowsMusicPlayer is {} allowed)
                    MusicPlayer.gameObject.SetActive(allowed);
            }
            else
            {
                MusicPlayer.gameObject.SetActive(false);
            }
            if (ShouldShowLibraryShortcuts())
            {
                RenderLibraryShortcuts();
                return;
            }

            _showingLibraryShortcuts = false;
            ResetHelpBar();

            if (scheme.SuppressHelpBar)
            {
                // We want the black bar, but no buttons
                gameObject.SetActive(true);
                return;
            }

            // Update buttons
            int buttonIndex = 0;
            // So we can coalesce left/right into one button
            bool hasLeft = false, hasRight = false;
            foreach (var entry in scheme.Entries)
            {
                if (buttonIndex >= _buttons.Count)
                {
                    YargLogger.LogWarning("Too many actions in navigation scheme! Some actions will be ignored and unavailable.");
                    break;
                }

                // Skip actions without icons
                if (!MenuData.NavigationIcons.HasIcon(entry.Action))
                {
                    continue;
                }

                // Coalesce left/right into one button
                if (entry.Action == MenuAction.Left)
                {
                    hasLeft = true;
                    continue;
                }

                if (entry.Action == MenuAction.Right)
                {
                    hasRight = true;
                    continue;
                }

                // Don't create a button for hidden actions
                if (entry.Hide)
                {
                    continue;
                }

                var button = _buttons[buttonIndex];
                button.gameObject.SetActive(true);
                button.SetInfoFromSchemeEntry(entry);

                buttonIndex++;
            }

            // If left or right exists, display the left/right button with the text of the first to appear
            // nb: this is done separately so that left/right is always the last button
            if (hasLeft || hasRight)
            {
                foreach (var entry in scheme.Entries)
                {
                    if (entry.Action == MenuAction.Left || entry.Action == MenuAction.Right)
                    {
                        var button = _buttons[buttonIndex];
                        button.gameObject.SetActive(true);
                        button.SetInfoFromSchemeEntry(entry, false);
                        break;
                    }
                }
            }

            gameObject.SetActive(true);
        }

        private void Update()
        {
            if (_activeScheme == null || _shortcutLibrary == null)
                return;

            bool shouldShow = ShouldShowLibraryShortcuts();
            if (shouldShow != _showingLibraryShortcuts ||
                (shouldShow && (_lastShortcutMask != _shortcutLibrary.DesktopShortcutHintMask ||
                    _lastShortcutVersion != DesktopKeyboardShortcuts.Revision ||
                    _lastShortcutCapacity != ShortcutCapacity())))
            {
                RefreshCurrentScheme();
            }
        }
    }
}