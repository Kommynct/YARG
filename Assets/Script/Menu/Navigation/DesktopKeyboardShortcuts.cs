using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using YARG.Settings;

namespace YARG.Menu.Navigation
{
    public enum DesktopShortcutAction
    {
        OpenSortMenu,
        OpenFilters,
        PlayShow,
        AddToSetlist,
        StartSetlist,
        OpenMoreOptions,
        FocusSearch,
        PreviousSection,
        NextSection
    }

    public static class DesktopKeyboardShortcuts
    {
        [Flags]
        private enum Modifiers
        {
            None = 0,
            Shift = 1,
            Ctrl = 2,
            Alt = 4,
            Meta = 8
        }

        private readonly struct Chord : IEquatable<Chord>
        {
            public readonly Key MainKey;
            public readonly Modifiers Mods;

            public Chord(Key key, Modifiers mods)
            {
                MainKey = key;
                Mods = mods;
            }

            public bool Equals(Chord other) => MainKey == other.MainKey && Mods == other.Mods;
            public override bool Equals(object obj) => obj is Chord other && Equals(other);
            public override int GetHashCode() => ((int)MainKey << 4) ^ (int)Mods;

            public override string ToString()
            {
                if (MainKey == Key.None) return string.Empty;
                string result = string.Empty;
                if ((Mods & Modifiers.Ctrl) != 0) result += "Ctrl+";
                if ((Mods & Modifiers.Alt) != 0) result += "Alt+";
                if ((Mods & Modifiers.Shift) != 0) result += "Shift+";
                if ((Mods & Modifiers.Meta) != 0) result += "Super+";
                return result + MainKey;
            }
        }

        public readonly struct Entry
        {
            public readonly DesktopShortcutAction Action;
            public readonly string Label;
            public readonly string Default;

            public Entry(DesktopShortcutAction action, string label, string @default)
            {
                Action = action;
                Label = label;
                Default = @default;
            }
        }

        public static readonly Entry[] Entries =
        {
            new(DesktopShortcutAction.FocusSearch, "Focus search", "Ctrl+F"),
            new(DesktopShortcutAction.OpenSortMenu, "Sort menu", "Alt+S"),
            new(DesktopShortcutAction.OpenFilters, "Filters", "Alt+F"),
            new(DesktopShortcutAction.PlayShow, "Play a show", "Alt+P"),
            new(DesktopShortcutAction.OpenMoreOptions, "More options", "Alt+M"),
            new(DesktopShortcutAction.AddToSetlist, "Add to setlist", "Alt+A"),
            new(DesktopShortcutAction.StartSetlist, "Start setlist", "Ctrl+Enter"),
            new(DesktopShortcutAction.PreviousSection, "Previous section", "Alt+UpArrow"),
            new(DesktopShortcutAction.NextSection, "Next section", "Alt+DownArrow")
        };

        public static int Revision { get; private set; }

        private static SettingsManager.SettingContainer _loadedSettings;
        private static readonly Chord[] Resolved = new Chord[Entries.Length];

        private static DesktopShortcutAction? _capturing;
        public static bool IsCapturing => _capturing.HasValue;
        private static int _captureStartedFrame;
        private static Key _captureModifier = Key.None;
        private static bool _captureModifierUsed;
        private static Action<string> _captureMessage;
        private static Action _captureFinished;

        private static Key _heldModifier = Key.None;
        private static bool _heldModifierUsed;

        private static bool IsModifier(Key key) => key is
            Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or Key.LeftMeta or Key.RightMeta;

        private static bool IsAllowed(Chord chord, DesktopShortcutAction action, out string error)
        {
            error = null;
            if (chord.MainKey == Key.None)
            {
                error = "Choose a key.";
                return false;
            }

            if (IsModifier(chord.MainKey))
            {
                if (chord.Mods == Modifiers.None)
                    return true;

                error = "Press a standalone modifier or modifier plus a different key.";
                return false;
            }

            if (chord.MainKey is Key.Escape or Key.Tab or Key.Backspace or Key.Delete)
            {
                error = "Escape, Tab, Backspace and Delete remain reserved.";
                return false;
            }

            if ((chord.Mods & (Modifiers.Ctrl | Modifiers.Alt | Modifiers.Meta)) == 0 &&
                chord.MainKey is not (Key.Enter or Key.NumpadEnter or
                    (>= Key.F1 and <= Key.F12)))
            {
                error = "Plain letters and other typing keys are reserved. Use Ctrl, Alt or Super.";
                return false;
            }

            if ((chord.Mods & Modifiers.Ctrl) != 0 &&
                chord.MainKey is (Key.A or Key.C or Key.V or Key.X or Key.Z or Key.Y))
            {
                error = "Standard text editing shortcuts are reserved.";
                return false;
            }

            if (chord.MainKey == Key.F && chord.Mods == Modifiers.Ctrl &&
                action != DesktopShortcutAction.FocusSearch)
            {
                error = "Ctrl+F is reserved for focusing search.";
                return false;
            }

            return true;
        }

