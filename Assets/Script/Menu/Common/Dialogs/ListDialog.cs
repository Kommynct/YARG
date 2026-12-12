using System.Linq;
using UnityEngine;
using UnityEngine.Events;
using YARG.Helpers.Extensions;
using YARG.Menu.Navigation;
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

            var navigatable = button.GetComponentInChildren<NavigatableUnityButton>();
            NavigationGroup.InsertNavigatable(GetListEndIndex(), navigatable);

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

        private int GetListEndIndex()
        {
            int index = 0;
            foreach (var navigatable in NavigationGroup.Navigatables)
            {
                if (navigatable.transform.IsChildOf(DialogButtonContainer))
                {
                    break;
                }

                index++;
            }

            return index;
        }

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
