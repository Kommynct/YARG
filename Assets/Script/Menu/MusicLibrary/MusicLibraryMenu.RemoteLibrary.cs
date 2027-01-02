using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using YARG.Core.Audio;
using YARG.Core.Input;
using YARG.Menu.Navigation;
using YARG.Core.Logging;
using YARG.Helpers;
using YARG.Menu.Data;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.RemoteLibrary;
using YARG.Settings;
using YARG.Settings.Metadata;
using YARG.Song;

namespace YARG.Menu.MusicLibrary
{
    public sealed class RemoteLibraryViewType : ViewType
    {
        private readonly string _primary, _secondary, _side;
        private readonly Action _action;
        private readonly Action _secondaryAction;
        private readonly Func<Sprite> _art;
        public string TrackIdentity { get; }
        public ImportJob Job { get; }
        public RemoteTrack Track { get; }
        public string ActionLabel { get; }
        public override BackgroundType Background => BackgroundType.Normal;
        public override string StableId { get; }
        public RemoteLibraryViewType(string id, string primary, string secondary, Action action = null,
            string side = "", Func<Sprite> art = null, Action secondaryAction = null,
            RemoteTrack track = null, ImportJob job = null, string actionLabel = null)
        {
            StableId = "Remote:" + id;
            TrackIdentity = track == null ? null : id;
            _primary = Clean(primary); _secondary = Clean(secondary); _side = Clean(side);
            _action = action; _art = art; _secondaryAction = secondaryAction; Track = track; Job = job;
            ActionLabel = actionLabel;
        }
        internal static string Clean(string value) => (value ?? "").Replace("<", "‹").Replace(">", "›");
        public override string GetPrimaryText(bool selected) => FormatAs(_primary, TextType.Primary, selected);
        public override string GetSecondaryText(bool selected) => FormatAs(_secondary, TextType.Secondary, selected);
        public override string GetSideText(bool selected) => _side;
        public override Sprite GetIcon() => _art?.Invoke();
        public override void IconClick() => _action?.Invoke();
        public override void PrimaryButtonClick() => _action?.Invoke();
        public override void SecondaryTextClick() => (_secondaryAction ?? _action)?.Invoke();
    }

    public partial class MusicLibraryMenu
    {
        private bool _remoteSource, _remotePageFailed, _remoteRegistering, _remoteQueueView;
        private string _remoteQuery = "", _remoteContinuation, _remoteMessage = "";
        private int _remoteDirty;
        private bool _remoteArtworkDirty;
        private float _remoteRegistrationRetryAt;
        private int _remoteRegistrationRevision;
        private CancellationTokenSource _remoteSearchCancellation;
        private bool RemoteSearching => _remoteSearchCancellation is { IsCancellationRequested: false };
        private readonly List<RemoteTrack> _remoteTracks = new List<RemoteTrack>();
        private readonly HashSet<string> _remoteTrackIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, Sprite> _remoteArtwork = new Dictionary<string, Sprite>();
        private readonly Dictionary<string, long> _remoteArtworkUse = new Dictionary<string, long>();
        private readonly HashSet<string> _remoteArtworkPending = new HashSet<string>();
        private readonly HashSet<string> _remoteArtworkFailed = new HashSet<string>();
        private CancellationTokenSource _remoteArtworkCancellation;
        private long _remoteArtworkClock;
        private RemoteLibraryRuntime _remote;
        private CancellationTokenSource _remotePreview;
        private CancellationTokenSource _remotePreviewWarmup;
        private string _remotePreviewTrack;
        private string _remotePreviewSuppressed;
        private bool _remotePreviewPlaying, _remotePreviewFailed;
        private string _lastRemotePreviewSelection;
        private PushStream _remotePreviewStream;
        private static readonly bool PreviewDiagnostics = Environment.GetEnvironmentVariable("YARG_PREVIEW_DIAGNOSTICS") == "1";
        private bool _selectFirstRemoteResult;

        private sealed class RemotePlaybackView
        {
            public MusicLibraryMode Mode;
            public bool Downloads;
            public string Query, Continuation, SelectedIdentity;
            public RemoteTrack[] Tracks;
        }
        private static RemotePlaybackView _remotePlaybackView;

        private SelectionSnapshot? _localSelection;
        private string _resultsSelection;

        private void SwitchLibrarySource()
        {
            if (MenuState != MenuState.Library || IsNavigationSchemeBlocked()) return;
            if (_remoteSource) CloseRemoteLibrary();
            else OpenRemoteLibrary();
        }

        private NavigationScheme CreateRemoteNavigation()
        {
            _sidebar.UpdatePlayButtonLabel(false);
            return new NavigationScheme(new()
            {
                new NavigationScheme.Entry(MenuAction.Up, "Menu.Common.Up",
                    ctx => { SetWrapAroundState(!ctx.IsRepeat); SelectedIndex--; }),
                new NavigationScheme.Entry(MenuAction.Down, "Menu.Common.Down",
                    ctx => { SetWrapAroundState(!ctx.IsRepeat); SelectedIndex++; }),
                new NavigationScheme.Entry(MenuAction.Green, "Menu.Common.Confirm",
                    ConfirmRemoteSelection, hide: true),
                new NavigationScheme.Entry(MenuAction.Red, "Menu.Common.Back", Back, hide: true),
                new NavigationScheme.Entry(MenuAction.Yellow, _remoteQueueView ?
                    (string.IsNullOrWhiteSpace(_remoteQuery) ? "Menu.MusicLibrary.Search" : "Menu.MusicLibrary.VideoResults")
                    : "Menu.MusicLibrary.Downloads", ToggleDownloads),
                new NavigationScheme.Entry(MenuAction.Blue, "Menu.MusicLibrary.VideoOptions", OpenVideoOptions),
                new NavigationScheme.Entry(MenuAction.Orange, "Menu.MusicLibrary.MoreOptions",
                    () => CurrentSelection?.SecondaryTextClick()),
                new NavigationScheme.Entry(MenuAction.Select, "Menu.MusicLibrary.MoreOptions",
                    OpenVideoOptions, hide: true),
                new NavigationScheme.Entry(MenuAction.Search, "Menu.MusicLibrary.Search", _searchField.Focus, hide: true)
            }, false);
        }

        private void ConfirmRemoteSelection()
        {
            if (_searchField.TrySubmitRemote() || _selectFirstRemoteResult && !_remoteQueueView) return;
            if (CurrentSelection is RemoteLibraryViewType row)
                row.PrimaryButtonClick();
        }

        private void SubmitRemoteSearch()
        {
            if (!_remoteSource || MenuState != MenuState.Library) return;
            // Value changes already schedule the debounced request. Only commit
            // if TMP submitted text before its final change notification.
            if (!_searchField.IsCurrentSearchInField) UpdateRemoteSearch(false);
            if (_remoteQueueView)
            {
                _remoteQueueView = false;
                _needsNavigationSchemeRefresh = true;
            }
            if (string.IsNullOrWhiteSpace(_remoteQuery))
                _remoteMessage = "Enter a song, artist, or YouTube video link.";
            RequestViewListUpdate();
            _selectFirstRemoteResult = false;
            SetIndexTo(item => item is RemoteLibraryViewType { Track: not null });
        }

        private void ToggleDownloads()
        {
            if (_remoteQueueView && string.IsNullOrWhiteSpace(_remoteQuery))
            {
                _searchField.Focus();
                return;
            }
            StopRemotePreview();
            if (!_remoteQueueView) _resultsSelection = CurrentSelection?.StableId;
            _remoteQueueView = !_remoteQueueView;
            _needsNavigationSchemeRefresh = true;
            RequestViewListUpdate();
            if (_remoteQueueView || !SetIndexToStableId(_resultsSelection)) SelectedIndex = 0;
            UpdateSortInformationHeader();
        }