        private static bool TryParse(string value, out Chord chord)
        {
            chord = default;
            if (string.IsNullOrWhiteSpace(value)) return false;

            var parts = value.Split('+');
            Modifiers modifiers = Modifiers.None;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                Modifiers modifier = parts[i] switch
                {
                    "Ctrl" => Modifiers.Ctrl,
                    "Alt" => Modifiers.Alt,
                    "Shift" => Modifiers.Shift,
                    "Super" => Modifiers.Meta,
                    _ => Modifiers.None
                };
                if (modifier == Modifiers.None || (modifiers & modifier) != 0)
                    return false;
                modifiers |= modifier;
            }

            if (!Enum.TryParse(parts[^1], out Key key) || key == Key.None)
                return false;

            chord = new Chord(key, modifiers);
            return true;
        }

        private static void Load()
        {
            var settings = SettingsManager.Settings;
            if (ReferenceEquals(settings, _loadedSettings)) return;
            _loadedSettings = settings;
            Revision++;

            for (int i = 0; i < Entries.Length; i++)
            {
                var entry = Entries[i];
                string value = null;
                settings?.KeyboardMenuShortcuts?.TryGetValue(entry.Action.ToString(), out value);
                if (value == null) value = entry.Default;

                if (TryParse(value, out var parsed) && IsAllowed(parsed, entry.Action, out _))
                    Resolved[i] = parsed;
                else
                    Resolved[i] = default;
            }
        }

        public static string GetDisplay(DesktopShortcutAction action)
        {
            Load();
            for (int i = 0; i < Entries.Length; i++)
                if (Entries[i].Action == action)
                    return Resolved[i].MainKey == Key.None ? "Unbound" : Resolved[i].ToString();
            return "Unbound";
        }

        public static void Reset()
        {
            CancelCapture();
            if (SettingsManager.Settings == null) return;
            SettingsManager.Settings.KeyboardMenuShortcuts = new Dictionary<string, string>();
            _loadedSettings = null;
            Load();
            SettingsManager.SaveSettings();
        }

        private static bool Assign(DesktopShortcutAction action, Chord chord, out string error)
        {
            if (chord.MainKey != Key.None && !IsAllowed(chord, action, out error))
                return false;

            Load();
            for (int i = 0; i < Entries.Length; i++)
            {
                if (Entries[i].Action != action && chord.MainKey != Key.None &&
                    Resolved[i].Equals(chord))
                {
                    error = "Already assigned to " + Entries[i].Label + ".";
                    return false;
                }
            }

            var settings = SettingsManager.Settings;
            if (settings == null)
            {
                error = "Settings are not initialized.";
                return false;
            }

            settings.KeyboardMenuShortcuts ??= new Dictionary<string, string>();
            settings.KeyboardMenuShortcuts[action.ToString()] = chord.ToString();
            for (int i = 0; i < Entries.Length; i++)
                if (Entries[i].Action == action)
                    Resolved[i] = chord;

            Revision++;
            SettingsManager.SaveSettings();
            error = null;
            return true;
        }

        public static void CancelCapture()
        {
            if (IsCapturing)
                EndCapture();
        }

        public static void BeginCapture(DesktopShortcutAction action, Action<string> message,
            Action finished)
        {
            CancelCapture();
            _capturing = action;
            _captureStartedFrame = Time.frameCount;
            _captureModifier = Key.None;
            _captureModifierUsed = false;
            _captureMessage = message;
            _captureFinished = finished;
            _captureMessage?.Invoke("Press a shortcut. Escape cancels; Backspace clears.");
        }

