using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using YARG.Menu.Navigation;
using YARG.Menu.Settings;

namespace YARG.Settings.Metadata
{
    public sealed class DesktopShortcutsTab : Tab
    {
        private static GameObject _buttonPrefab;
        private static GameObject _textPrefab;

        public DesktopShortcutsTab() : base("KeyboardShortcuts", "Engine")
        {
        }

        public override void OnTabExit()
        {
            DesktopKeyboardShortcuts.CancelCapture();
        }

        public override void BuildSettingTab(Transform container, NavigationGroup navGroup)
        {
            _buttonPrefab ??= Addressables.LoadAssetAsync<GameObject>("SettingTab/Button")
                .WaitForCompletion();
            _textPrefab ??= Addressables.LoadAssetAsync<GameObject>("SettingTab/Text")
                .WaitForCompletion();

            var heading = Object.Instantiate(_textPrefab, container);
            heading.GetComponentInChildren<TextMeshProUGUI>().text =
                "Desktop keyboard shortcuts. Plain letters and digits are reserved for search. " +
                "Choose an action to rebind; Escape cancels, Backspace unbinds. " +
                "Standalone modifiers and Enter work only with an empty search query.";

            foreach (var entry in DesktopKeyboardShortcuts.Entries)
            {
                var row = Object.Instantiate(_buttonPrefab, container);
                var button = row.GetComponent<SettingsButton>();
                string display = entry.Label + "  —  " + DesktopKeyboardShortcuts.GetDisplay(entry.Action);
                TextMeshProUGUI buttonText = null;

                button.SetCustomButtons(new[]
                {
                    new SettingsButton.CustomButton(display, () =>
                    {
                        DesktopKeyboardShortcuts.BeginCapture(entry.Action,
                            message =>
                            {
                                if (buttonText != null)
                                    buttonText.text = message;
                            },
                            () =>
                            {
                                if (SettingsMenu.Instance != null &&
                                    SettingsMenu.Instance.isActiveAndEnabled)
                                    SettingsMenu.Instance.RefreshAndKeepPosition();
                            });
                    })
                });

                foreach (var text in row.GetComponentsInChildren<TextMeshProUGUI>())
                {
                    if (text.text == display)
                    {
                        buttonText = text;
                        break;
                    }
                }

                navGroup.AddNavigatable(button);
            }

            var resetRow = Object.Instantiate(_buttonPrefab, container);
            var resetButton = resetRow.GetComponent<SettingsButton>();
            resetButton.SetCustomButtons(new[]
            {
                new SettingsButton.CustomButton("Restore default keyboard shortcuts", () =>
                {
                    DesktopKeyboardShortcuts.Reset();
                    SettingsMenu.Instance.RefreshAndKeepPosition();
                })
            });
            navGroup.AddNavigatable(resetButton);
        }
    }
}