        private void OpenVideoOptions()
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList("YouTube Music");
            dialog.ClearButtons();
            dialog.BackAction = () => manager.TryClearDialog(dialog);
            void Add(string title, Action action) => dialog.AddNavigatableListButton(title, () =>
            {
                if (manager.TryClearDialog(dialog)) action();
            });
            Add(_remoteQueueView ? (string.IsNullOrWhiteSpace(_remoteQuery) ? "Search" : "Search results")
                : "Downloads", ToggleDownloads);
            Add(_remote.Queue.ImportsPaused ? "Resume downloads" : "Pause downloads", () =>
            {
                if (_remote.Queue.ImportsPaused) _remote.Queue.ResumeImports();
                else _remote.Queue.PauseImports();
                RemoteChanged();
            });
            if (!_remote.Settings.PreviewPermissionConfirmed && !_remote.Settings.DownloadPermissionConfirmed)
                Add("Enable song previews", () => ShowImportActions("YouTube previews",
                    "Enable short previews for media you are authorized to access.",
                    ("Enable previews", () => { _remote.Settings.PreviewPermissionConfirmed = true; _remote.Save(); RemoteChanged(); })));
            Add("Charting settings", OpenChartingSettings);
            Add("Local songs", CloseRemoteLibrary);
            Add("Back", () => { });
            dialog.SelectFirstListButton();
        }

