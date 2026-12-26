using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using Nobi.UiRoundedCorners;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using YARG.Core;
using YARG.Core.Input;
using YARG.Helpers.Extensions;
using YARG.Menu.Navigation;
using YARG.RemoteLibrary;
using YARG.Song;

namespace YARG.Menu.MusicLibrary
{
    public class SongSearchingField : MonoBehaviour
    {
        private static string _localQuery = string.Empty;
        private string _remoteInput = string.Empty;
        private string _fullSearchQuery
        {
            get => RemoteMode ? _remoteInput : _localQuery;
            set
            {
                if (RemoteMode) _remoteInput = value;
                else _localQuery = value;
            }
        }

        private Action<bool> _updateSourceTabs;
        private static Sprite _libraryIcon, _playIcon;

        internal void InstallSourceTabs(Action switchSource)
        {
            if (_updateSourceTabs != null) return;

            // Both tabs stay in place when changing sources. Reserve their width in
            // canvas units so that the text mask also clips the caret and selection.
            const float localWidth = 96, musicWidth = 184;
            float radius = _searchField.TryGetComponent<ImageWithRoundedCorners>(out var corners)
                ? corners.radius : 0f;
            var viewport = _searchField.textViewport;
            viewport.offsetMax -= new Vector2(localWidth + musicWidth + 12, 0);
            var divider = Decoration("Divider", _searchField.transform, new Color32(211, 218, 225, 255));
            var line = divider.rectTransform;
            line.anchorMin = line.anchorMax = new Vector2(1, .5f);
            line.anchoredPosition = new Vector2(-localWidth - musicWidth, 0);
            line.sizeDelta = new Vector2(1, 26);

            AddTab("Local", false, localWidth, musicWidth, new Color32(24, 108, 158, 255));
            AddTab("YouTube Music", true, musicWidth, 0, new Color32(215, 32, 61, 255));
            _updateSourceTabs(RemoteMode);

            void AddTab(string title, bool remote, float width, float right, Color accent)
            {
                var background = Decoration(title, _searchField.transform, Color.white);
                background.raycastTarget = true;
                var rect = background.rectTransform;
                rect.anchorMin = new Vector2(1, 0);
                rect.anchorMax = Vector2.one;
                rect.offsetMin = new Vector2(-right - width + 1, 0);
                rect.offsetMax = new Vector2(-right, 0);

                if (remote && radius > 0)
                {
                    // Clip off the fill's left cap at the tab boundary. Its right cap
                    // shares the field's height and radius in every button state.
                    background.raycastTarget = false;
                    background.color = Color.clear;
                    background.gameObject.AddComponent<RectMask2D>();
                    background = Decoration("Rounded fill", rect, Color.white);
                    background.raycastTarget = true;
                    background.rectTransform.anchorMin = Vector2.zero;
                    background.rectTransform.anchorMax = Vector2.one;
                    background.rectTransform.offsetMin = new Vector2(-radius, 0);
                    background.rectTransform.offsetMax = Vector2.zero;
                    background.gameObject.SetActive(false);
                    background.gameObject.AddComponent<ImageWithRoundedCorners>().radius = radius;
                    background.gameObject.SetActive(true);
                }

                var button = rect.gameObject.AddComponent<Button>();
                button.targetGraphic = background;
                button.navigation = new UnityEngine.UI.Navigation { mode = UnityEngine.UI.Navigation.Mode.None };
                button.onClick.AddListener(() => { if (RemoteMode != remote) switchSource(); });
                var colors = button.colors;
                colors.normalColor = colors.selectedColor = Color.clear;
                colors.disabledColor = Color.white;
                colors.highlightedColor = new Color(accent.r, accent.g, accent.b, .09f);
                colors.pressedColor = new Color(accent.r, accent.g, accent.b, .16f);
                colors.fadeDuration = .1f;
                button.colors = colors;

                var label = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI))
                    .GetComponent<TextMeshProUGUI>();
                label.rectTransform.SetParent(rect, false);
                label.font = _searchField.textComponent.font;
                label.fontSize = 19;
                label.text = title;
                label.alignment = TextAlignmentOptions.MidlineLeft;
                label.raycastTarget = false;
                float textWidth = Mathf.Ceil(label.GetPreferredValues(title).x);
                float inset = (width - textWidth - 30) * .5f - (remote ? radius * .2f : 0f);
                label.rectTransform.anchorMin = Vector2.zero;
                label.rectTransform.anchorMax = Vector2.one;
                label.rectTransform.offsetMin = new Vector2(inset + 30, 0);
                label.rectTransform.offsetMax = new Vector2(-4, 0);

