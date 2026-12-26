using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Helpers.Extensions;
using YARG.Menu.Navigation;

namespace YARG.Menu.DifficultySelect
{
    public class DifficultyItem : MonoBehaviour
    {
        [SerializeField]
        private TextMeshProUGUI _header;
        [SerializeField]
        private TextMeshProUGUI _body;

        [SerializeField]
        private Image _selectionFill;
        [SerializeField]
        private CanvasGroup _canvasGroup;

        [field: SerializeField]
        public NavigatableButton Button { get; private set; }

        public void Initialize(string header, string body, UnityAction action)
        {
            _header.gameObject.SetActive(true);
            _header.text = header;

            _body.text = body;
            Button.SetOnClickEvent(action);
        }

        public void Initialize(string body, UnityAction action)
        {
            _header.gameObject.SetActive(false);

            _body.text = body;
            Button.SetOnClickEvent(action);
        }

        // A trailing monochrome AI chip shares the native row's text and highlight.
        public void SetChartIndicator(string badge, string status = null, bool offer = false)
        {
            RectTransform Overlay(string name, float right, float width, float height)
            {
                var obj = new GameObject(name, typeof(RectTransform), typeof(LayoutElement));
                var rect = (RectTransform)obj.transform;
                rect.SetParent(transform, false);
                obj.GetComponent<LayoutElement>().ignoreLayout = true;
                rect.anchorMin = rect.anchorMax = new Vector2(1f, 0.5f);
                rect.pivot = new Vector2(1f, 0.5f);
                rect.anchoredPosition = new Vector2(-right, 0f);
                rect.sizeDelta = new Vector2(width, height);
                return rect;
            }

            TextMeshProUGUI Caption(RectTransform parent, string value, TextAlignmentOptions alignment)
            {
                var obj = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
                var rect = (RectTransform)obj.transform;
                rect.SetParent(parent, false);
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var text = obj.GetComponent<TextMeshProUGUI>();
                text.font = _body.font;
                text.fontSharedMaterial = _body.fontSharedMaterial;
                text.fontSize = 14f;
                text.fontStyle = FontStyles.Bold;
                text.alignment = alignment;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                text.raycastTarget = false;
                text.text = value;
                return text;
            }

            var chip = Overlay("Chart provenance", 13f, 34f, 23f);
            var background = chip.gameObject.AddComponent<Image>();
            background.raycastTarget = false;
            var icon = Caption(chip, badge, TextAlignmentOptions.Center);
            TextMeshProUGUI action = null;
            if (!string.IsNullOrEmpty(status))
                action = Caption(Overlay("Chart action", 54f, 90f, 26f), status, TextAlignmentOptions.Right);

            // Reserve matching space on both sides so names stay centered.
            var margin = _body.margin;
            float inset = status == null ? 52f : 148f;
            _body.margin = new Vector4(Mathf.Max(margin.x, inset), margin.y,
                Mathf.Max(margin.z, inset), margin.w);
            var normal = _body.color;
            void Apply(bool selected)
            {
                if (this == null || _body == null || icon == null || background == null) return;
                var ink = normal;
                ink.a *= selected ? 1f : 0.82f;
                icon.color = ink;
                if (action != null) action.color = ink;
                background.color = new Color(normal.r, normal.g, normal.b, selected ? 0.23f : 0.12f);
                if (offer)
                    _body.color = normal.WithAlpha(normal.a * (selected ? 1f : 0.67f));
            }
            Apply(Button.Selected);
            Button.SelectionStateChanged += (_, selected, _) => Apply(selected);
        }

        /// <summary>
        /// Tints the header/body text, using the selected accent while selected.
        /// Each text's own alpha is preserved.
        /// </summary>
        public void SetAccentColors(Color textColor, Color selectedTextColor)
        {
            ApplyAccent(Button.Selected);

            Button.SelectionStateChanged += (_, selected, _) => ApplyAccent(selected);

            void ApplyAccent(bool selected)
            {
                var color = selected ? selectedTextColor : textColor;
                _header.color = color.WithAlpha(_header.color.a);
                _body.color = color.WithAlpha(_body.color.a);
            }
        }

        /// <summary>
        /// Shows the item as a non-interactive menu title: header text only, no
        /// body, no action. Used so a sub-menu identifies itself.
        /// </summary>
        public void InitializeAsTitle(string header)
        {
            // A title never joins the navigation group, so nothing ever
            // deselects it once the pointer selects it. Keep the pointer away
            // from it entirely; the row is a label, not a button.
            Button.SelectOnHover = false;

            _header.gameObject.SetActive(true);
            _header.text = header;
            _body.gameObject.SetActive(false);
        }

        /// <summary>
        /// Shrinks the body text to the header's font size. Used by rows whose
        /// body lists several settings and would otherwise dominate the menu.
        /// </summary>
        public void UseSmallBodyText()
        {
            _body.fontSize = _header.fontSize;
        }

        /// <summary>
        /// Dims the item and disables interaction (used to show a fixed, non-editable choice).
        /// </summary>
        public void SetInteractable(bool interactable)
        {
            _canvasGroup.alpha = interactable ? 1f : 0.3f;
            _canvasGroup.interactable = interactable;
            _canvasGroup.blocksRaycasts = interactable;
        }

        /// <summary>
        /// Fills the entire button background with the given color while the item
        /// is selected, behind the selected text color. The colored variant's
        /// selection background carries no sprite — a sprite-less Image draws a
        /// plain full-rect quad — so the color alone paints an edge-to-edge
        /// ready/sit-out style fill, without a per-color sprite.
        /// </summary>
        public void SetSelectionFill(Color fillColor)
        {
            _selectionFill.color = fillColor;
        }
    }
}