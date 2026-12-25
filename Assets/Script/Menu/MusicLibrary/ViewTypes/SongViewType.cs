using Cysharp.Text;
using UnityEngine;
using YARG.Core.Game;
using YARG.Core.Song;
using YARG.Helpers;
using YARG.Playlists;
using YARG.Scores;
using YARG.Song;
using YARG.RemoteLibrary;

namespace YARG.Menu.MusicLibrary
{
    public class SongViewType : ViewType
    {
        public override BackgroundType Background => BackgroundType.Normal;

        public override bool UseAsMadeFamousBy => !SongEntry.IsMaster;

        public readonly SongEntry SongEntry;
        public override string StableId => _stableId;
        public string ContentStableId => _contentStableId;

        private readonly MusicLibraryMenu _musicLibrary;
        private readonly string _stableId;
        private readonly string _contentStableId;

        private bool _fetchedScores;
        private PlayerScoreRecord _playerScoreRecord;
        private GameRecord _bandScoreRecord;
        private ScoreContext _fetchedScoreContext;

        public SongViewType(MusicLibraryMenu musicLibrary, SongEntry songEntry, string context = "library")
        {
            _musicLibrary = musicLibrary;
            SongEntry = songEntry;
            _contentStableId = $"Song:{SongEntry.Hash}_{SongEntry.ActualLocation}";
            _stableId = $"Song:{context}:{_contentStableId}";
        }

        public override string GetPrimaryText(bool selected)
        {
            return FormatAs(LocalChartGeneration.Badge(SongEntry) + SongEntry.Name.Original, TextType.Primary, selected);
        }

        public override string GetSecondaryText(bool selected)
        {
            return FormatAs(SongEntry.Artist, TextType.Secondary, selected);
        }

#nullable enable
        public override Sprite? GetIcon()
#nullable disable
        {
            if (LocalChartGeneration.IsFullyGenerated(SongEntry)) return GeneratedChartIcon(false);
            if (LocalChartGeneration.HasGeneratedDifficulties(SongEntry)) return GeneratedChartIcon(true);
            return SongSources.SourceToIcon(SongEntry.Source);
        }

        private static Sprite _generatedIcon, _mixedIcon;

        private static Sprite GeneratedChartIcon(bool mixed)
        {
            var cached = mixed ? _mixedIcon : _generatedIcon;
            if (cached != null) return cached;
            const int size = 32;
            var pixels = new Color32[size * size];
            var background = mixed ? new Color32(30, 112, 150, 255) : new Color32(100, 71, 180, 255);
            var ink = new Color32(255, 255, 255, 255);
            void Rect(int x, int y, int w, int h, Color32 color)
            {
                for (int j = y; j < y + h; j++)
                    for (int i = x; i < x + w; i++) pixels[j * size + i] = color;
            }
            Rect(5, 5, 22, 22, background);
            for (int p = 9; p <= 23; p += 7)
            {
                Rect(p, 2, 2, 4, ink); Rect(p, 26, 2, 4, ink);
                Rect(2, p, 4, 2, ink); Rect(26, p, 4, 2, ink);
            }
            // Stylized AI lettering, with a plus for mixed manual/generated songs.
            Rect(9, 11, 2, 10, ink); Rect(15, 11, 2, 10, ink);
            Rect(11, 19, 4, 2, ink); Rect(11, 15, 4, 2, ink);
            Rect(20, 11, 2, 10, ink); Rect(18, 19, 6, 2, ink); Rect(18, 11, 6, 2, ink);
            if (mixed) { Rect(24, 0, 8, 8, background); Rect(27, 1, 2, 6, ink); Rect(25, 3, 6, 2, ink); }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            var sprite = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
            if (mixed) _mixedIcon = sprite; else _generatedIcon = sprite;
            return sprite;
        }

        public override string GetSideText(bool selected)
        {
            FetchHighScores();

            using var builder = ZString.CreateStringBuilder();

            // If non-null, band score is being requested
            if (_bandScoreRecord is not null)
            {
                builder.AppendFormat("{0:N0}", _bandScoreRecord.BandScore);
                return builder.ToString();
            }

            // Never played!
            if (_playerScoreRecord is null)
            {
                return string.Empty;
            }

            var scoreColor = _playerScoreRecord.IsFc ? "#ffd029" : "#ffffff";
            builder.AppendFormat("<mspace=.5em><color={1}>{0:N0}</color></mspace>",
                _playerScoreRecord.Score, scoreColor);
            return builder.ToString();
        }

