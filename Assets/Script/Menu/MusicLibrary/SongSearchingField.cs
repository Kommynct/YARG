using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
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

        private TextMeshProUGUI _sourceLabel;

        internal void InstallSourceButton(Action switchSource)
        {
            // Reserve a fraction of the field so typed text never runs under the source button.
            var viewport = _searchField.textViewport;
            viewport.anchorMax = new Vector2(0.74f, viewport.anchorMax.y);
            var root = new GameObject("Library source", typeof(RectTransform), typeof(Image), typeof(Button));
            var rect = (RectTransform) root.transform;
            rect.SetParent(_searchField.transform, false);
            rect.anchorMin = new Vector2(0.74f, 0);
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(0, 4);
            rect.offsetMax = new Vector2(-4, -4);
            var button = root.GetComponent<Button>();
            button.targetGraphic = root.GetComponent<Image>();
            button.targetGraphic.color = new Color(0.22f, 0.29f, 0.37f, 1f);
            button.navigation = new UnityEngine.UI.Navigation { mode = UnityEngine.UI.Navigation.Mode.None };
            button.onClick.AddListener(() => switchSource());

            _sourceLabel = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI))
                .GetComponent<TextMeshProUGUI>();
            var labelRect = _sourceLabel.rectTransform;
            labelRect.SetParent(rect, false);
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = new Vector2(6, 0);
            labelRect.offsetMax = new Vector2(-6, 0);
            _sourceLabel.font = _searchPlaceholderText.font;
            _sourceLabel.alignment = TextAlignmentOptions.Center;
            _sourceLabel.enableAutoSizing = true;
            _sourceLabel.fontSizeMin = 10;
            _sourceLabel.fontSizeMax = 22;
            _sourceLabel.raycastTarget = false;
            _sourceLabel.text = "YouTube Music";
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
                if (_sourceLabel != null) _sourceLabel.text = value ? "Local songs" : "YouTube Music";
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

        private void OnSearchFieldSubmitted(string _) => ClearSearchFocus();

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