                var icon = Decoration("Source icon", rect, accent);
                icon.sprite = SourceIcon(remote);
                icon.rectTransform.anchorMin = icon.rectTransform.anchorMax = new Vector2(0, .5f);
                icon.rectTransform.sizeDelta = new Vector2(22, 22);
                icon.rectTransform.anchoredPosition = new Vector2(inset + 11, 0);

                var underline = Decoration("Active source", rect, accent);
                underline.rectTransform.anchorMin = Vector2.zero;
                underline.rectTransform.anchorMax = Vector2.right;
                underline.rectTransform.offsetMin = new Vector2(inset, 0);
                underline.rectTransform.offsetMax = new Vector2(remote ? -Mathf.Max(radius, inset) : -inset, 3);
                _updateSourceTabs += isRemote =>
                {
                    bool active = isRemote == remote;
                    underline.enabled = active;
                    label.color = active ? accent : new Color32(78, 88, 101, 255);
                    background.color = active ? new Color(accent.r, accent.g, accent.b, .06f) : Color.white;
                    button.interactable = !active;
                };
            }
        }

        private static Image Decoration(string name, Transform parent, Color color)
        {
            var image = new GameObject(name, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            image.rectTransform.SetParent(parent, false);
            image.raycastTarget = false;
            image.color = color;
            return image;
        }

        private static Sprite SourceIcon(bool remote)
        {
            var cached = remote ? _playIcon : _libraryIcon;
            if (cached != null) return cached;

            // Monochrome masks for a play disc and three record sleeves.
            const int size = 64;
            var pixels = new Color32[size * size];
            for (int i = 0; i < pixels.Length; i++)
            {
                float x = i % size - 31.5f, y = i / size - 31.5f;
                bool ink = remote
                    ? x * x + y * y <= 31 * 31 && !(x >= -8 && x + 1.65f * Mathf.Abs(y) <= 15)
                    : Mathf.Abs(y) <= 23 && (Mathf.Abs(x + 21) <= 4 || Mathf.Abs(x + 6) <= 4 ||
                        Mathf.Abs(x + .27f * y - 14) <= 5);
                if (ink) pixels[i] = new Color32(255, 255, 255, 255);
            }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            var icon = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(.5f, .5f));
            if (remote) _playIcon = icon;
            else _libraryIcon = icon;
            return icon;
        }

        [SerializeField]
        private TMP_InputField _searchField;
        [SerializeField]
        private GameObject _focusBorder;
        [SerializeField]
        private Image _focusBackground;
        [SerializeField]
        private TextMeshProUGUI _searchPlaceholderText;
        private readonly SongSearching _searchContext = new();
        private string _currentSearchText = string.Empty;
        private bool _searchNavigationActive;
        internal bool HasSearchScheme => _searchNavigationActive;
        private bool _readingWaylandClipboard;
        private static readonly bool NativeWayland = Application.platform == RuntimePlatform.LinuxPlayer &&
            Environment.GetCommandLineArgs().Contains("-force-wayland");

        private bool _remoteMode;
        public bool RemoteMode
        {
            get => _remoteMode;
            set
            {
                _remoteMode = value;
                _updateSourceTabs?.Invoke(value);
                _searchField.SetTextWithoutNotify(_fullSearchQuery);
                UpdateSearchText();
            }
        }
        public bool IsSearching => !string.IsNullOrEmpty(_fullSearchQuery);
        public bool IsCurrentSearchInField => _fullSearchQuery == _searchField.text;
        public bool IsUnspecified => _searchContext.IsUnspecified();
        public string FullSearchQuery => _fullSearchQuery;

        public void CommitRemoteQuery()
        {
            _fullSearchQuery = _searchField.text;
            UpdateSearchText();
        }

        public void RestoreRemoteQuery(string query)
        {
            _fullSearchQuery = query;
            _searchField.SetTextWithoutNotify(query);
            UpdateSearchText();
        }

        public event Action<bool> OnSearchQueryUpdated;

        private void OnEnable()
        {
            _searchField.onSelect.AddListener(OnSearchFieldSelected);
            _searchField.onDeselect.AddListener(OnSearchFieldDeselected);
            _searchField.onSubmit.AddListener(OnSearchFieldSubmitted);
            _searchField.onValueChanged.AddListener(OnSearchFieldValueChanged);

            _focusBorder.SetActive(_searchField.isFocused);
            if (_focusBackground != null)
            {
                _focusBackground.enabled = _searchField.isFocused;
            }
        }

        public void Focus()
        {
            if (_searchField.gameObject.activeSelf)
            {
                _searchField.Select();
            }
        }

        public void Restore()
        {
            _searchField.text = _fullSearchQuery;
        }

        public void SetSearchInput(SortAttribute attribute, string input)
        {
            var filter = attribute.ToString().ToLowerInvariant();
            var updatedQuery = $"{filter}:{input}";
            var queries = _searchField.text.Split(';').ToList();
            int existingIndex = queries.FindIndex(query =>
                query.TrimStart().StartsWith(filter + ":", StringComparison.OrdinalIgnoreCase));

            if (existingIndex >= 0)
            {
                // Replace only this attribute's clause, leaving the rest of the visible query intact.
                queries[existingIndex] = updatedQuery;
            }
            else
            {
                // Keep unqualified text last: SongSearching stops parsing filters after it reaches
                // an unrestricted search clause.
                int insertionIndex = queries.FindIndex(query =>
                    !string.IsNullOrWhiteSpace(query) && !IsQualifiedSearchClause(query));
                if (insertionIndex < 0)
                {
                    insertionIndex = queries.FindLastIndex(query => !string.IsNullOrWhiteSpace(query)) + 1;
                }
                queries.Insert(insertionIndex, updatedQuery);
            }

            _fullSearchQuery = string.Join(';', queries);
            if (!_fullSearchQuery.EndsWith(';'))
            {
                _fullSearchQuery += ';';
            }

            // Search criteria are expressed directly in the visible query.
            _searchField.text = _fullSearchQuery;
            OnSearchQueryUpdated?.Invoke(true);
        }

        private static bool IsQualifiedSearchClause(string query)
        {
            int separatorIndex = query.IndexOf(':');
            if (separatorIndex < 0)
            {
                return false;
            }

            var filter = query[..separatorIndex].Trim();
            if (filter.Equals("title", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!Enum.TryParse(filter, true, out SortAttribute attribute))
            {
                return false;
            }

            return attribute is SortAttribute.Name or SortAttribute.Artist or SortAttribute.Source or
                SortAttribute.Album or SortAttribute.Charter or SortAttribute.Year or SortAttribute.Genre or
                SortAttribute.Subgenre or SortAttribute.Folder or SortAttribute.AggregateDrums ||
                attribute >= SortAttribute.FiveFretGuitar;
        }

        public void UpdateSearchText()
        {
            _currentSearchText = _searchField.text;
        }

        public void Reset()
        {
            _searchContext.Reset();
        }

        public SongCategory[] Search(SortAttribute sort)
        {
            _fullSearchQuery = _searchField.text;

            return _searchContext.Search(_fullSearchQuery, sort);
        }

        public void ClearFilterQueries()
        {
            _fullSearchQuery = string.Empty;
            _searchField.text = string.Empty;

            OnSearchQueryUpdated?.Invoke(true);
        }

        private void Update()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null) return;
            if (_searchNavigationActive && keyboard.escapeKey.wasPressedThisFrame)
            {
                ClearFilterQueries();
            }
            if (RemoteMode && NativeWayland && _searchField.isFocused && !_readingWaylandClipboard &&
                keyboard.vKey.wasPressedThisFrame && (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed))
            {
                PasteWaylandVideoLink().Forget();
            }
        }

        private async UniTaskVoid PasteWaylandVideoLink()
        {
            var text = _searchField.text;
            var anchor = _searchField.selectionStringAnchorPosition;
            var focus = _searchField.selectionStringFocusPosition;
            bool CanPaste() => isActiveAndEnabled && RemoteMode && _searchField.isFocused &&
                _searchField.text == text && _searchField.selectionStringAnchorPosition == anchor &&
                _searchField.selectionStringFocusPosition == focus;

            _readingWaylandClipboard = true;
            try
            {
                // Give TMP's own paste handler the first opportunity to edit the field.
                var token = destroyCancellationToken;
                await UniTask.NextFrame(cancellationToken: token);
                if (!CanPaste()) return;
                var clipboard = await WorkerProcess.Run("wl-paste", new[] { "--no-newline", "--type", "text" },
                    null, null, null, token, timeoutSeconds: 2);
                if (CanPaste() && YouTubeMusicProvider.TryGetVideoId(clipboard, out _))
                {
                    _searchField.text = clipboard.Trim();
                    _searchField.MoveTextEnd(false);
                }
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or TimeoutException or OperationCanceledException)
            {
                // The compositor can deny access, or the host clipboard tool may be unavailable.
            }
            finally
            {
                _readingWaylandClipboard = false;
            }
        }

        private void OnDisable()
        {
            _searchField.onSelect.RemoveListener(OnSearchFieldSelected);
            _searchField.onDeselect.RemoveListener(OnSearchFieldDeselected);
            _searchField.onSubmit.RemoveListener(OnSearchFieldSubmitted);
            _searchField.onValueChanged.RemoveListener(OnSearchFieldValueChanged);
            DisableSearchNavigation();
        }

        private int _submittedFrame = -1;
        internal event Action RemoteSubmitted;

        internal bool TrySubmitRemote()
        {
            if (!RemoteMode) return false;
            // TMP and menu input can observe the same submit in either order.
            if (_submittedFrame == Time.frameCount) return true;
            var events = EventSystem.current;
            if (!_searchField.isFocused && (events == null ||
                events.currentSelectedGameObject != _searchField.gameObject)) return false;

            SubmitRemote();
            return true;
        }

        private void SubmitRemote()
        {
            if (_submittedFrame == Time.frameCount) return;
            _submittedFrame = Time.frameCount;
            _searchField.DeactivateInputField();
            var events = EventSystem.current;
            if (events != null && !events.alreadySelecting &&
                events.currentSelectedGameObject == _searchField.gameObject)
                events.SetSelectedGameObject(null);
            RemoteSubmitted?.Invoke();
        }

        private void OnSearchFieldSubmitted(string _)
        {
            if (RemoteMode) SubmitRemote();
            else ClearSearchFocus();
        }

        private void OnSearchFieldValueChanged(string _)
        {
            OnSearchQueryUpdated?.Invoke(false);
        }

        private void OnSearchFieldSelected(string _)
        {
            _focusBorder.SetActive(true);

            if (_focusBackground != null)
            {
                _focusBackground.enabled = true;
            }

            if (_searchNavigationActive)
            {
                return;
            }

            var scheme = new NavigationScheme(new()
            {
                new NavigationScheme.Entry(MenuAction.Green, "Menu.Common.Confirm",
                    () => TrySubmitRemote(), hide: true),
                new NavigationScheme.Entry(MenuAction.Red, "Menu.MusicLibrary.ExitSearchHold",
                    handler: null, onHoldHandler: ClearSearchFocus, holdSeconds: 0.5f, hide: false),
            }, allowsMusicPlayer: null, popCallback: () => _searchNavigationActive = false);

            _searchNavigationActive = true;
            Navigator.Instance.PushTextInputScheme(scheme);
        }

        private void OnSearchFieldDeselected(string _)
        {
            _focusBorder.SetActive(false);

            if (_focusBackground != null)
            {
                _focusBackground.enabled = false;
            }

            DisableSearchNavigation();
        }

        private static void ClearSearchFocus()
        {
            EventSystem.current?.SetSelectedGameObject(null);
        }

        private void DisableSearchNavigation()
        {
            if (!_searchNavigationActive)
            {
                return;
            }

            // The Navigator is already destroyed when this runs from OnDisable at shutdown.
            if (Navigator.Instance != null)
            {
                Navigator.Instance.PopScheme();
            }

            _searchNavigationActive = false;
        }

        public bool HasInstrumentFilter(Instrument instrument)
        {
            var filter = instrument.ToSortAttribute().ToString().ToLowerInvariant() + ":";
            return _fullSearchQuery.StartsWith(filter) || _fullSearchQuery.Contains(";" + filter);
        }
    }
}