        public int GetDisplayedScore()
        {
            FetchHighScores();
            return _bandScoreRecord?.BandScore ?? _playerScoreRecord?.Score ?? 0;
        }

        public override ScoreInfo? GetScoreInfo()
        {
            FetchHighScores();
            return CreateScoreInfo(_playerScoreRecord);
        }

        public override StarAmount? GetStarAmount()
        {
            FetchHighScores();

            return GetStarAmount(_playerScoreRecord, _bandScoreRecord);
        }

        public static StarAmount? GetStarAmountForSong(SongEntry songEntry)
        {
            FetchHighScores(songEntry, out var playerScoreRecord, out var bandScoreRecord);

            return GetStarAmount(playerScoreRecord, bandScoreRecord);
        }

        public static ScoreInfo? GetScoreInfoForSong(SongEntry songEntry)
        {
            FetchHighScores(songEntry, out var playerScoreRecord, out _);
            return CreateScoreInfo(playerScoreRecord);
        }

#nullable enable
        private static StarAmount? GetStarAmount(
            PlayerScoreRecord? playerScoreRecord,
            GameRecord? bandScoreRecord)
#nullable disable
        {
            if (bandScoreRecord is not null)
            {
                return bandScoreRecord.BandStars;
            }

            return playerScoreRecord?.Stars;
        }

        private static ScoreInfo? CreateScoreInfo(PlayerScoreRecord playerScoreRecord)
        {
            if (playerScoreRecord is null)
            {
                return null;
            }

            return new ScoreInfo
            {
                Score = playerScoreRecord.Score,
                Difficulty = playerScoreRecord.Difficulty,
                Percent = playerScoreRecord.GetPercent(),
                Instrument = playerScoreRecord.GetDisplayInstrument(),
                IsFc = playerScoreRecord.IsFc,
            };
        }

        public override FavoriteInfo GetFavoriteInfo()
        {
            return new FavoriteInfo
            {
                ShowFavoriteButton = true,
                IsFavorited = PlaylistContainer.FavoritesPlaylist.ContainsSong(SongEntry)
            };
        }

        public override void SecondaryTextClick()
        {
            base.SecondaryTextClick();
           _musicLibrary.SetSearchInput(SortAttribute.Artist, $"\"{SongEntry.Artist.SearchStr}\"");
        }

        public override void PrimaryButtonClick()
        {
            base.PrimaryButtonClick();

            if (MenuManager.NeedsPlayers)
            {
                return;
            }

            // Reset library's main index so we don't return to the index set by play a show
            MusicLibraryMenu.ResetMainLibraryIndex();
            MusicLibraryMenu.SetReload(MusicLibraryReloadState.Partial);

            GlobalVariables.State.SetPlaybackSong(SongEntry);

            MenuManager.Instance.PushMenu(MenuManager.Menu.DifficultySelect);
        }

        public override void IconClick()
        {
           _musicLibrary.SetSearchInput(SortAttribute.Source, $"\"{SongEntry.Source.SearchStr}\"");
        }

        public override void FavoriteClick()
        {
            base.FavoriteClick();

            var info = GetFavoriteInfo();

            if (!info.IsFavorited)
            {
                PlaylistContainer.FavoritesPlaylist.AddSong(SongEntry);
            }
            else
            {
                PlaylistContainer.FavoritesPlaylist.RemoveSong(SongEntry);

                // Refresh the view to update the filter results
                _musicLibrary.RefreshAndReselect();
            }

            _musicLibrary.RefreshSidebar();
        }

        public override void AddToPlaylist(Playlist playlist)
        {
            playlist.AddSong(SongEntry);
        }

        public override void RemoveFromPlaylist(Playlist playlist)
        {
            playlist.RemoveSong(SongEntry);

            // Refresh the view to update the filter results
            _musicLibrary.RefreshAndReselect();
        }

        private void FetchHighScores()
        {
            var context = ScoreContext.Capture();
            if (_fetchedScores && _fetchedScoreContext.Equals(context))
            {
                return;
            }

            FetchHighScores(SongEntry, out _playerScoreRecord, out _bandScoreRecord);
            _fetchedScoreContext = context;
            _fetchedScores = true;
        }

        private static void FetchHighScores(SongEntry songEntry, out PlayerScoreRecord playerScoreRecord, out GameRecord bandScoreRecord)
        {
            ScoreContainer.GetPreferredHighScoresForCurrentPlayers(
                songEntry.Hash, out playerScoreRecord, out bandScoreRecord);
        }
    }
}
