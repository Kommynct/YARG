using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using YARG.Menu.Data;
using YARG.Core.Game;
using YARG.Menu.ListMenu;
using YARG.Settings;
using YARG.Song;

namespace YARG.Menu.MusicLibrary
{
    public class SongView : ViewObject<ViewType>, IPointerClickHandler
    {
        private static readonly Type[] MarqueeScrollTypes = { typeof(SongViewType), typeof(RemoteLibraryViewType) };
        private static readonly (StarAmount Amount, string Tag)[] StarHeaderLabels =
        {
            (StarAmount.Star1, StarLabel(StarAmount.Star1)),
            (StarAmount.Star2, StarLabel(StarAmount.Star2)),
            (StarAmount.Star3, StarLabel(StarAmount.Star3)),
            (StarAmount.Star4, StarLabel(StarAmount.Star4)),
            (StarAmount.Star5, StarLabel(StarAmount.Star5)),
            (StarAmount.StarGold, StarLabel(StarAmount.StarGold)),
            (StarAmount.StarSilver, StarLabel(StarAmount.StarSilver)),
            (StarAmount.StarBrutal, StarLabel(StarAmount.StarBrutal))
        };

        protected override bool AllowMarqueeScroll => true;
        protected override Type[] AllowedMarqueeScrollTypes => MarqueeScrollTypes;

        [SerializeField]
        private GameObject _songNameContainer;
        [SerializeField]
        private GameObject _instrumentDifficultyViewContainer;
        [SerializeField]
        private HorizontalLayoutGroup _instrumentDifficultyLayout;
        [SerializeField]
        private LayoutElement _instrumentDifficultyColumn;
        [SerializeField]
        private InstrumentDifficultyView _instrumentDifficultyView;
        [SerializeField]
        private StarView _starView;

        [Space]
        [SerializeField]
        private GameObject _secondaryTextContainer;
        [SerializeField]
        private GameObject _asMadeFamousByTextContainer;

        [Space]
        [SerializeField]
        private GameObject _favoriteButtonContainer;
        [SerializeField]
        private GameObject _favoriteButtonContainerSelected;
        [SerializeField]
        private Image[] _favoriteButtons;

        [Space]
        [SerializeField]
        private Sprite _favoriteUnfilled;
        [SerializeField]
        private Sprite _favouriteFilled;
        [SerializeField]
        private Sprite _secondaryHeaderIcon;

        [Space]
        [SerializeField]
        private GameObject _categoryNameContainer;
        [SerializeField]
        private TextMeshProUGUI _categoryText;
        [SerializeField]
        private RectTransform _starsObtainedView;
        [SerializeField]
        private TextMeshProUGUI _starsObtainedText;
        [SerializeField]
        private Image _starsObtainedIcon;
        [SerializeField]
        private GameObject _fullComboView;
        [SerializeField]
        private GameObject _headerSongCount;
        [SerializeField]
        private TextMeshProUGUI _scoreText;
        [SerializeField]
        private TextMeshProUGUI _buttonHelpText;

        [Space]
        [SerializeField]
        private Image _trackGradient;
        [SerializeField]
        private Image _normalCategoryHeaderGradient;
        [SerializeField]
        private Image _secondaryHeaderBackground;
        [SerializeField]
        private GameObject _buttonHeaderBackground;

        [SerializeField]
        private Image _selectedSourceIconBackground;

        [SerializeField]
        private GameObject _starHeaderGroup;
        [SerializeField]
        private Image[] _starHeaderImages;

        [SerializeField]
        private Sprite _starGoldSprite;
        [SerializeField]
        private Sprite _starWhiteSprite;
        private Button _remoteStatusButton;
        private RectTransform _importProgressBar, _importProgressFill;
        private LayoutElement _buttonHelpLayout;
        private float _buttonHelpWidth;
        private TextOverflowModes _buttonHelpOverflow;
        private CanvasGroup _remoteStarsVisibility;
        private LayoutElement _remoteTitleLayout;
        private LayoutElement _remoteMetadataLayout;
        private LayoutElement _scoreLayout;
        private float _scoreWidth;

