using System.Linq;
using UnityEngine;
using UnityEngine.Events;
using YARG.Helpers.Extensions;
using YARG.Menu.Persistent;
using YARG.Menu.Navigation;

namespace YARG.Menu.Dialogs
{
    public class ListDialog : Dialog
    {
        [Space]
        [SerializeField]
        private Transform _listContainer;
        [SerializeField]
        private ColoredButton _listButtonPrefab;

        public ColoredButton AddListButton(string text, UnityAction handler = null, bool closeOnClick = true)
        {
            var button = AddListEntry(_listButtonPrefab);

            button.Text.text = text;
            if (closeOnClick)
            {
                if (handler != null)
                {
                    button.OnClick.AddListener(() =>
                    {
                        if (!IsOpen) return;
                        handler();
                        DialogManager.Instance.TryClearDialog(this);
                    });
                }
                else
                {
                    button.OnClick.AddListener(() => DialogManager.Instance.TryClearDialog(this));
                }
            }
            else if (handler != null)
            {
                button.OnClick.AddListener(() => { if (IsOpen) handler(); });
            }

            return button;
        }

        public ColoredButton AddNavigatableListButton(string text, UnityAction handler)
        {
            var button = AddListButton(text, handler, false);
            var nav = button.GetComponentInChildren<NavigatableBehaviour>(true);
            if (nav == null) nav = RuntimeNavigatable.Attach(button.gameObject, button.OnClick.Invoke);
            if (!NavigationGroup.Navigatables.Contains(nav)) NavigationGroup.AddNavigatable(nav);
            return button;
        }

        public void SelectFirstListButton() => NavigationGroup.SelectFirst();

        public T AddListEntry<T>(T prefab)
            where T : Object
        {
            return Instantiate(prefab, _listContainer);
        }

        public void ClearList()
        {
            _listContainer.DestroyChildren();
        }

        public override void ClearDialog()
        {
            base.ClearDialog();

            ClearList();
        }
    }
}