        private static void EndCapture()
        {
            var finished = _captureFinished;
            _capturing = null;
            _captureMessage = null;
            _captureFinished = null;
            _captureModifier = Key.None;
            _captureModifierUsed = false;
            finished?.Invoke();
        }

        private static Modifiers CurrentModifiers(Keyboard keyboard)
        {
            Modifiers mods = Modifiers.None;
            if (keyboard.shiftKey.isPressed) mods |= Modifiers.Shift;
            if (keyboard.ctrlKey.isPressed) mods |= Modifiers.Ctrl;
            if (keyboard.altKey.isPressed) mods |= Modifiers.Alt;
            if (keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed)
                mods |= Modifiers.Meta;
            return mods;
        }

        public static bool ProcessCapture(Keyboard keyboard)
        {
            if (_capturing is not { } action) return false;
            if (keyboard == null || Time.frameCount == _captureStartedFrame) return true;

            if (keyboard.escapeKey.wasPressedThisFrame)
            {
                EndCapture();
                return true;
            }

            foreach (var control in keyboard.allKeys)
            {
                if (!control.wasPressedThisFrame) continue;
                var key = control.keyCode;
                if (IsModifier(key))
                {
                    if (_captureModifier != Key.None)
                        _captureModifierUsed = true;
                    _captureModifier = key;
                    continue;
                }

                _captureModifierUsed = true;
                var mods = CurrentModifiers(keyboard);
                var chord = key == Key.Backspace && mods == Modifiers.None
                    ? default
                    : new Chord(key, mods);
                if (Assign(action, chord, out string error))
                {
                    EndCapture();
                    return true;
                }

                _captureMessage?.Invoke(error + " Press another shortcut.");
            }

            if (_captureModifier != Key.None &&
                keyboard[_captureModifier].wasReleasedThisFrame)
            {
                if (!_captureModifierUsed &&
                    Assign(action, new Chord(_captureModifier, Modifiers.None), out string error))
                {
                    EndCapture();
                    return true;
                }
                _captureModifier = Key.None;
                _captureModifierUsed = false;
            }

            return true;
        }

        private static bool IsTextEditingShortcut(Chord chord)
        {
            if ((chord.Mods & Modifiers.Ctrl) == 0) return false;
            return chord.MainKey is Key.A or Key.C or Key.V or Key.X or Key.Z or Key.Y
                or Key.LeftArrow or Key.RightArrow or Key.Home or Key.End;
        }

        public static bool ProcessShortcuts(Keyboard keyboard, bool hasSearchQuery,
            bool searchFocused, bool searchAvailable, Func<DesktopShortcutAction, bool> invoke)
        {
            Load();
            if (keyboard == null) return false;

            // Right Alt is often AltGr, a text-entry modifier on non-US layouts.
            bool enteringAltGrText = searchAvailable && keyboard.rightAltKey.isPressed;
            Modifiers mods = CurrentModifiers(keyboard);

            foreach (var control in keyboard.allKeys)
            {
                if (!control.wasPressedThisFrame) continue;
                var key = control.keyCode;
                if (IsModifier(key))
                {
                    if (_heldModifier != Key.None) _heldModifierUsed = true;
                    _heldModifier = key;
                    continue;
                }

                _heldModifierUsed = true;
                if (enteringAltGrText)
                    continue;

                for (int i = 0; i < Entries.Length; i++)
                {
                    var chord = Resolved[i];
                    if (chord.MainKey != key || chord.Mods != mods ||
                        (hasSearchQuery && chord.Mods == Modifiers.None &&
                            key is (Key.Enter or Key.NumpadEnter)) ||
                        (searchFocused && IsTextEditingShortcut(chord)))
                        continue;

                    if (invoke(Entries[i].Action)) return true;
                }
            }

            if (_heldModifier != Key.None &&
                keyboard[_heldModifier].wasReleasedThisFrame)
            {
                var key = _heldModifier;
                bool unused = !_heldModifierUsed;
                _heldModifier = Key.None;
                _heldModifierUsed = false;

                if (unused && !hasSearchQuery)
                {
                    for (int i = 0; i < Entries.Length; i++)
                    {
                        var chord = Resolved[i];
                        if (chord.MainKey == key && chord.Mods == Modifiers.None &&
                            invoke(Entries[i].Action))
                            return true;
                    }
                }
            }

            return false;
        }
    }
}