        public override void Show(bool selected, ViewType viewType)
        {
            base.Show(selected, viewType);
            ShowImportProgress(viewType as RemoteLibraryViewType);

            if (viewType is SecondaryHeaderViewType && viewType.GetIcon() == null)
            {
                SetIcon(_secondaryHeaderIcon);
            }

            bool showPercent = SettingsManager.Settings.ShowHighScorePercent.Value;
            bool showScore = SettingsManager.Settings.ShowHighScore.Value;
            bool showStars = SettingsManager.Settings.ShowHighScoreStars.Value;
            var remoteView = viewType as RemoteLibraryViewType;
            bool remoteTrack = remoteView?.Track != null;
            SetRemoteTrackLayout(remoteTrack);

            // use category header primary text (which supports wider text), when used as section header
            if (viewType.UseWiderPrimaryText)
            {
                _songNameContainer.SetActive(false);
                _categoryNameContainer.SetActive(true);
            }
            else
            {
                _songNameContainer.SetActive(true);
                _categoryNameContainer.SetActive(false);
            }

            _selectedSourceIconBackground.enabled = selected & viewType is SongViewType;

            // Set score and instrument display
            var scoreInfo = viewType.GetScoreInfo();
            bool isSong = viewType is SongViewType;
            bool isHeader = viewType is SortHeaderViewType or SecondaryHeaderViewType;
            // The centered FC badge leaves room inside its column for the header text.
            var categoryMargin = _categoryText.margin;
            categoryMargin.z = isHeader ? -24 : 0;
            _categoryText.margin = categoryMargin;

            _instrumentDifficultyLayout.childAlignment = isHeader ? TextAnchor.MiddleCenter : TextAnchor.MiddleLeft;
            _instrumentDifficultyViewContainer.SetActive(isHeader || isSong || remoteTrack || scoreInfo is not null);
            _instrumentDifficultyView.gameObject.SetActive(scoreInfo is not null);
            if (scoreInfo is not null)
            {
                _instrumentDifficultyView.SetInfo(scoreInfo.Value);
                _instrumentDifficultyView.SetHeaderMode(isHeader, showPercent);
            }

            float iconColumnWidth = isHeader ? 185f : InstrumentDifficultyView.GetDisplayWidth(showPercent);
            _instrumentDifficultyColumn.minWidth = iconColumnWidth;
            _instrumentDifficultyColumn.preferredWidth = iconColumnWidth;

            // Set star view
            var starAmount = viewType.GetStarAmount();
            _starView.gameObject.SetActive(showStars && (isSong || remoteTrack || starAmount is not null));
            _starView.SetStarsVisible(starAmount is not null);
            if (_remoteStarsVisibility != null)
            {
                _remoteStarsVisibility.alpha = remoteTrack && starAmount == null ? 0f : 1f;
            }
            if (starAmount is not null)
            {
                _starView.SetStars(starAmount.Value);
            }

            // Set "As Made Famous By" text
            _asMadeFamousByTextContainer.SetActive(viewType.UseAsMadeFamousBy);
            if (viewType.UseAsMadeFamousBy)
            {
                _asMadeFamousByTextContainer.GetComponent<TextMeshProUGUI>().color = selected ? MenuData.Colors.BrightText : MenuData.Colors.TrackDefaultSecondary;
            }

            // Set stars obtained view
            _starsObtainedView.gameObject.SetActive(viewType is SortHeaderViewType or SecondaryHeaderViewType);
            if (viewType is SortHeaderViewType or SecondaryHeaderViewType)
            {
                _starsObtainedText.text = viewType.GetSideText(selected);
                bool hasGoldStars = viewType switch
                {
                    SortHeaderViewType sortHeader => sortHeader.HasGoldStars,
                    SecondaryHeaderViewType secondaryHeader => secondaryHeader.HasGoldStars,
                    _ => false,
                };
                _starsObtainedIcon.sprite = hasGoldStars ? _starGoldSprite : _starWhiteSprite;
            }

            _fullComboView.SetActive(isHeader && scoreInfo is { IsFc: true });
            _headerSongCount.SetActive(isHeader || viewType is PlaylistViewType);

            string scoreText = showScore ? viewType switch
            {
                SongViewType song when scoreInfo is not null => song.GetSideText(selected),
                RemoteLibraryViewType remote => remote.GetScoreText(selected),
                _ => null
            } : null;
            _scoreText.gameObject.SetActive(showScore && (isSong || (remoteTrack && scoreText != null)));
            _scoreText.enableAutoSizing = showScore && viewType is SongViewType songViewType &&
                scoreInfo is not null && songViewType.GetDisplayedScore() >= 10_000_000;
            if (!_scoreText.enableAutoSizing)
                _scoreText.fontSize = _scoreText.fontSizeMax;
            _scoreText.text = scoreText ?? string.Empty;

            // Keep the action and score columns aligned across remote track rows.
            bool hasHelpText = viewType is ButtonViewType || remoteView != null;
            _buttonHelpText.gameObject.SetActive(hasHelpText);
            if (hasHelpText)
            {
                _buttonHelpText.text = viewType.GetSideText(selected);
            }
            if (remoteView != null && _remoteStatusButton == null)
            {
                _buttonHelpLayout = _buttonHelpText.GetComponent<LayoutElement>();
                _buttonHelpWidth = _buttonHelpLayout.preferredWidth;
                _buttonHelpOverflow = _buttonHelpText.overflowMode;
                _scoreLayout = _scoreText.GetComponent<LayoutElement>();
                _scoreWidth = _scoreLayout.preferredWidth;
                _remoteStatusButton = _buttonHelpText.gameObject.AddComponent<Button>();
                _remoteStatusButton.transition = Selectable.Transition.None;
                _remoteStatusButton.navigation = new UnityEngine.UI.Navigation { mode = UnityEngine.UI.Navigation.Mode.None };
                _remoteStatusButton.onClick.AddListener(() =>
                {
                    if (Showing && ViewType is RemoteLibraryViewType remote) remote.SecondaryTextClick();
                });
            }
            if (_remoteStatusButton != null)
            {
                _remoteStatusButton.enabled = remoteView != null;
                _buttonHelpLayout.preferredWidth = remoteTrack ? 240f : _buttonHelpWidth;
                _buttonHelpText.overflowMode = remoteTrack ? TextOverflowModes.Ellipsis : _buttonHelpOverflow;
                _scoreLayout.preferredWidth = remoteTrack ? 120f : _scoreWidth;
            }

            // Show/hide favorite button
            var favoriteInfo = viewType.GetFavoriteInfo();

            if (SettingsManager.Settings.ShowFavoriteButton.Value)
            {
                _favoriteButtonContainer.SetActive(!selected && favoriteInfo.ShowFavoriteButton);
                _favoriteButtonContainerSelected.SetActive(selected && favoriteInfo.ShowFavoriteButton);
                UpdateFavoriteSprite(favoriteInfo);
            }
            else
            {
                _favoriteButtonContainer.SetActive(false);
                _favoriteButtonContainerSelected.SetActive(false);
            }

            // Set height
            if (viewType is SortHeaderViewType)
            {
                gameObject.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 60);
            }
            else if (viewType is SecondaryHeaderViewType)
            {
                gameObject.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 50);
            }
            else
            {
                gameObject.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 70);
            }

            StarAmount starHeaderAmount = StarAmount.None;

            if (SettingsManager.Settings.LibrarySort == SortAttribute.Stars)
            {
                foreach (var (amount, tag) in StarHeaderLabels)
                {
                    if (!_categoryText.text.Contains(tag)) continue;
                    starHeaderAmount = amount;
                    break;
                }
            }

            if (starHeaderAmount != StarAmount.None)
            {
                int starCount = starHeaderAmount.GetStarCount();
                Sprite starSprite = starHeaderAmount == StarAmount.StarGold ? _starGoldSprite : _starWhiteSprite;

                _categoryText.gameObject.SetActive(false);
                _starHeaderGroup.SetActive(true);

                for (int i = 0; i < _starHeaderImages.Length; i++)
                {
                    bool show = i < starCount;
                    _starHeaderImages[i].gameObject.SetActive(show);
                    if (show)
                    {
                        _starHeaderImages[i].sprite = starSprite;
                    }
                }
            }
            else
            {
                _categoryText.gameObject.SetActive(true);
                _starHeaderGroup.SetActive(false);
            }
        }

        private void ShowImportProgress(RemoteLibraryViewType remote)
        {
            var job = remote?.Job;
            if (job?.ShowsProgress != true)
            {
                if (_importProgressBar != null) _importProgressBar.gameObject.SetActive(false);
                return;
            }

            if (_importProgressBar == null)
            {
                var background = new GameObject("Import progress", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                _importProgressBar = background.GetComponent<RectTransform>();
                _importProgressBar.SetParent(transform, false);
                _importProgressBar.anchorMin = Vector2.zero;
                _importProgressBar.anchorMax = new Vector2(1, 0);
                _importProgressBar.offsetMin = new Vector2(6, 2);
                _importProgressBar.offsetMax = new Vector2(-6, 7);
                background.GetComponent<LayoutElement>().ignoreLayout = true;
                var image = background.GetComponent<Image>();
                image.color = new Color(1, 1, 1, 0.18f);
                image.raycastTarget = false;

                var fill = new GameObject("Completed work", typeof(RectTransform), typeof(Image));
                _importProgressFill = fill.GetComponent<RectTransform>();
                _importProgressFill.SetParent(_importProgressBar, false);
                _importProgressFill.anchorMin = Vector2.zero;
                _importProgressFill.anchorMax = Vector2.one;
                _importProgressFill.offsetMin = _importProgressFill.offsetMax = Vector2.zero;
                var fillImage = fill.GetComponent<Image>();
                fillImage.color = MenuData.Colors.ConfirmButton;
                fillImage.raycastTarget = false;
            }

            _importProgressBar.gameObject.SetActive(true);
            _importProgressFill.anchorMax = new Vector2((float)job.OverallProgress, 1);
        }

        private static string StarLabel(StarAmount amount) => ">" + amount.GetDisplayName() + "<";

        protected override Sprite GetIcon(ViewType viewType)
        {
            var icon = base.GetIcon(viewType);
            return icon == null && viewType is SecondaryHeaderViewType ? _secondaryHeaderIcon : icon;
        }

        protected override void SetBackground(bool selected, BaseViewType.BackgroundType type)
        {
            bool button = type == BaseViewType.BackgroundType.Button;
            _trackGradient.gameObject.SetActive(selected);
            _secondaryHeaderBackground.gameObject.SetActive(type == BaseViewType.BackgroundType.SecondaryHeader);
            _buttonHeaderBackground.SetActive(button && !selected);
            bool normal = type == BaseViewType.BackgroundType.Normal;
            bool category = type == BaseViewType.BackgroundType.Category;
            NormalBackground.SetActive(normal && !selected);
            CategoryBackground.SetActive(category && !selected);
            SelectedBackground.SetActive(selected && (normal || category || button));
        }

        private void UpdateFavoriteSprite(ViewType.FavoriteInfo favoriteInfo)
        {
            if (!favoriteInfo.ShowFavoriteButton) return;

            foreach (var button in _favoriteButtons)
            {
                button.sprite = favoriteInfo.IsFavorited
                    ? _favouriteFilled
                    : _favoriteUnfilled;
            }
        }

        private void SetRemoteTrackLayout(bool enabled)
        {
            if (_remoteTitleLayout == null)
            {
                if (!enabled) return;

                // Share the remaining width between title and metadata on every remote track.
                _remoteTitleLayout = AddTrackTextLayout(PrimaryTextLabel.gameObject, 3f);
                _remoteMetadataLayout = AddTrackTextLayout(_secondaryTextContainer, 2f);
                _remoteStarsVisibility = _starView.GetComponent<CanvasGroup>() ?? _starView.gameObject.AddComponent<CanvasGroup>();
            }

            _remoteTitleLayout.enabled = enabled;
            _remoteMetadataLayout.enabled = enabled;
        }

        private static LayoutElement AddTrackTextLayout(GameObject label, float flexibleWidth)
        {
            var layout = label.AddComponent<LayoutElement>();
            layout.layoutPriority = 2;
            layout.minWidth = 0f;
            layout.preferredWidth = 0f;
            layout.flexibleWidth = flexibleWidth;
            return layout;
        }

        public void PrimaryTextClick()
        {
            if (!Showing) return;

            ViewType.PrimaryButtonClick();
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (Showing && ViewType is RemoteLibraryViewType && eventData.button == PointerEventData.InputButton.Left)
                ViewType.PrimaryButtonClick();
        }

        public void SecondaryTextClick()
        {
            if (!Showing) return;
            if (ViewType is RemoteLibraryViewType) return;

            ViewType.SecondaryTextClick();
        }

        public void FavoriteClick()
        {
            if (!Showing) return;

            ViewType.FavoriteClick();

            // Update the sprite after in case the state changed
            UpdateFavoriteSprite(ViewType.GetFavoriteInfo());
        }
    }
}
