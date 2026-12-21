using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Helpers.Extensions;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;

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

        public ColoredButton AddNavigatableListButton(string text, UnityAction handler) =>
            AddListButton(text, handler, false);

        private ScrollRect _listScroll;
        private RectTransform _follow;
        private float _velocity;

        public int ListIndex => NavigationGroup.SelectedIndex ?? 0;

        public void SelectFirstListButton(int index = 0)
        {
            if (NavigationGroup.Count == 0) return;
            _listScroll = _listContainer.GetComponentInParent<ScrollRect>();
            NavigationGroup.SelectionChanged -= FollowSelection;
            NavigationGroup.SelectionChanged += FollowSelection;
            NavigationGroup.SelectAt(Mathf.Clamp(index, 0, NavigationGroup.Count - 1), SelectionOrigin.Navigation);
            FollowSelection(NavigationGroup.SelectedBehaviour, SelectionOrigin.Navigation);
        }

        // The dialog owns the navigation group, but its nested scroll view owns
        // the viewport. Follow only controller moves and leave mouse scrolling alone.
        private void FollowSelection(NavigatableBehaviour row, SelectionOrigin origin)
        {
            _follow = origin == SelectionOrigin.Navigation && row != null &&
                row.transform.IsChildOf(_listContainer) ? row.transform as RectTransform : null;
            if (_follow == null || _listScroll == null) return;
            _listScroll.StopMovement();
            Canvas.ForceUpdateCanvases();
        }

        private void LateUpdate()
        {
            if (_follow == null || _listScroll == null) return;
            var viewport = _listScroll.viewport ?? (RectTransform) _listScroll.transform;
            var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(viewport, _follow);
            float delta = Mathf.Max(0, viewport.rect.yMin - bounds.min.y) -
                Mathf.Max(0, bounds.max.y - viewport.rect.yMax);
            var content = _listScroll.content;
            var position = content.anchoredPosition;
            float target = Mathf.Clamp(position.y + delta, 0, Mathf.Max(0, content.rect.height - viewport.rect.height));
            if (Mathf.Abs(target - position.y) < 0.5f)
            {
                position.y = target;
                _follow = null;
                _velocity = 0;
            }
            else
            {
                position.y = Mathf.SmoothDamp(position.y, target, ref _velocity, 0.065f,
                    Mathf.Infinity, Time.unscaledDeltaTime);
            }
            content.anchoredPosition = position;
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
            NavigationGroup.SelectionChanged -= FollowSelection;
            _follow = null;
            _velocity = 0;
            base.ClearDialog();

            ClearList();
        }
    }
}
