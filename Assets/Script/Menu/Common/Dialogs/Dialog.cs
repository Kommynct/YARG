// pattern: Imperative Shell

using System;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using YARG.Core.Input;
using YARG.Helpers.Extensions;
using YARG.Localization;
using YARG.Menu.Data;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;

namespace YARG.Menu.Dialogs
{
    public abstract class Dialog : MonoBehaviour
    {
        [SerializeField]
        private Transform _dialogButtonContainer;
        [SerializeField]
        private NavigationGroup _navigationGroup;
        [SerializeField]
        private ColoredButton _dialogButtonPrefab;

        [field: Space]
        [field: SerializeField]
        public TextMeshProUGUI Title { get; private set; }

        public Action BackAction { get; set; }

        protected NavigationGroup NavigationGroup => _navigationGroup;
        protected Transform DialogButtonContainer => _dialogButtonContainer;

        private NavigationScheme _ownedScheme;

        private void OnEnable()
        {
            // The dialog owns this scheme and must register it before input can
            // reach the underlying menu.
            _ownedScheme = GetNavigationScheme();
            Navigator.Instance.PushSchemeImmediate(_ownedScheme);
            OnOpen();
        }

        protected virtual NavigationScheme GetNavigationScheme()
        {
            return new NavigationScheme(new()
            {
                new NavigationScheme.Entry(MenuAction.Up, "Menu.Common.Up",
                    ctx => NavigationGroup.SelectPrevious(ctx.IsRepeat)),
                new NavigationScheme.Entry(MenuAction.Down, "Menu.Common.Down",
                    ctx => NavigationGroup.SelectNext(ctx.IsRepeat)),
                new NavigationScheme.Entry(MenuAction.Green, "Menu.Common.Confirm",
                    () => NavigationGroup.ConfirmSelection()),
                new NavigationScheme.Entry(MenuAction.Red, "Menu.Common.Back", () => (BackAction ?? Cancel)()),
            }, null);
        }

        private void OnDisable()
        {
            // A dropdown can still be above us until TMP destroys its list.
            var scheme = _ownedScheme;
            _ownedScheme = null;
            if (scheme != null && Navigator.Instance != null)
                Navigator.Instance.RemoveScheme(scheme);
        }

        public virtual void Initialize()
        {

        }

        public ColoredButton AddDialogButton(string localizeKey, UnityAction action)
        {
            var button = Instantiate(_dialogButtonPrefab, _dialogButtonContainer);

            // Add the navigatable button, and select it
            var nav = button.GetComponentInChildren<NavigatableUnityButton>();
            if (nav != null)
            {
                _navigationGroup.AddNavigatable(nav);
            }

            button.Text.text = Localize.Key(localizeKey);
            button.OnClick.AddListener(action);

            return button;
        }

        public virtual ColoredButton AddDialogButton(string localizeKey, Color backgroundColor, UnityAction action)
        {
            var button = AddDialogButton(localizeKey, action);

            button.SetBackgroundAndTextColor(backgroundColor);

            return button;
        }

        public virtual void ClearDialog()
        {
            BackAction = null;
            Title.text = null;
            Title.color = MenuData.Colors.BrightText;

            ClearButtons();
        }

        public void ClearButtons()
        {
            _dialogButtonContainer.DestroyChildren();
            _navigationGroup.ClearNavigatables();
        }

        // Call after populating a dynamic prompt. The final action is the
        // safe default (Cancel, Later or Close), even on a fresh dialog.
        internal void FocusDismiss(Action dismiss = null)
        {
            BackAction = dismiss ?? (() => Persistent.DialogManager.Instance.TryClearDialog(this));
            NavigationGroup.SelectLast(SelectionOrigin.Navigation);
        }

        public virtual void Submit()
        {
        }

        protected virtual void Cancel()
        {
            DialogManager.Instance.ClearDialog();
        }

        public void Close()
        {
            OnBeforeClose();
            gameObject.SetActive(false);
        }

        protected virtual void OnBeforeClose()
        {
        }

        protected virtual void OnOpen()
        {
        }

        public virtual bool AllowsJoining => false;

        public bool IsOpen => this != null && gameObject.activeSelf;

        public UniTask WaitUntilClosed()
        {
            return UniTask.WaitUntil(() => !IsOpen);
        }
    }
}
