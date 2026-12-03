using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using YARG.Core.Audio;
using YARG.Core.Logging;
using YARG.Helpers;
using YARG.Menu.Data;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.RemoteLibrary;
using YARG.Settings;
using YARG.Song;

namespace YARG.Menu.MusicLibrary
{
    public sealed class RemoteLibraryViewType : ViewType
    {
        private readonly string _id, _primary, _secondary, _side;
        private readonly Action _action;
        private readonly Action _secondaryAction;
        private readonly Func<Sprite> _art;
        public Action<bool> Hover { get; }
        public RemoteTrack Track { get; }
        public string ActionLabel { get; }
        public override BackgroundType Background => BackgroundType.Normal;
        public override string StableId => "Remote:" + _id;
        public RemoteLibraryViewType(string id, string primary, string secondary, Action action = null,
            string side = "", Func<Sprite> art = null, Action<bool> hover = null, Action secondaryAction = null,
            RemoteTrack track = null, string actionLabel = null)
        {
            _id = id; _primary = Clean(primary); _secondary = Clean(secondary); _side = Clean(side);
            _action = action; _art = art; Hover = hover; _secondaryAction = secondaryAction; Track = track;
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
        private bool _remoteSource, _remoteSearching, _remotePageFailed, _remoteRegistering, _remoteQueueView;
        private string _remoteQuery = "", _remoteContinuation, _remoteMessage = "";
        private int _remoteDirty;
        private float _remoteRegistrationRetryAt;
        private CancellationTokenSource _remoteSearchCancellation;
        private readonly List<RemoteTrack> _remoteTracks = new List<RemoteTrack>();
        private readonly Dictionary<string, Sprite> _remoteArtwork = new Dictionary<string, Sprite>();
        private readonly Dictionary<string, long> _remoteArtworkUse = new Dictionary<string, long>();
        private readonly HashSet<string> _remoteArtworkPending = new HashSet<string>();
        private readonly HashSet<string> _remoteArtworkFailed = new HashSet<string>();
        private CancellationTokenSource _remoteArtworkCancellation;
        private long _remoteArtworkClock;
        private RemoteLibraryRuntime _remote;
        private CancellationTokenSource _remotePreview;
        private string _remotePreviewTrack;
        private string _remotePreviewSuppressed;
        private bool _remoteExplicitPreview, _remotePreviewPlaying, _remotePreviewFailed;
        private PushStream _remotePreviewStream;
        private readonly List<RaycastResult> _remotePointerHits = new List<RaycastResult>();
        private SongView _remoteHoveredRow;
        private RemoteLibraryViewType _remoteHoveredTrack;
        private float _remoteNextHoverCheck;
        private static readonly bool PreviewDiagnostics = Environment.GetEnvironmentVariable("YARG_PREVIEW_DIAGNOSTICS") == "1";
        private Vector2 _lastLoggedPreviewPointer = new Vector2(-1, -1);
        private void OpenRemoteLibrary()
        {
            try
            {
                _remote ??= RemoteLibraryRuntime.Instance;
                _remote.Queue.Changed -= RemoteChanged;
                _remote.Queue.Changed += RemoteChanged;
                ClearPreview();
                _remoteQueueView = false;
                _remoteSource = true;
                _needsNavigationSchemeRefresh = true;
                UpdateSearch(true);
            }
            catch (Exception ex) { _remoteMessage = ex.Message; YargLogger.LogException(ex); }
        }
        private void RemoteChanged() => Interlocked.Exchange(ref _remoteDirty, 1);
        private bool UpdateRemoteSearch(bool force)
        {
            if (!_remoteSource || MenuState != MenuState.Library) return false;
            _searchField.CommitRemoteQuery();
            var query = _searchField.FullSearchQuery;
            if (query != _remoteQuery || force && _remoteTracks.Count == 0)
            {
                StopRemotePreview();
                if (query != _remoteQuery) _remoteQueueView = false;
                _remoteQuery = query;
                _remoteTracks.Clear(); _remoteContinuation = null; _remoteArtworkFailed.Clear();
                SearchRemote(false).Forget();
            }
            RequestViewListUpdate();
            return true;
        }
        private async UniTaskVoid SearchRemote(bool continuation)
        {
            if (continuation && (_remoteSearching || string.IsNullOrEmpty(_remoteContinuation))) return;
            _remoteSearchCancellation?.Cancel(); _remoteSearchCancellation?.Dispose();
            var cancel = _remoteSearchCancellation = new CancellationTokenSource();
            var previousContinuation = continuation ? _remoteContinuation : null;
            _remotePageFailed = false;
            _remoteSearching = true; _remoteMessage = "Searching YouTube Music…";
            RemoteChanged();
            try
            {
                if (!continuation) await UniTask.Delay(400, cancellationToken: cancel.Token);
                var page = await _remote.Search.Search(_remoteQuery, previousContinuation, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                foreach (var track in page.Tracks)
                {
                    if (_remoteTracks.Any(t => t.Identity == track.Identity)) continue;
                    _remoteTracks.Add(track);
                }
                _remoteContinuation = page.Continuation == previousContinuation ? null : page.Continuation;
                _remoteMessage = string.IsNullOrWhiteSpace(_remoteQuery) ? "Enter a song or artist in the existing search field." :
                    _remoteTracks.Count == 0 ? "No video results found." : "";
            }
            catch (Exception) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _remotePageFailed = continuation;
                _remoteMessage = "Search failed: " + ex.Message;
            }
            finally { if (_remoteSearchCancellation == cancel) { _remoteSearching = false; RemoteChanged(); } }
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
                using var request = UnityWebRequestTexture.GetTexture(url.AbsoluteUri);
                request.timeout = 15;
                await request.SendWebRequest().WithCancellation(token);
                token.ThrowIfCancellationRequested();
                var texture = DownloadHandlerTexture.GetContent(request);
                if (this == null || !isActiveAndEnabled) { Destroy(texture); return; }
                if (_remoteArtwork.Count >= 64)
                {
                    var oldest = _remoteArtworkUse.OrderBy(pair => pair.Value).First().Key;
                    var evicted = _remoteArtwork[oldest];
                    _remoteArtwork.Remove(oldest); _remoteArtworkUse.Remove(oldest);
                    Destroy(evicted.texture); Destroy(evicted);
                }
                _remoteArtwork[track.Identity] = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f));
                _remoteArtworkUse[track.Identity] = ++_remoteArtworkClock;
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!token.IsCancellationRequested) _remoteArtworkFailed.Add(track.Identity); }
            finally { _remoteArtworkPending.Remove(track.Identity); RemoteChanged(); }
        }
        private List<ViewType> CreateRemoteViewList()
        {
            var jobs = _remote.Queue.Snapshot();
            var jobsByTrack = jobs.ToDictionary(job => job.Track.Identity);
            var active = jobs.Count(job => job.Stage != ImportStage.Completed && !CanRetry(job));
            var list = new List<ViewType>
            {
                new RemoteLibraryViewType("local", "← Local songs", "", CloseRemoteLibrary),
                new RemoteLibraryViewType("queue", _remoteQueueView ? "Back to YouTube Music" : "Downloads" +
                    (active > 0 ? $" ({active})" : ""), "", () =>
                    { StopRemotePreview(); _remoteQueueView = !_remoteQueueView; RequestViewListUpdate(); }),
            };

            if (_remoteQueueView)
            {
                list.Add(new RemoteLibraryViewType("manage", "Charting settings", "", OpenChartingSettings));
                foreach (var job in jobs.Reverse())
                    list.Add(RemoteTrackRow(job.Track, job));
                if (jobs.Length == 0) list.Add(new RemoteLibraryViewType("empty", "No downloads yet", ""));
                return list;
            }

            foreach (var track in _remoteTracks)
            {
                jobsByTrack.TryGetValue(track.Identity, out var job);
                list.Add(RemoteTrackRow(track, job));
            }
            if (!string.IsNullOrEmpty(_remoteMessage))
            {
                bool searchFailed = !_remoteSearching && _remoteTracks.Count == 0 &&
                    _remoteMessage.StartsWith("Search failed", StringComparison.Ordinal);
                list.Add(new RemoteLibraryViewType("status", _remoteMessage, searchFailed ? "Select to retry" : "",
                    searchFailed ? () => SearchRemote(false).Forget() : null));
            }
            if (!string.IsNullOrEmpty(_remoteContinuation))
                list.Add(new RemoteLibraryViewType("more", _remoteSearching ? "Loading…" : "More videos",
                    _remotePageFailed ? "Select to retry this page" : "", () => SearchRemote(true).Forget()));
            if (!_remote.Settings.PreviewPermissionConfirmed && !_remote.Settings.DownloadPermissionConfirmed)
                list.Add(new RemoteLibraryViewType("previews", "Enable hover previews", "Play a short sample of the selected video",
                    () => ShowImportActions("YouTube previews", "Enable short previews for media you are authorized to access.",
                        ("Enable previews", () => { _remote.Settings.PreviewPermissionConfirmed = true; _remote.Save(); RemoteChanged(); }))));
            return list;
        }

        private RemoteLibraryViewType RemoteTrackRow(RemoteTrack track, ImportJob job)
        {
            bool cancellable = job != null && !CanRetry(job) && job.Stage is not (ImportStage.Completed or ImportStage.Registration);
            bool canStartPreview = job == null && CanRequestPreview(track, job);
            string status = job?.Stage switch
            {
                null when _remotePreviewTrack == track.Identity => _remotePreviewPlaying ? "Stop preview" : "Loading preview…",
                null when canStartPreview => "Preview",
                null => "Import",
                ImportStage.Queued => "Queued",
                ImportStage.Metadata => "Starting…",
                ImportStage.Acquisition => string.IsNullOrWhiteSpace(job.Detail) ? "Finding video files…" : job.Detail,
                ImportStage.Preparation => "Preparing media",
                ImportStage.WaitingForChart => "Waiting to chart",
                ImportStage.ModelSetup => "Setting up " + ModelName(job),
                ImportStage.Generation => "Generating chart",
                ImportStage.Packaging => "Saving song",
                ImportStage.Registration => "Adding to library",
                ImportStage.Completed => "Ready · Manage chart",
                ImportStage.Failed => "Failed · View details",
                _ => "Retry",
            };
            if (job?.Progress > 0 && job.Stage != ImportStage.Completed && !CanRetry(job))
                status += $" {job.Progress:P0}";
            if (cancellable) status = job.DiscardOnCancel ? "Cancelling…" : status + " · Cancel";
            if (job == null && _remotePreviewFailed && _remotePreviewSuppressed == track.Identity)
                status = "Preview unavailable · Retry";
            var duration = track.DurationSeconds > 0 ? TimeSpan.FromSeconds(track.DurationSeconds).ToString(@"m\:ss") : "";
            var metadata = string.Join(" · ", new[] { track.Artist, track.Album, duration }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
            var action = job?.Stage switch
            {
                null => "Import song",
                ImportStage.Completed => "Play song",
                ImportStage.Failed => "View import error",
                ImportStage.Cancelled or ImportStage.Interrupted => "Retry import",
                _ => "Import details"
            };
            return new RemoteLibraryViewType(track.Identity, track.Title, metadata,
                () => ActivateRemoteTrack(track), side: status, art: () => GetRemoteArtwork(track),
                hover: entered => HoverRemoteTrack(track, job, entered),
                secondaryAction: job?.Stage == ImportStage.Completed ? () => ManageRemoteSong(job) :
                    cancellable ? () => CancelRemoteImport(job) : canStartPreview ? () => ToggleRemotePreview(track) : null,
                track: track, actionLabel: action);
        }

        private void CancelRemoteImport(ImportJob job)
        {
            try { _remote.Queue.Cancel(job.Id, discard: job.UpdateOptions == null); }
            catch (Exception ex) { ReportImportError(ex); }
        }

        private bool CanRequestPreview(RemoteTrack track, ImportJob job)
        {
            var settings = _remote.Settings;
            return !DialogManager.Instance.IsDialogShowing && !SettingsManager.Settings.CensorMatureContent.Value &&
                SettingsManager.Settings.PreviewVolume.Value > 0 && _remote.Queue.CanPreview(track.Identity) &&
                (settings.PreviewPermissionConfirmed || settings.DownloadPermissionConfirmed ||
                    job?.Stage == ImportStage.Completed || settings.LocalVideos.ContainsKey(track.Identity));
        }

        private void ToggleRemotePreview(RemoteTrack track)
        {
            if (_remotePreviewTrack == track.Identity)
            {
                if (_remoteExplicitPreview || _remotePreviewPlaying)
                {
                    _remotePreviewSuppressed = track.Identity;
                    StopRemotePreview();
                }
                else _remoteExplicitPreview = true;
                return;
            }
            if (CanRequestPreview(track, null)) StartRemotePreview(track, null, explicitRequest: true);
        }

        private void HoverRemoteTrack(RemoteTrack track, ImportJob job, bool entered)
        {
            if (!entered)
            {
                if (!_remoteExplicitPreview && _remotePreviewTrack == track.Identity) StopRemotePreview();
                if (_remotePreviewSuppressed == track.Identity)
                {
                    _remotePreviewSuppressed = null;
                    _remotePreviewFailed = false;
                    RemoteChanged();
                }
                return;
            }
            if (_remoteExplicitPreview || _remotePreviewSuppressed == track.Identity ||
                !_remote.Settings.PreviewOnHover || !CanRequestPreview(track, job)) return;
            StartRemotePreview(track, job, explicitRequest: false);
        }

        private void StartRemotePreview(RemoteTrack track, ImportJob job, bool explicitRequest)
        {
            StopRemotePreview();
            _remotePreviewFailed = false;
            _remoteExplicitPreview = explicitRequest;
            _remotePreviewTrack = track.Identity;
            var cancellation = _remotePreview = new CancellationTokenSource();
            RemoteChanged();
            PlayRemotePreview(track, job, cancellation).Forget();
        }

        private async UniTaskVoid PlayRemotePreview(RemoteTrack track, ImportJob job, CancellationTokenSource cancellation)
        {
            var token = cancellation.Token;
            string scratch = null;
            try
            {
                if (!_remoteExplicitPreview) await UniTask.Delay(650, ignoreTimeScale: true, cancellationToken: token);
                if (!_remote.Queue.CanPreview(track.Identity)) return;
                var song = job?.Stage == ImportStage.Completed
                    ? SongContainer.UnfilteredSongs.FirstOrDefault(entry => SameSongFolder(entry.SortBasedLocation, job.SongDirectory)) : null;
                var volume = SettingsManager.Settings.PreviewVolume.Value;
                if (song != null)
                {
                    await _previewPlayer.StartPreview(song, volume, 1, 0, .5, false);
                    return;
                }

                scratch = Path.Combine(Application.temporaryCachePath, "YargPreview-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                await _remote.Media.PreparePreview(track, scratch, token);
                token.ThrowIfCancellationRequested();
                var audio = await File.ReadAllBytesAsync(Path.Combine(scratch, "preview.pcm"), token);
                token.ThrowIfCancellationRequested();
                if (!_remote.Queue.CanPreview(track.Identity)) return;
                if (audio.Length == 0 || audio.Length % (sizeof(float) * AuthorizedVideoAcquisition.PreviewChannels) != 0)
                    throw new InvalidDataException("The preview file contains no usable samples.");
                _remotePreviewStream = GlobalAudioHandler.CreatePushStream(AuthorizedVideoAcquisition.PreviewSampleRate,
                    AuthorizedVideoAcquisition.PreviewChannels);
                _remotePreviewStream.SetVolume(volume);
                var buffer = GCHandle.Alloc(audio, GCHandleType.Pinned);
                try
                {
                    _remotePreviewStream.Push(buffer.AddrOfPinnedObject(), audio.Length);
                }
                finally { buffer.Free(); }
                _remotePreviewPlaying = true;
                RemoteChanged();
                if (PreviewDiagnostics) YargLogger.LogInfo("Started YouTube Music preview for " + track.Identity);
                var seconds = (double)audio.Length / (sizeof(float) * AuthorizedVideoAcquisition.PreviewChannels * AuthorizedVideoAcquisition.PreviewSampleRate);
                await UniTask.Delay(TimeSpan.FromSeconds(seconds + .1), ignoreTimeScale: true, cancellationToken: token);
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
                if (scratch != null)
                {
                    try { Directory.Delete(scratch, true); }
                    catch (IOException) { }
                }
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
            if (_remotePreviewTrack != null) _ = _previewPlayer.StopPreview();
            if (_remotePreviewTrack != null) RemoteChanged();
            _remotePreviewTrack = null;
            _remoteExplicitPreview = false;
            _remotePreviewPlaying = false;
            _remotePreviewStream?.Dispose();
            _remotePreviewStream = null;
        }

        private void UpdateRemoteHover()
        {
            if (Time.unscaledTime < _remoteNextHoverCheck) return;
            _remoteNextHoverCheck = Time.unscaledTime + .12f;
            SongView row = null;
            var eventSystem = EventSystem.current;
            if (_remoteSource && MenuState == MenuState.Library && !DialogManager.Instance.IsDialogShowing &&
                eventSystem != null && Mouse.current != null)
            {
                var pointer = new PointerEventData(eventSystem) { position = Mouse.current.position.ReadValue() };
                eventSystem.RaycastAll(pointer, _remotePointerHits);
                if (_remotePointerHits.Count != 0)
                    row = _remotePointerHits[0].gameObject.GetComponentInParent<SongView>();
                if (PreviewDiagnostics && _lastLoggedPreviewPointer != pointer.position)
                {
                    _lastLoggedPreviewPointer = pointer.position;
                    var hit = _remotePointerHits.Count == 0 ? "none" : _remotePointerHits[0].gameObject.name;
                    YargLogger.LogInfo($"Preview pointer {pointer.position}, UI hit {hit}, track {row?.RemoteTrackView?.Track?.Identity}");
                }
                _remotePointerHits.Clear();
            }
            var track = row?.RemoteTrackView;
            if (track?.Hover == null) { row = null; track = null; }
            if (_remoteHoveredRow == row && _remoteHoveredTrack?.StableId == track?.StableId) return;
            ClearRemoteHover();
            if (row == null) return;
            _remoteHoveredRow = row;
            _remoteHoveredTrack = track;
            row.SetRemoteHover(true);
            track.Hover(true);
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) { ClearRemoteHover(); StopRemotePreview(); }
        }

        private void ClearRemoteHover()
        {
            _remoteHoveredRow?.SetRemoteHover(false);
            _remoteHoveredTrack?.Hover(false);
            _remoteHoveredRow = null;
            _remoteHoveredTrack = null;
        }

        private static string ModelName(ImportJob job) => string.IsNullOrWhiteSpace(job.ModelLabel) ? "chart model" : job.ModelLabel;

        private static bool CanRetry(ImportJob job) => job.Stage is ImportStage.Failed or ImportStage.Cancelled or ImportStage.Interrupted;

        private void CloseRemoteLibrary()
        {
            StopRemotePreview();
            _remoteSource = false;
            _remoteQueueView = false;
            ClearRemoteHover();
            _needsNavigationSchemeRefresh = true;
            _remoteSearchCancellation?.Cancel();
            UpdateSearch(true);
        }

        private void ActivateRemoteTrack(RemoteTrack track)
        {
            ClearPreview();
            StopRemotePreview();
            _remotePreviewSuppressed = track.Identity;
            _remotePreviewFailed = false;
            try
            {
                var job = _remote.Queue.Snapshot().FirstOrDefault(item => item.Track.Identity == track.Identity);
                if (job?.Stage == ImportStage.Completed)
                {
                    PlayRemoteSong(job);
                    return;
                }
                if (job != null && !CanRetry(job))
                {
                    if (job.UpdateOptions != null)
                    {
                        ShowImportActions(track.Title, "YARG is updating your chart. You can still play the saved version.",
                            ("Play saved chart", () => PlayRemoteSong(job)));
                        return;
                    }
                    return;
                }
                if (job?.Stage == ImportStage.Failed)
                {
                    if (job.UpdateOptions != null)
                    {
                        ShowImportActions("Could not add difficulty", job.Error,
                            ("Retry", () => PrepareRemoteImport(track, job)), ("Play saved chart", () => PlayRemoteSong(job)));
                        return;
                    }
                    ShowImportActions("Could not import " + track.Title, job.Error,
                        ("Retry", () => PrepareRemoteImport(track, job)),
                        ("Remove failed import", () => _remote.Queue.Remove(job.Id)));
                    return;
                }
                PrepareRemoteImport(track, job);
            }
            catch (Exception ex) { ReportImportError(ex); }
        }

        private void PlayRemoteSong(ImportJob job)
        {
            var song = SongContainer.UnfilteredSongs.FirstOrDefault(entry => SameSongFolder(entry.SortBasedLocation, job.SongDirectory));
            if (song == null) throw new InvalidOperationException("The imported song is missing from the current library. Refresh your song folders.");
            new SongViewType(this, song).PrimaryButtonClick();
        }

        private void ManageRemoteSong(ImportJob job)
        {
            StopRemotePreview();
            var manager = DialogManager.Instance;
            var dialog = manager.ShowList(SafeDialogText(job.Track.Title));
            foreach (var difficulty in _remote.Queue.AvailableDifficulties(job))
            {
                var label = char.ToUpperInvariant(difficulty[0]) + difficulty.Substring(1);
                dialog.AddListButton("Add " + label, () =>
                {
                    manager.ClearDialog();
                    try { _remote.Queue.AddDifficulty(job.Id, difficulty); }
                    catch (Exception ex) { ReportImportError(ex); }
                }, false);
            }
            dialog.AddListButton("Remove download", () =>
            {
                manager.ClearDialog();
                ShowImportActions("Remove " + job.Track.Title, "This removes the generated song folder and its cached import.",
                    ("Remove", () => { _remote.Queue.Remove(job.Id); RefreshSongs(); }));
            }, false);
        }

        private void PrepareRemoteImport(RemoteTrack track, ImportJob job)
        {
            var settings = _remote.Settings;
            var options = job?.Options ?? settings.Generation;
            var plugin = _remote.Plugins.Discover().FirstOrDefault(entry => entry.Id == options.PluginId)
                ?? throw new InvalidOperationException("The selected charting plugin is unavailable. Choose a plugin in Charting settings.");
            var model = plugin.Models.FirstOrDefault(entry => entry.Id == options.ModelId)
                ?? throw new InvalidOperationException("The selected model is unavailable. Choose a model in Charting settings.");
            bool needsTrust = !_remote.Plugins.IsTrusted(plugin);
            bool needsLicense = plugin.CanInstallModelOnDemand && !_remote.Plugins.HasModelConsent(plugin, model);
            bool needsDownload = !settings.DownloadPermissionConfirmed && !settings.LocalVideos.ContainsKey(track.Identity);

            void Start()
            {
                if (needsTrust) _remote.Plugins.SetTrust(plugin, true);
                if (needsLicense) _remote.Plugins.AcceptModelLicense(plugin, model);
                if (needsDownload) settings.DownloadPermissionConfirmed = true;
                if (needsTrust || needsLicense || needsDownload) _remote.Save();
                if (job == null) _remote.Queue.Enqueue(track);
                else _remote.Queue.Retry(job.Id);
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
            ShowImportActions("Import " + track.Title, string.Join("\n\n", details), ("Agree and import", Start));
        }

        private static bool SameSongFolder(string first, string second) =>
            Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar);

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
            UpdateRemoteHover();
            if (Interlocked.Exchange(ref _remoteDirty, 0) != 0 && _remoteSource)
            {
                RequestViewListUpdate();
                UpdateSortInformationHeader();
            }
            if (_remoteSource && !_remoteQueueView && !_remoteSearching && !_remotePageFailed && CurrentSelection is RemoteLibraryViewType row && row.StableId == "Remote:more")
                SearchRemote(true).Forget();
            if (!_remoteRegistering && Time.unscaledTime >= _remoteRegistrationRetryAt)
            {
                _remoteRegistrationRetryAt = Time.unscaledTime + 1f;
                if (_remote.Queue.Snapshot().Any(job => job.Stage == ImportStage.Registration))
                    RegisterRemoteSongs().Forget();
            }
        }
        private async UniTaskVoid RegisterRemoteSongs()
        {
            _remoteRegistering = true;
            _remoteRegistrationRetryAt = Time.unscaledTime + 30f;
            var waiting = _remote.Queue.Snapshot().Where(j => j.Stage == ImportStage.Registration).ToArray();
            try
            {
                await SongContainer.RunRefresh(false);
                foreach (var job in waiting)
                {
                    if (SongContainer.UnfilteredSongs.Any(song => SameSongFolder(song.SortBasedLocation, job.SongDirectory)))
                        _remote.Queue.MarkRegistered(job.Id);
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
        private void EnableRemoteLibrary()
        {
            if (_remote == null) return;
            _remote.Queue.Changed -= RemoteChanged;
            _remote.Queue.Changed += RemoteChanged;
            RemoteChanged();
        }
        private void DisableRemoteLibrary()
        {
            ClearRemoteHover();
            StopRemotePreview();
            _remoteSearchCancellation?.Cancel();
            _remoteArtworkCancellation?.Cancel();
            if (_remote != null) _remote.Queue.Changed -= RemoteChanged;
            foreach (var art in _remoteArtwork.Values) { Destroy(art.texture); Destroy(art); }
            _remoteArtwork.Clear(); _remoteArtworkUse.Clear(); _remoteArtworkFailed.Clear();
        }
    }
}