        internal void OpenRemoteLibrary()
        {
            try
            {
                _remote ??= RemoteLibraryRuntime.Instance;
                _remote.Queue.Changed -= RemoteChanged;
                _remote.Queue.Changed += RemoteChanged;
                _localSelection = CaptureSelectionSnapshot();
                ClearPreview();
                _remoteQueueView = true;
                _remoteSource = true;
                _searchField.RemoteMode = true;
                _searchField.RestoreRemoteQuery(string.Empty);
                _remote.ActivateImports();
                _needsNavigationSchemeRefresh = true;
                RefreshPendingNavigation();
                UpdateSearch(true);
                SelectedIndex = 0;
                UpdateSortInformationHeader();
            }
            catch (Exception ex) { ReportImportError(ex); }
        }
        private void RemoteChanged() => Interlocked.Exchange(ref _remoteDirty, 1);
        private bool UpdateRemoteSearch(bool force)
        {
            if (!_remoteSource || MenuState != MenuState.Library) return false;
            _searchField.CommitRemoteQuery();
            var query = _searchField.FullSearchQuery;
            // An empty search browses saved songs and active imports without a network request.
            if (string.IsNullOrWhiteSpace(query))
            {
                _remoteSearchCancellation?.Cancel();
                _remoteQuery = string.Empty;
                _remoteContinuation = null;
                _remoteMessage = string.Empty;
                _remoteTracks.Clear();
                _remoteTrackIds.Clear();
                _selectFirstRemoteResult = false;
                if (!_remoteQueueView)
                {
                    StopRemotePreview();
                    _remoteQueueView = true;
                    _needsNavigationSchemeRefresh = true;
                }
                RequestViewListUpdate();
                return true;
            }
            if (query != _remoteQuery || force && !RemoteSearching && _remoteTracks.Count == 0)
            {
                StopRemotePreview();
                _remotePreviewWarmup?.Cancel();
                _lastRemotePreviewSelection = null;
                if (query != _remoteQuery && _remoteQueueView)
                {
                    _remoteQueueView = false;
                    _needsNavigationSchemeRefresh = true;
                }
                _selectFirstRemoteResult = false;
                _remoteQuery = query;
                _remoteTracks.Clear();
                _remoteTrackIds.Clear();
                _remoteContinuation = null;
                _remoteArtworkFailed.Clear();
                SearchRemote(false).Forget();
            }
            RequestViewListUpdate();
            return true;
        }
        private async UniTaskVoid SearchRemote(bool continuation)
        {
            if (continuation && (RemoteSearching || string.IsNullOrEmpty(_remoteContinuation))) return;
            // The previous request owns its source until its last await completes.
            _remoteSearchCancellation?.Cancel();
            using var cancel = _remoteSearchCancellation = new CancellationTokenSource();
            var query = _remoteQuery;
            var previousContinuation = continuation ? _remoteContinuation : null;
            _remotePageFailed = false;
            _remoteMessage = "Searching YouTube Music…";
            RemoteChanged();
            try
            {
                // Debounce typing only when it would send a new request.
                if (_remote.Search is not YouTubeMusicProvider provider ||
                    !provider.TryGetRecent(query, previousContinuation, out var page))
                {
                    if (!continuation) await UniTask.Delay(400, cancellationToken: cancel.Token);
                    page = await _remote.Search.Search(query, previousContinuation, cancel.Token);
                }
                cancel.Token.ThrowIfCancellationRequested();
                foreach (var track in page.Tracks)
                {
                    if (_remoteTrackIds.Add(track.VideoId))
                        _remoteTracks.Add(track);
                }
                _remoteContinuation = page.Continuation == previousContinuation ? null : page.Continuation;
                _selectFirstRemoteResult = !continuation && _remoteTracks.Count != 0;
                _remoteMessage = string.IsNullOrWhiteSpace(_remoteQuery) ? "Enter a song, artist, or YouTube video link." :
                    _remoteTracks.Count == 0 ? "No video results found." : "";
            }
            catch (Exception) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _remotePageFailed = continuation;
                _remoteMessage = "Search failed: " + ex.Message;
            }
            finally
            {
                if (_remoteSearchCancellation == cancel)
                {
                    _remoteSearchCancellation = null;
                    RemoteChanged();
                }
            }
        }
        private Sprite GetRemoteArtwork(RemoteTrack track)
        {
            if (_remoteArtwork.TryGetValue(track.Identity, out var artwork))
            {
                _remoteArtworkUse[track.Identity] = ++_remoteArtworkClock;
                return artwork;
            }
            // ViewObject requests icons for visible rows. Keep requests bounded and
            // coalesced, rather than downloading thumbnails for every accumulated page.
            if (_remoteArtworkPending.Count >= 8 || _remoteArtworkFailed.Contains(track.Identity) ||
                !_remoteArtworkPending.Add(track.Identity)) return null;
            if (_remoteArtworkCancellation == null || _remoteArtworkCancellation.IsCancellationRequested)
            {
                _remoteArtworkCancellation?.Dispose();
                _remoteArtworkCancellation = new CancellationTokenSource();
            }
            LoadRemoteArtwork(track, _remoteArtworkCancellation.Token).Forget();
            return null;
        }
        private async UniTaskVoid LoadRemoteArtwork(RemoteTrack track, CancellationToken token)
        {
            try
            {
                if (!Uri.TryCreate(track.ArtworkUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                    !(url.Host.EndsWith(".ytimg.com", StringComparison.Ordinal) || url.Host.EndsWith(".googleusercontent.com", StringComparison.Ordinal)))
                {
                    _remoteArtworkFailed.Add(track.Identity);
                    return;
                }
                using var request = UnityWebRequestTexture.GetTexture(url.AbsoluteUri, nonReadable: true);
                request.timeout = 15;
                await request.SendWebRequest().WithCancellation(token);
                token.ThrowIfCancellationRequested();
                var texture = DownloadHandlerTexture.GetContent(request);
                if (this == null || !isActiveAndEnabled) { Destroy(texture); return; }
                if (_remoteArtwork.Count >= 64)
                {
                    string oldest = null;
                    long oldestUse = long.MaxValue;
                    foreach (var pair in _remoteArtworkUse)
                    {
                        if (pair.Value >= oldestUse) continue;
                        oldest = pair.Key;
                        oldestUse = pair.Value;
                    }
                    var evicted = _remoteArtwork[oldest];
                    _remoteArtwork.Remove(oldest); _remoteArtworkUse.Remove(oldest);
                    Destroy(evicted.texture); Destroy(evicted);
                }
                _remoteArtwork[track.Identity] = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f));
                _remoteArtworkUse[track.Identity] = ++_remoteArtworkClock;
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!token.IsCancellationRequested) _remoteArtworkFailed.Add(track.Identity); }
            finally
            {
                _remoteArtworkPending.Remove(track.Identity);
                _remoteArtworkDirty = true;
            }
        }
        private List<ViewType> CreateRemoteViewList()
        {
            bool recovering = !_remote.Queue.Recovery.IsCompleted;
            var jobs = _remoteQueueView ? _remote.Queue.Snapshot() : null;
            int active = 0;
            var jobsByVideo = _remoteQueueView ? null : _remote.Queue.SearchJobs(_remoteTrackIds, out active);
            var list = new List<ViewType>(2 + (_remoteQueueView ? jobs.Length : _remoteTracks.Count));
            if (_remoteQueueView)
            {
                for (int i = jobs.Length - 1; i >= 0; i--)
                    list.Add(RemoteTrackRow(jobs[i].Track, jobs[i]));
                if (recovering)
                    list.Add(new RemoteLibraryViewType("recovery", "Checking saved downloads…", ""));
                else if (jobs.Length == 0)
                    list.Add(new RemoteLibraryViewType("empty", "No downloads yet", "Search for a song, artist or YouTube link", _searchField.Focus));
                return list;
            }

            var previewsEnabled = RemotePreviewsEnabled();
            foreach (var track in _remoteTracks)
            {
                jobsByVideo.TryGetValue(track.VideoId, out var job);
                list.Add(RemoteTrackRow(track, job, previewsEnabled && CanPreviewTrack(track, job)));
            }
            if (!string.IsNullOrEmpty(_remoteMessage))
            {
                bool searchFailed = !RemoteSearching && _remoteTracks.Count == 0 &&
                    _remoteMessage.StartsWith("Search failed", StringComparison.Ordinal);
                list.Add(new RemoteLibraryViewType("status", _remoteMessage, searchFailed ? "Select to retry" : "",
                    searchFailed ? () => SearchRemote(false).Forget() : null));
            }
            if (!string.IsNullOrEmpty(_remoteContinuation))
                list.Add(new RemoteLibraryViewType("more", RemoteSearching ? "Loading…" : "More videos",
                    _remotePageFailed ? "Select to retry this page" : "", () => SearchRemote(true).Forget()));
            return list;
        }

        private RemoteLibraryViewType RemoteTrackRow(RemoteTrack track, ImportJob job, bool previewAvailable = false)
        {
            bool cancellable = job != null && !CanRetry(job) && job.Stage is not (ImportStage.Completed or ImportStage.Registration);
            bool canStartPreview = job == null && previewAvailable;
            string status = job?.Stage switch
            {
                null when _remotePreviewTrack == track.Identity => _remotePreviewPlaying ? "Stop preview" : "Loading preview…",
                null when canStartPreview => "Preview",
                null => "Import",
                ImportStage.Queued => "Queued",
                ImportStage.Metadata => "Starting…",
                ImportStage.Acquisition => string.IsNullOrWhiteSpace(job.Detail) ? "Finding video files…" : job.Detail,
                ImportStage.Preparation => string.IsNullOrWhiteSpace(job.Detail) ? "Preparing media" : job.Detail,
                ImportStage.WaitingForChart => "Waiting to chart",
                ImportStage.ModelSetup => "Setting up " + ModelName(job),
                ImportStage.Generation => string.IsNullOrWhiteSpace(job.Detail) ? "Generating chart" : job.Detail,
                ImportStage.Packaging => "Saving song",
                ImportStage.Registration => "Adding to library",
                ImportStage.Completed => "Generated · Manage chart",
                ImportStage.Failed => "Failed · View details",
                ImportStage.Interrupted when job.ResumeOnOpen => "Paused",
                _ => "Retry",
            };
            if (cancellable) status = job.DiscardOnCancel ? "Cancelling…" : status + " · Cancel";
            if (job?.ShowsProgress == true) status = $"~{job.OverallPercent}% · {status}";
            if (job == null && _remotePreviewFailed && _remotePreviewSuppressed == track.Identity)
                status = "Preview unavailable · Retry";
            var duration = track.DurationSeconds > 0 ? TimeSpan.FromSeconds(track.DurationSeconds).ToString(@"m\:ss") : "";
            string metadata = string.IsNullOrWhiteSpace(track.Artist) ? "" : track.Artist;
            if (!string.IsNullOrWhiteSpace(track.Album) && track.Album != track.Artist)
                metadata = metadata.Length == 0 ? track.Album : metadata + " · " + track.Album;
            if (duration.Length != 0 && duration != track.Artist && duration != track.Album)
                metadata = metadata.Length == 0 ? duration : metadata + " · " + duration;
            var action = job?.Stage switch
            {
                null => "Menu.MusicLibrary.ImportSong",
                ImportStage.Completed => "Menu.MusicLibrary.Play",
                ImportStage.Failed => "Menu.MusicLibrary.ViewImportError",
                ImportStage.Cancelled or ImportStage.Interrupted => "Menu.MusicLibrary.RetryImport",
                _ => "Menu.MusicLibrary.ImportDetails"
            };
            return new RemoteLibraryViewType(track.Identity, job?.Stage == ImportStage.Completed ? "[AI] " + track.Title : track.Title, metadata,
                () => ActivateRemoteTrack(track), side: status, art: () => GetRemoteArtwork(track),
                secondaryAction: job?.Stage == ImportStage.Completed ? () => ManageRemoteSong(job) :
                    cancellable ? () => CancelRemoteImport(job) : canStartPreview ? () => ToggleRemotePreview(track) : null,
                track: track, job: job, actionLabel: action);
        }

        private void CancelRemoteImport(ImportJob job)
        {
            try { _remote.Queue.Cancel(job.Id, discard: job.UpdateOptions == null); }
            catch (Exception ex) { ReportImportError(ex); }
        }

        private static bool RemotePreviewsEnabled() =>
            !DialogManager.Instance.IsDialogShowing && !SettingsManager.Settings.CensorMatureContent.Value &&
            SettingsManager.Settings.PreviewVolume.Value > 0;

        private bool CanPreviewTrack(RemoteTrack track, ImportJob job)
        {
            var settings = _remote.Settings;
            return settings.PreviewPermissionConfirmed || settings.DownloadPermissionConfirmed ||
                job?.Stage == ImportStage.Completed || settings.LocalVideos.ContainsKey(track.Identity);
        }

        private bool CanRequestPreview(RemoteTrack track, ImportJob job) =>
            RemotePreviewsEnabled() && CanPreviewTrack(track, job) && _remote.Queue.CanPreview(track);

        private void ToggleRemotePreview(RemoteTrack track)
        {
            SetIndexToStableId("Remote:" + track.Identity);
            _lastRemotePreviewSelection = track.Identity;
            if (_remotePreviewTrack == track.Identity)
            {
                _remotePreviewSuppressed = track.Identity;
                StopRemotePreview();
                return;
            }
            if (CanRequestPreview(track, null))
            {
                _remotePreviewSuppressed = null;
                StartRemotePreview(track, null, delay: false);
            }
        }

        private void UpdateRemoteSelectionPreview()
        {
            var selection = _remoteSource && MenuState == MenuState.Library &&
                !DialogManager.Instance.IsDialogShowing ? CurrentSelection as RemoteLibraryViewType : null;
            var track = selection?.Track;
            var identity = selection?.TrackIdentity;
            if (identity == _lastRemotePreviewSelection) return;
            var previous = _lastRemotePreviewSelection;
            _lastRemotePreviewSelection = identity;
            if (_remotePreviewSuppressed == previous)
            {
                _remotePreviewSuppressed = null;
                _remotePreviewFailed = false;
            }
            StopRemotePreview();
            if (track != null && _remotePreviewSuppressed != track.Identity &&
                _remote.Settings.PreviewOnSelection && CanRequestPreview(track, selection.Job))
                StartRemotePreview(track, selection.Job, delay: true);
        }

        private void StartRemotePreview(RemoteTrack track, ImportJob job, bool delay)
        {
            StopRemotePreview();
            _remotePreviewFailed = false;
            _remotePreviewTrack = track.Identity;
            var cancellation = _remotePreview = new CancellationTokenSource();
            RemoteChanged();
            PlayRemotePreview(track, job, delay, cancellation).Forget();
            if (_remotePreviewWarmup == null && !_remoteQueueView)
            {
                for (int i = SelectedIndex + 1; i < ViewList.Count; i++)
                {
                    if (ViewList[i] is not RemoteLibraryViewType { Track: not null, Job: null } row) continue;
                    WarmRemotePreview(row.Track).Forget();
                    break;
                }
            }
        }

        private async UniTaskVoid WarmRemotePreview(RemoteTrack track)
        {
            var warmup = _remotePreviewWarmup = new CancellationTokenSource();
            try
            {
                await _remote.Media.WarmPreview(track, PathHelper.PersistentDataPath, warmup.Token);
            }
            catch (Exception) { /* A selected result still has its own playback error handling. */ }
            finally
            {
                if (_remotePreviewWarmup == warmup) _remotePreviewWarmup = null;
                warmup.Dispose();
            }
        }

        private async UniTaskVoid PlayRemotePreview(RemoteTrack track, ImportJob job, bool delay, CancellationTokenSource cancellation)
        {
            var token = cancellation.Token;
            try
            {
                if (delay) await UniTask.Delay(175, ignoreTimeScale: true, cancellationToken: token);
                if (!_remote.Queue.CanPreview(track)) return;
                var song = job?.Stage == ImportStage.Completed
                    ? FindRemoteSong(job.SongDirectory) : null;
                var volume = SettingsManager.Settings.PreviewVolume.Value;
                if (song != null)
                {
                    await _previewPlayer.StartPreview(song, volume, 1, 0, .5, false);
                    return;
                }

                var stream = _remotePreviewStream = GlobalAudioHandler.CreatePushStream(AuthorizedVideoAcquisition.PreviewSampleRate,
                    AuthorizedVideoAcquisition.PreviewChannels);
                stream.SetVolume(volume);
                const int bytesPerSecond = sizeof(float) * AuthorizedVideoAcquisition.PreviewChannels * AuthorizedVideoAcquisition.PreviewSampleRate;
                var requestTime = System.Diagnostics.Stopwatch.StartNew();
                double firstFrameAt = -1;
                int totalBytes = 0;
                var media = _remote.Media;
                var directory = PathHelper.PersistentDataPath;
                await Task.Run(() => media.StreamPreview(track, directory, (audio, count) =>
                {
                    token.ThrowIfCancellationRequested();
                    unsafe
                    {
                        fixed (byte* buffer = audio)
                            stream.Push((IntPtr)buffer, count);
                    }
                    totalBytes += count;
                    if (firstFrameAt >= 0) return;
                    firstFrameAt = requestTime.Elapsed.TotalSeconds;
                    UniTask.Post(() =>
                    {
                        if (_remotePreview != cancellation) return;
                        _remotePreviewPlaying = true;
                        RemoteChanged();
                        if (PreviewDiagnostics)
                            YargLogger.LogInfo($"Started YouTube Music preview for {track.Identity} at {firstFrameAt:F2}s");
                    });
                }, token), token);
                if (totalBytes == 0) throw new InvalidDataException("The preview stream contained no audio.");
                var remaining = totalBytes / (double)bytesPerSecond - (requestTime.Elapsed.TotalSeconds - firstFrameAt);
                if (remaining > 0)
                    await UniTask.Delay(TimeSpan.FromSeconds(remaining + .15), ignoreTimeScale: true, cancellationToken: token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    _remotePreviewFailed = true;
                    _remotePreviewSuppressed = track.Identity;
                    YargLogger.LogWarning($"Preview unavailable for {track.Identity}: {ex.Message}");
                }
            }
            finally
            {
                if (_remotePreview == cancellation)
                {
                    _remotePreview = null;
                    if (job?.Stage != ImportStage.Completed || token.IsCancellationRequested) StopRemotePreview();
                }
                cancellation.Dispose();
            }
        }

        private void StopRemotePreview()
        {
            var cancellation = _remotePreview;
            _remotePreview = null;
            cancellation?.Cancel();
            if (_remotePreviewTrack != null)
            {
                _ = _previewPlayer.StopPreview();
                RemoteChanged();
            }
            _remotePreviewTrack = null;
            _remotePreviewPlaying = false;
            _remotePreviewStream?.Dispose();
            _remotePreviewStream = null;
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) StopRemotePreview();
        }

        private static string ModelName(ImportJob job) => string.IsNullOrWhiteSpace(job.ModelLabel) ? "chart model" : job.ModelLabel;

        private static bool CanRetry(ImportJob job) => job.Stage is ImportStage.Failed or ImportStage.Cancelled or ImportStage.Interrupted;

        private void CloseRemoteLibrary()
        {
            StopRemotePreview();
            _remoteSource = false;
            _searchField.RemoteMode = false;
            _remotePreviewWarmup?.Cancel();
            _remotePlaybackView = null;
            _remoteQueueView = false;
            _needsNavigationSchemeRefresh = true;
            RefreshPendingNavigation();
            _remoteSearchCancellation?.Cancel();
            UpdateSearch(true);
            if (_localSelection is { } selection) RestoreSelectionSnapshot(selection);
            _localSelection = null;
            UpdateSortInformationHeader();
        }

        private void ActivateRemoteTrack(RemoteTrack track)
        {
            ClearPreview();
            StopRemotePreview();
            _remotePreviewSuppressed = track.Identity;
            _remotePreviewFailed = false;
            try
            {
                var job = _remote.Queue.FindByTrack(track);
                if (job?.Stage == ImportStage.Completed)
                {
                    PlayRemoteSong(job);
                    return;
                }
                if (job?.ShowsProgress == true)
                {
                    ShowRemoteImportProgress(job);
                    return;
                }
                if (job?.Stage == ImportStage.Failed)
                {
                    if (job.UpdateOptions != null)
                    {
                        ShowImportActions("Could not update chart", job.Error,
                            ("Retry", () => PrepareRemoteImport(track, job)), ("Edit settings and retry", () => EditFailedImport(job)), ("Play saved chart", () => PlayRemoteSong(job)),
                            ("Keep saved chart", () => _remote.Queue.KeepSavedChart(job.Id)));
                        return;
                    }
                    ShowImportActions("Could not import " + track.Title, job.Error,
                        ("Retry", () => PrepareRemoteImport(track, job)), ("Edit settings and retry", () => EditFailedImport(job)),
                        ("Remove failed import", () => _remote.Queue.Remove(job.Id)));
                    return;
                }
                if (job == null) ShowRemoteImportOptions(track, _remote.Settings.Generation.Copy(), _remote.Settings.VideoMaxHeight);
                else EditFailedImport(job);
            }
            catch (Exception ex) { ReportImportError(ex); }
        }

        private void ShowRemoteImportProgress(ImportJob initial)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage(SafeDialogText(initial.Track.Title), "Preparing progress details…");
            dialog.ClearButtons();
            dialog.BackAction = () => manager.TryClearDialog(dialog);
            if (initial.UpdateOptions != null)
            {
                var play = dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                {
                    if (!manager.TryClearDialog(dialog)) return;
                    try { PlayRemoteSong(_remote.Queue.FindByTrack(initial.Track) ?? initial); }
                    catch (Exception ex) { ReportImportError(ex); }
                });
                play.Text.text = "Play saved chart";
            }
            var cancel = dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, () =>
            {
                if (!manager.TryClearDialog(dialog)) return;
                var job = _remote.Queue.FindByTrack(initial.Track);
                if (job?.ShowsProgress == true && job.Stage != ImportStage.Registration)
                    CancelRemoteImport(job);
            });
            cancel.Text.text = initial.UpdateOptions == null ? "Cancel import" : "Cancel chart update";
            dialog.AddDialogButton("Menu.Common.Close", MenuData.Colors.BrightButton, () => manager.TryClearDialog(dialog));
            dialog.FocusDismiss();
            WatchImportProgress(initial.Track, dialog, cancel).Forget();
        }

        private async UniTaskVoid WatchImportProgress(RemoteTrack track, YARG.Menu.Dialogs.MessageDialog dialog, ColoredButton cancel)
        {
            string last = null;
            while (this != null && dialog != null && dialog.IsOpen)
            {
                var job = _remote.Queue.FindByTrack(track);
                if (job == null || !job.ShowsProgress || job.Stage == ImportStage.Registration || job.DiscardOnCancel)
                    cancel.DisableButton();
                if (job == null)
                {
                    dialog.Message.text = "Import removed.";
                    return;
                }

                bool published = job.Stage is ImportStage.Registration or ImportStage.Completed;
                bool saving = job.Stage == ImportStage.Packaging;
                bool finishedWork = published || saving;
                string Step(double fraction, bool active) => finishedWork || fraction >= 1 ? "Done" :
                    fraction > 0 || active ? "Working" : "Pending";
                string message = (job.ShowsProgress || job.Stage == ImportStage.Completed
                    ? "Estimated overall progress: " + job.OverallPercent + "%"
                    : "Import stopped") + "\n\n" +
                    (job.ReusesMedia ? "Reusing saved audio and video" :
                        Step(job.AcquisitionFraction, job.Stage == ImportStage.Acquisition) + " — Download original media\n" +
                        Step(job.PreparationFraction, job.Stage == ImportStage.Preparation) + " — Prepare audio and video") + "\n" +
                    Step(job.ChartFraction, job.Stage is ImportStage.Generation or ImportStage.ModelSetup or ImportStage.WaitingForChart) +
                        " — Model setup and chart generation\n" +
                    (published ? "Done" : saving ? "Working" : "Pending") + " — Save song\n" +
                    (job.Stage == ImportStage.Completed ? "Done" : published ? "Working" : "Pending") + " — Register in library\n\n" +
                    (job.Stage == ImportStage.Completed ? "Complete" :
                        CanRetry(job) ? job.Stage + (string.IsNullOrEmpty(job.Error) ? "" : ": " + job.Error) :
                        job.DiscardOnCancel ? "Cancelling…" :
                        string.IsNullOrWhiteSpace(job.Detail) ? job.Stage.ToString() : job.Detail);
                if (message != last)
                {
                    dialog.Message.text = SafeDialogText(message);
                    last = message;
                }
                if (!job.ShowsProgress)
                {
                    if (CanRetry(job))
                    {
                        var edit = dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                        {
                            if (!DialogManager.Instance.TryClearDialog(dialog)) return;
                            try { EditFailedImport(job); }
                            catch (Exception ex) { ReportImportError(ex); }
                        });
                        edit.Text.text = "Edit settings and retry";
                    }
                    return;
                }
                await UniTask.Delay(250, ignoreTimeScale: true);
            }
        }

        private void PlayRemoteSong(ImportJob job)
        {
            var song = FindRemoteSong(job.SongDirectory);
            if (song == null) throw new InvalidOperationException("The imported song is missing from the current library. Refresh your song folders.");
            _remotePlaybackView = new RemotePlaybackView
            {
                Mode = LibraryMode, Downloads = _remoteQueueView, Query = _remoteQuery,
                Continuation = _remoteContinuation, Tracks = _remoteTracks.ToArray(), SelectedIdentity = job.Track.Identity
            };
            new SongViewType(this, song).PrimaryButtonClick();
        }

        private CancellationTokenSource _localChartCancellation;

        internal void OpenSongChartActions(YARG.Core.Song.SongEntry song)
        {
            try
            {
                if (_localChartCancellation != null)
                {
                    ShowImportActions("Chart generation running", "Cancel the current generation before starting another.",
                        ("Cancel generation", () => _localChartCancellation?.Cancel()));
                    return;
                }
                _remote ??= RemoteLibraryRuntime.Instance;
                _remote.Queue.Changed -= RemoteChanged;
                _remote.Queue.Changed += RemoteChanged;
                if (!_remote.Queue.Recovery.IsCompleted)
                {
                    ShowImportActions("Checking saved songs", "Wait for import recovery before editing charts.");
                    return;
                }
                var managed = _remote.Queue.FindBySongDirectory(song.ActualLocation);
                if (managed != null)
                {
                    if (managed.Stage == ImportStage.Completed) ManageRemoteSong(managed);
                    else if (managed.UpdateOptions != null && CanRetry(managed))
                        ShowImportActions("Chart update failed", managed.Error,
                            ("Retry", () => PrepareRemoteImport(managed.Track, managed)),
                            ("Edit settings and retry", () => EditFailedImport(managed)),
                            ("Keep saved chart", () => _remote.Queue.KeepSavedChart(managed.Id)));
                    else ShowImportActions("Chart generation", "The saved chart can be played while its update is pending.");
                    return;
                }
                var available = LocalChartGeneration.Available(song);
                if (available.Length == 0)
                {
                    ShowImportActions("Chart generation unavailable",
                        "Only missing five-fret guitar difficulties or previously generated difficulties in unpacked notes.chart songs can be edited. Manual notes are never replaced.");
                    return;
                }
                var options = _remote.Settings.Generation.Copy();
                options.Instruments = new[] { "five-fret-guitar" };
                options.Difficulties = available.Where(level => LocalChartGeneration.SavedOptions(song, level) == null).ToArray();
                if (options.Difficulties.Length == 0)
                    options = LocalChartGeneration.SavedOptions(song, available[0]) ?? options;
                ShowLocalChartOptions(song, options);
            }
            catch (Exception ex) { ReportImportError(ex); }
        }

        private void ShowLocalChartOptions(YARG.Core.Song.SongEntry song, GenerationOptions options, int focus = 0)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(SafeDialogText("Chart difficulties · " + song.Name.Original));
            dialog.ClearButtons();
            var available = LocalChartGeneration.Available(song);
            var models = _remote.Plugins.Discover().Where(plugin => !_remote.Plugins.IsDisabled(plugin) && plugin.SupportsImportedChartSync)
                .SelectMany(plugin => SongManagerTab.ImportModels(plugin).Where(model =>
                    model.Instruments.Contains("five-fret-guitar")).Select(model => (Plugin: plugin, Model: model))).ToArray();
            var selected = models.FirstOrDefault(pair => pair.Plugin.Id == options.PluginId && pair.Model.Id == options.ModelId);
            if (selected.Model == null && models.Length != 0)
            {
                selected = models[0];
                options.SelectModel(selected.Plugin, selected.Model);
            }
            options.Instruments = new[] { "five-fret-guitar" };
            options.Difficulties = options.Difficulties.Intersect(available).ToArray();
            dialog.BackAction = () => manager.TryClearDialog(dialog);
            void Reopen() => ShowLocalChartOptions(song, options, focus);
            void Button(string label, Action action) => dialog.AddNavigatableListButton(SafeDialogText(label), () =>
            {
                focus = dialog.ListIndex;
                if (!manager.TryClearDialog(dialog)) return;
                try { action(); }
                catch (Exception ex) { ReportImportError(ex); }
            });
            if (selected.Model != null)
            {
                var model = selected.Model;
                options.Difficulties = options.Difficulties.Intersect(model.Difficulties).ToArray();
                if (options.Difficulties.Length > 0)
                    Button("Generate · " + string.Join(", ", options.Difficulties), () => ConfirmLocalGeneration(song, options.Copy(), selected.Plugin, model));
                Button("Model: " + model.Label, () =>
                    RemoteChartingOptionsMenu.Choose("Charting model", models.Select(pair => pair.Model.Label).ToArray(),
                        index => { options.SelectModel(models[index].Plugin, models[index].Model); Reopen(); }, Reopen));
                foreach (var level in available.Intersect(model.Difficulties))
                {
                    bool enabled = options.Difficulties.Contains(level);
                    bool generated = LocalChartGeneration.SavedOptions(song, level) != null;
                    Button((enabled ? "✓ " : "○ ") + level + (generated ? " · generated (replace)" : " · missing"), () =>
                    {
                        options.Difficulties = enabled ? options.Difficulties.Where(item => item != level).ToArray() :
                            options.Difficulties.Append(level).ToArray();
                        Reopen();
                    });
                    if (generated)
                        Button("Load saved " + level + " settings", () => ShowLocalChartOptions(song, LocalChartGeneration.SavedOptions(song, level)));
                }
                if (model.Devices.Length > 0)
                    Button("Device: " + RemoteChartingOptionsMenu.DeviceLabel(selected.Plugin, options.Device), () =>
                        RemoteChartingOptionsMenu.Choose("Inference device",
                            model.Devices.Select(device => RemoteChartingOptionsMenu.DeviceLabel(selected.Plugin, device)).ToArray(),
                            index => { options.Device = model.Devices[index]; Reopen(); }, Reopen));
                Button("Seed: " + options.SeedLabel, () => RemoteChartingOptionsMenu.EditSeed(options, () => { }, Reopen));
                if (model.AutochartOptionsVersion is 1 or 2)
                    Button("Advanced Autochart options", () => RemoteChartingOptionsMenu.EditAdvanced(options, model, () => { }, Reopen, importedTiming: true));
            }
            else Button("Updated Autochart adapter required", () => ShowImportActions("Autochart",
                "Launch the updated YARG build to install the bundled imported-sync adapter."));
            Button("Cancel", () => { });
            dialog.SelectFirstListButton(focus);
        }

        private void ConfirmLocalGeneration(YARG.Core.Song.SongEntry song, GenerationOptions options, PluginManifest plugin, ChartModel model)
        {
            options.ValidateFor(model);
            if (_remote.Plugins.IsDisabled(plugin)) throw new InvalidOperationException("Plugin is disabled. Enable it in Manage charting plugins.");
            bool trust = !_remote.Plugins.IsTrusted(plugin);
            bool license = plugin.CanInstallModelOnDemand && !_remote.Plugins.HasModelConsent(plugin, model);
            var message = "Fretformer generates the selected difficulties from your local audio using the original tempo map. " +
                "Manual difficulties, timing and audio are kept. An original chart backup is saved. Only previously generated difficulties may be replaced.";
            if (trust) message += "\n\nEnable " + plugin.Id + " only if you trust its executable code.";
            if (license) message += "\n\nModel license: " + model.License + ". " + model.Requirements;
            ShowImportActions("Generate chart difficulties?", message, ("Generate", () =>
            {
                if (trust) _remote.Plugins.TrustForGeneration(plugin);
                if (license) _remote.Plugins.AcceptModelLicense(plugin, model);
                if (trust || license) _remote.Save();
                RunLocalChartGeneration(song, options).Forget();
            }));
        }

        private async UniTaskVoid RunLocalChartGeneration(YARG.Core.Song.SongEntry song, GenerationOptions options)
        {
            if (_localChartCancellation != null) return;
            using var cancellation = new CancellationTokenSource();
            _localChartCancellation = cancellation;
            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage("Generating chart difficulties", SafeDialogText(song.Name.Original));
            dialog.ClearButtons();
            dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.CancelButton, () =>
            {
                cancellation.Cancel();
                dialog.Message.text = "Cancelling generation…";
            });
            dialog.FocusDismiss(cancellation.Cancel);
            var progress = new Progress<string>(message =>
            {
                if (!cancellation.IsCancellationRequested && dialog != null && dialog.gameObject.activeInHierarchy)
                    dialog.Message.text = SafeDialogText(message);
            });
            try
            {
                var runtime = _remote;
                var change = await Task.Run(() => LocalChartGeneration.Generate(song, options, runtime.Queue,
                    runtime.Settings, runtime.Plugins,
                    (stage, fraction) => ((IProgress<string>)progress).Report($"~{(int)Math.Floor(fraction * 100)}% · {stage}"),
                    cancellation.Token), cancellation.Token);
                if (dialog != null && dialog.gameObject.activeInHierarchy) manager.ClearDialog();
                YARG.Scores.ScoreContainer.ApplyChartChange(change);
                ToastManager.ToastSuccess("Generated difficulties saved");
                if (this != null && isActiveAndEnabled) RefreshSongs();
                else SetReload(MusicLibraryReloadState.Full);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (dialog != null && dialog.gameObject.activeInHierarchy) manager.ClearDialog();
            }
            catch (Exception ex)
            {
                if (dialog != null && dialog.gameObject.activeInHierarchy) manager.ClearDialog();
                ShowImportActions("Chart generation failed", ex.Message,
                    ("Edit settings and retry", () => ShowLocalChartOptions(song, options.Copy())));
            }
            finally { _localChartCancellation = null; }
        }

        private void ManageRemoteSong(ImportJob job)
        {
            StopRemotePreview();
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(SafeDialogText(job.Track.Title));
            dialog.ClearButtons();
            dialog.BackAction = () => manager.TryClearDialog(dialog);
            dialog.AddNavigatableListButton("Regenerate chart…", () =>
            {
                manager.ClearDialog();
                ShowRemoteImportOptions(job.Track, job.Options.Copy(), job.VideoMaxHeight, job);
            });
            foreach (var difficulty in _remote.Queue.AvailableDifficulties(job))
            {
                var label = char.ToUpperInvariant(difficulty[0]) + difficulty.Substring(1);
                dialog.AddNavigatableListButton("Add " + label, () =>
                {
                    manager.ClearDialog();
                    try { _remote.Queue.AddDifficulty(job.Id, difficulty); }
                    catch (Exception ex) { ReportImportError(ex); }
                });
            }
            dialog.AddNavigatableListButton("Remove download", () =>
            {
                manager.ClearDialog();
                ShowImportActions("Remove " + job.Track.Title, "This removes the generated song folder and its cached import.",
                    ("Remove", () => { _remote.Queue.Remove(job.Id); RefreshSongs(); }));
            });
            dialog.AddNavigatableListButton("Back", () => dialog.BackAction());
            dialog.SelectFirstListButton();
        }

        private void EditFailedImport(ImportJob job) =>
            ShowRemoteImportOptions(job.Track, (job.UpdateOptions ?? job.Options).Copy(), job.VideoMaxHeight, job, retry: true);

        private void ShowRemoteImportOptions(RemoteTrack track, GenerationOptions options, int height, ImportJob regenerate = null, bool retry = false, int focus = 0)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(SafeDialogText((retry ? "Retry " : regenerate == null ? "Import " : "Regenerate chart for ") + track.Title));
            dialog.ClearButtons();
            var models = _remote.Plugins.Discover().Where(plugin => !_remote.Plugins.IsDisabled(plugin)).SelectMany(plugin =>
                SongManagerTab.ImportModels(plugin).Select(model => (Plugin: plugin, Model: model))).ToArray();
            var selected = models.FirstOrDefault(pair => pair.Plugin.Id == options.PluginId && pair.Model.Id == options.ModelId);

            void Back() { if (retry && regenerate.Stage == ImportStage.Failed) ActivateRemoteTrack(track); else if (!retry && regenerate != null) ManageRemoteSong(regenerate); }
            dialog.BackAction = () => { if (manager.TryClearDialog(dialog)) Back(); };
            void Reopen() => ShowRemoteImportOptions(track, options, height, regenerate, retry, focus);
            void Button(string label, Action action) => dialog.AddNavigatableListButton(SafeDialogText(label), () =>
            {
                focus = dialog.ListIndex;
                if (!manager.TryClearDialog(dialog)) return;
                try { action(); }
                catch (Exception ex) { ReportImportError(ex); }
            });

            if (selected.Model != null)
                Button((retry ? "Retry · " : regenerate == null ? "Import now · " : "Regenerate · ") + string.Join(", ", options.Difficulties),
                    () =>
                    {
                        if (retry && regenerate.UpdateOptions == null && !Directory.Exists(regenerate.SongDirectory))
                            PrepareRemoteImport(track, regenerate, options);
                        else if (regenerate == null) PrepareRemoteImport(track, null, options, height);
                        else ShowImportActions("Replace generated chart?",
                            "This replaces the generated notes with the selected model, difficulties and settings. Audio and video are kept. The saved chart remains if generation fails.",
                            ("Regenerate", () => PrepareRemoteImport(track, regenerate, options, height, regenerateChart: !retry)));
                    });
            Button("Model: " + (selected.Model?.Label ?? "Select a charting model"), () =>
                RemoteChartingOptionsMenu.Choose("Charting model",
                    models.Select(pair => pair.Model.Label + (_remote.Plugins.IsTrusted(pair.Plugin) ? "" : " (requires trust)")).ToArray(),
                    index => { options.SelectModel(models[index].Plugin, models[index].Model); Reopen(); }, Reopen));

            if (selected.Model != null)
            {
                var model = selected.Model;
                foreach (var difficulty in model.Difficulties)
                {
                    bool enabled = options.Difficulties.Contains(difficulty);
                    Button((enabled ? "✓ " : "○ ") + difficulty, () =>
                    {
                        if (!enabled || options.Difficulties.Length > 1)
                            options.Difficulties = enabled ? options.Difficulties.Where(d => d != difficulty).ToArray() :
                                options.Difficulties.Append(difficulty).ToArray();
                        Reopen();
                    });
                }
                if (model.Instruments.Length > 1)
                    foreach (var instrument in model.Instruments)
                    {
                        bool enabled = options.Instruments.Contains(instrument);
                        Button((enabled ? "✓ " : "○ ") + instrument, () =>
                        {
                            if (!enabled || options.Instruments.Length > 1)
                                options.Instruments = enabled ? options.Instruments.Where(i => i != instrument).ToArray() :
                                    options.Instruments.Append(instrument).ToArray();
                            Reopen();
                        });
                    }
                if (model.Devices.Length > 0)
                    Button("Device: " + RemoteChartingOptionsMenu.DeviceLabel(selected.Plugin, options.Device), () =>
                        RemoteChartingOptionsMenu.Choose("Inference device", model.Devices.Select(device =>
                            RemoteChartingOptionsMenu.DeviceLabel(selected.Plugin, device)).ToArray(),
                            index => { options.Device = model.Devices[index]; Reopen(); }, Reopen));
                Button("Seed: " + options.SeedLabel, () => RemoteChartingOptionsMenu.EditSeed(options, () => { }, Reopen));
                if (model.AutochartOptionsVersion is 1 or 2)
                    Button("Advanced Autochart options", () => RemoteChartingOptionsMenu.EditAdvanced(options, model, () => { }, Reopen));
            }
            if (regenerate == null) Button("Video quality: " + height + "p", () =>
            {
                var heights = new[] { 480, 720, 1080, 1440, 2160 };
                RemoteChartingOptionsMenu.Choose("Maximum video height", heights.Select(h => h + "p").ToArray(),
                    index => { height = heights[index]; Reopen(); }, Reopen);
            });
            Button("Reset to saved defaults", () => ShowRemoteImportOptions(track, _remote.Settings.Generation.Copy(),
                regenerate?.VideoMaxHeight ?? _remote.Settings.VideoMaxHeight, regenerate, retry));
            Button("Cancel", Back);
            dialog.SelectFirstListButton(focus);
        }

        private void PrepareRemoteImport(RemoteTrack track, ImportJob job, GenerationOptions requestedOptions = null, int? videoHeight = null, bool regenerateChart = false)
        {
            var settings = _remote.Settings;
            var options = requestedOptions ?? job?.UpdateOptions ?? job?.Options ?? settings.Generation;
            var plugin = _remote.Plugins.Discover().FirstOrDefault(entry => entry.Id == options.PluginId)
                ?? throw new InvalidOperationException("The selected charting plugin is unavailable. Choose a plugin in Charting settings.");
            var model = plugin.Models.FirstOrDefault(entry => entry.Id == options.ModelId)
                ?? throw new InvalidOperationException("The selected model is unavailable. Choose a model in Charting settings.");
            options.ValidateFor(model);
            if (_remote.Plugins.IsDisabled(plugin)) throw new InvalidOperationException("Plugin is disabled. Enable it in Manage charting plugins.");
            bool needsTrust = !_remote.Plugins.IsTrusted(plugin);
            bool needsLicense = plugin.CanInstallModelOnDemand && !_remote.Plugins.HasModelConsent(plugin, model);
            bool needsDownload = !regenerateChart && job?.UpdateOptions == null &&
                !settings.DownloadPermissionConfirmed && !settings.LocalVideos.ContainsKey(track.Identity);

            void Start()
            {
                if (needsTrust) _remote.Plugins.TrustForGeneration(plugin);
                if (needsLicense) _remote.Plugins.AcceptModelLicense(plugin, model);
                if (needsDownload) settings.DownloadPermissionConfirmed = true;
                if (needsTrust || needsLicense || needsDownload) _remote.Save();
                if (job == null) _remote.Queue.Enqueue(track, options, videoHeight);
                else if (regenerateChart) _remote.Queue.Regenerate(job.Id, options);
                else if (requestedOptions != null) _remote.Queue.Retry(job.Id, options);
                else _remote.Queue.Retry(job.Id);
                _remote.Queue.ResumeImports();
                RemoteChanged();
            }

            if (!needsTrust && !needsLicense && !needsDownload)
            {
                Start();
                return;
            }

            var details = new List<string>();
            if (needsDownload) details.Add("Continue only if you have permission to download this video.");
            if (needsTrust) details.Add($"Enable {plugin.Id}. This plugin runs code on your computer. Continue if you trust it.");
            if (needsLicense) details.Add($"YARG will download {model.Label} ({model.License}) the first time it's needed. {model.Requirements}");
            ShowImportActions((regenerateChart || job?.UpdateOptions != null ? "Update chart for " : "Import ") + track.Title,
                string.Join("\n\n", details), ("Agree and continue", Start));
        }

        private static string NormalizeSongFolder(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

        private static YARG.Core.Song.SongEntry FindRemoteSong(string directory)
        {
            var folder = NormalizeSongFolder(directory);
            return SongContainer.UnfilteredSongs.FirstOrDefault(song => NormalizeSongFolder(song.SortBasedLocation) == folder);
        }

        private static void ReportImportError(Exception error)
        {
            YargLogger.LogException(error);
            DialogManager.Instance.ShowMessage("Could not start import", SafeDialogText(error.Message));
        }

        private static string SafeDialogText(string value) =>
            new string((value ?? "").Take(1400).ToArray()).Replace("<", "‹").Replace(">", "›");

        private static void ShowImportActions(string title, string message, params (string Label, Action Run)[] actions)
        {
            var manager = DialogManager.Instance;
            var dialog = manager.ShowMessage(SafeDialogText(title), SafeDialogText(message));
            dialog.ClearButtons();
            foreach (var (label, run) in actions)
            {
                var button = dialog.AddDialogButton("Menu.Common.Confirm", MenuData.Colors.ConfirmButton, () =>
                {
                    manager.ClearDialog();
                    try { run(); }
                    catch (Exception ex) { ReportImportError(ex); }
                });
                button.Text.text = label;
            }
            dialog.AddDialogButton("Menu.Common.Back", MenuData.Colors.CancelButton, manager.ClearDialog);
            dialog.FocusDismiss();
        }

        private static void OpenChartingSettings()
        {
            var menu = SettingsMenu.Instance;
            MenuManager.Instance.DisableCurrentMenu();
            menu.gameObject.SetActive(true);
            menu.SelectSection("SongManager", "RemoteCharting");
        }

        private void UpdateRemoteLibrary()
        {
            if (_remote == null) return;
            bool artworkDirty = _remoteArtworkDirty;
            _remoteArtworkDirty = false;
            if (Interlocked.Exchange(ref _remoteDirty, 0) != 0 && _remoteSource)
            {
                RequestViewListUpdate();
                if (_selectFirstRemoteResult && !_remoteQueueView)
                {
                    _selectFirstRemoteResult = false;
                    SetIndexTo(item => item is RemoteLibraryViewType { Track: not null });
                }
                UpdateSortInformationHeader();
            }
            else if (artworkDirty && _remoteSource)
            {
                RefreshVisibleIcons();
            }
            UpdateRemoteSelectionPreview();
            if (_remoteSource && !_remoteQueueView && !RemoteSearching && !_remotePageFailed && CurrentSelection is RemoteLibraryViewType row && row.StableId == "Remote:more")
                SearchRemote(true).Forget();
            // A newly published package can register on the next frame. Keep the
            // periodic check for recovered jobs and the retry delay after a failed scan.
            int revision = _remote.Queue.RegistrationRevision;
            if (!_remoteRegistering && _remote.Queue.Recovery.IsCompleted &&
                (revision != _remoteRegistrationRevision || Time.unscaledTime >= _remoteRegistrationRetryAt))
            {
                _remoteRegistrationRevision = revision;
                _remoteRegistrationRetryAt = Time.unscaledTime + 1f;
                var waiting = _remote.Queue.PendingRegistration();
                if (waiting.Length > 0)
                    RegisterRemoteSongs(waiting).Forget();
            }
        }
        private async UniTaskVoid RegisterRemoteSongs(ImportJob[] waiting)
        {
            _remoteRegistering = true;
            _remoteRegistrationRetryAt = Time.unscaledTime + 30f;
            try
            {
                await SongContainer.RunRefresh(false);
                var folders = new HashSet<string>(waiting.Select(job => NormalizeSongFolder(job.SongDirectory)), StringComparer.Ordinal);
                foreach (var song in SongContainer.UnfilteredSongs)
                {
                    folders.Remove(NormalizeSongFolder(song.SortBasedLocation));
                    if (folders.Count == 0) break;
                }
                foreach (var job in waiting)
                {
                    if (!folders.Contains(NormalizeSongFolder(job.SongDirectory)))
                    {
                        YARG.Scores.ScoreContainer.ApplyChartChange(job.ScoreChange);
                        _remote.Queue.MarkRegistered(job.Id);
                    }
                    else
                    {
                        _remoteMessage = "YARG scanner rejected imported song: " + job.Track.Title + ". See badsongs.txt in the settings folder.";
                        _remote.Queue.MarkRegistrationFailed(job.Id, _remoteMessage);
                        YargLogger.LogError(_remoteMessage);
                    }
                }
                if (this != null && isActiveAndEnabled)
                {
                    YARG.Menu.Filters.FiltersMenu.RefreshActiveFilterPredicate();
                    // A scan replaces SongEntry instances. Refresh also invalidates the
                    // local search cache, including an empty pre-import library.
                    Refresh(false);
                }
                _remoteRegistrationRetryAt = 0;
            }
            catch (Exception ex)
            {
                _remoteMessage = "Library registration failed: " + ex.Message;
                foreach (var job in waiting) _remote.Queue.MarkRegistrationFailed(job.Id, _remoteMessage);
                YargLogger.LogException(ex, "Remote song library registration failed.");
            }
            finally { _remoteRegistering = false; RemoteChanged(); }
        }
        private string RestoreRemotePlaybackView()
        {
            var view = _remotePlaybackView;
            if (view == null || view.Mode != LibraryMode) return null;
            _remotePlaybackView = null;
            _remote ??= RemoteLibraryRuntime.Instance;
            MenuState = MenuState.Library;
            SelectedPlaylist = null;
            _remoteSource = true;
            _remoteQueueView = view.Downloads;
            _remoteQuery = view.Query;
            _remoteContinuation = view.Continuation;
            _remoteTracks.Clear();
            _remoteTracks.AddRange(view.Tracks);
            _remoteTrackIds.Clear();
            foreach (var track in view.Tracks)
                _remoteTrackIds.Add(track.VideoId);
            _remoteMessage = "";
            _selectFirstRemoteResult = false;
            _searchField.RemoteMode = true;
            _searchField.RestoreRemoteQuery(view.Query);
            if (PreviewDiagnostics) YargLogger.LogInfo($"Restored YouTube Music {(view.Downloads ? "downloads" : "search")} selection {view.SelectedIdentity}");
            return "Remote:" + view.SelectedIdentity;
        }

        private void EnableRemoteLibrary()
        {
            _remote ??= RemoteLibraryRuntime.Existing;
            if (_remote == null) return;
            _remote.Queue.Changed -= RemoteChanged;
            _remote.Queue.Changed += RemoteChanged;
            if (_remoteSource) _remote.ActivateImports();
            RemoteChanged();
        }
        private void DisableRemoteLibrary()
        {
            StopRemotePreview();
            _remotePreviewWarmup?.Cancel();
            _remoteSearchCancellation?.Cancel();
            _remoteArtworkCancellation?.Cancel();
            if (_remote != null)
            {
                _remote.Queue.Changed -= RemoteChanged;
            }
            _localChartCancellation?.Cancel();
            foreach (var art in _remoteArtwork.Values) { Destroy(art.texture); Destroy(art); }
            _remoteArtwork.Clear(); _remoteArtworkUse.Clear(); _remoteArtworkFailed.Clear();
        }
    }
}
