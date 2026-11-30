using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;
using YARG.Core.Logging;
using YARG.Helpers;
using YARG.Menu.Persistent;
using YARG.RemoteLibrary;
using YARG.Song;

namespace YARG.Menu.MusicLibrary
{
    public sealed class RemoteLibraryViewType : ViewType
    {
        private readonly string _id, _primary, _secondary, _side;
        private readonly Action _action;
        private readonly Func<Sprite> _art;
        public override BackgroundType Background => BackgroundType.Normal;
        public override string StableId => "Remote:" + _id;
        public RemoteLibraryViewType(string id, string primary, string secondary, Action action = null,
            string side = "", Func<Sprite> art = null)
        { _id = id; _primary = Clean(primary); _secondary = Clean(secondary); _side = Clean(side); _action = action; _art = art; }
        private static string Clean(string value) => (value ?? "").Replace("<", "‹").Replace(">", "›");
        public override string GetPrimaryText(bool selected) => FormatAs(_primary, TextType.Primary, selected);
        public override string GetSecondaryText(bool selected) => FormatAs(_secondary, TextType.Secondary, selected);
        public override string GetSideText(bool selected) => _side;
        public override Sprite GetIcon() => _art?.Invoke();
        public override void PrimaryButtonClick() => _action?.Invoke();
    }

    public partial class MusicLibraryMenu
    {
        private bool _remoteSource, _remoteManagement, _remoteSearching, _remoteOperation, _remoteRegistering;
        private string _remoteQuery = "", _remoteContinuation, _remoteMessage = "";
        private int _remoteDirty;
        private float _remoteRegistrationRetryAt;
        private CancellationTokenSource _remoteSearchCancellation;
        private CancellationTokenSource _remoteOperationCancellation;
        private readonly List<RemoteTrack> _remoteTracks = new List<RemoteTrack>();
        private readonly Dictionary<string, Sprite> _remoteArtwork = new Dictionary<string, Sprite>();
        private readonly Dictionary<string, long> _remoteArtworkUse = new Dictionary<string, long>();
        private readonly HashSet<string> _remoteArtworkPending = new HashSet<string>();
        private readonly HashSet<string> _remoteArtworkFailed = new HashSet<string>();
        private CancellationTokenSource _remoteArtworkCancellation;
        private long _remoteArtworkClock;
        private RemoteLibraryRuntime _remote;
        private void OpenRemoteLibrary()
        {
            try
            {
                _remote ??= RemoteLibraryRuntime.Instance;
                _remote.Queue.Changed -= RemoteChanged;
                _remote.Queue.Changed += RemoteChanged;
                _remoteSource = true; _remoteManagement = false;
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
            _remoteSearching = true; _remoteMessage = "Searching YouTube Music…";
            RemoteChanged();
            try
            {
                if (!continuation) await UniTask.Delay(400, cancellationToken: cancel.Token);
                var page = await _remote.Search.Search(_remoteQuery, continuation ? _remoteContinuation : null, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                foreach (var track in page.Tracks)
                {
                    if (_remoteTracks.Any(t => t.Identity == track.Identity)) continue;
                    _remoteTracks.Add(track);
                }
                _remoteContinuation = page.Continuation;
                _remoteMessage = string.IsNullOrWhiteSpace(_remoteQuery) ? "Enter a song or artist in the existing search field." :
                    _remoteTracks.Count == 0 ? "No video results found." : _remoteTracks.Count + " videos · select to import";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _remoteMessage = "Search failed: " + ex.Message; }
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
            var list = new List<ViewType>
            {
                new RemoteLibraryViewType("local", "Library source: YouTube Music", "Select to return to local songs", () =>
                { _remoteSource = false; _remoteSearchCancellation?.Cancel(); UpdateSearch(true); }),
                new RemoteLibraryViewType("manage", "Chart plugins and import settings", _remoteManagement ? "Select to return to search results" : "Models, download permission, devices and difficulties", () =>
                { _remoteManagement = !_remoteManagement; RemoteChanged(); })
            };
            list.Add(new RemoteLibraryViewType("status", _remote.Queue.Recovery.IsCompleted ? _remoteMessage : "Verifying cached imports…", _remoteOperation ? "Select to cancel the model operation" : "", () => _remoteOperationCancellation?.Cancel()));
            if (_remoteManagement) AddRemoteManagement(list);
            else
            {
                foreach (var track in _remoteTracks)
                {
                    var captured = track;
                    var cached = jobs.LastOrDefault(j => j.Track.Identity == track.Identity);
                    var status = cached == null ? "Import" : cached.Stage.ToString();
                    var duration = TimeSpan.FromSeconds(track.DurationSeconds).ToString(@"m\:ss");
                    list.Add(new RemoteLibraryViewType(track.Identity, track.Title,
                        track.Artist + " · " + track.Album + " · " + duration + " · " + status,
                        () => { try { _remote.Queue.Enqueue(captured); } catch (Exception ex) { _remoteMessage = ex.Message; } RemoteChanged(); },
                        art: () => GetRemoteArtwork(captured)));
                }
                if (!string.IsNullOrEmpty(_remoteContinuation))
                    list.Add(new RemoteLibraryViewType("more", _remoteSearching ? "Loading…" : "More videos", "Results load as you scroll", () => SearchRemote(true).Forget()));
            }
            foreach (var job in jobs)
            {
                var captured = job;
                bool retry = job.Stage == ImportStage.Failed || job.Stage == ImportStage.Cancelled || job.Stage == ImportStage.Interrupted;
                bool done = job.Stage == ImportStage.Completed;
                list.Add(new RemoteLibraryViewType("job:" + job.Id,
                    job.Track.Title + " · " + job.Stage + (job.Progress > 0 ? " " + (int)(job.Progress * 100) + "%" : ""),
                    job.Detail + " · " + job.Error + (retry ? " · Select to retry" : done ? " · Available in local library" : " · Select to cancel"), () =>
                    { try { if (retry) _remote.Queue.Retry(captured.Id); else if (!done) _remote.Queue.Cancel(captured.Id); } catch (Exception ex) { _remoteMessage = ex.Message; } RemoteChanged(); }));
                if (retry || done)
                    list.Add(new RemoteLibraryViewType("remove:" + job.Id, "Remove managed import: " + job.Track.Title,
                        "Deletes only this generated import and its cache", () =>
                        { try { _remote.Queue.Remove(captured.Id); RefreshSongs(); } catch (Exception ex) { _remoteMessage = ex.Message; } RemoteChanged(); }));
                if (!string.IsNullOrEmpty(job.Error))
                    list.Add(new RemoteLibraryViewType("error:" + job.Id, "Show import error: " + job.Track.Title,
                        "Select to read the full error and recovery instructions", () =>
                        DialogManager.Instance.ShowMessage("Remote song import failed",
                            captured.Error.Replace("<", "‹").Replace(">", "›"))));
            }
            return list;
        }
        private void AddRemoteManagement(List<ViewType> list)
        {
            var settings = _remote.Settings;
            list.Add(new RemoteLibraryViewType("permission", "Download permission: " + (settings.DownloadPermissionConfirmed ? "confirmed" : "required"),
                "Select only if you have permission to download the selected videos", () =>
                { settings.DownloadPermissionConfirmed = !settings.DownloadPermissionConfirmed; _remote.Save(); RemoteChanged(); }));
            list.Add(new RemoteLibraryViewType("storage", "Imported song storage", settings.StorageRoot + " · select to change for next restart", () =>
            {
                FileExplorerHelper.OpenChooseFolder(settings.StorageRoot, folder =>
                { settings.StorageRoot = folder; _remote.Save(); _remoteMessage = "Storage saved. Restart YARG before importing more songs."; RemoteChanged(); });
            }));
            list.Add(new RemoteLibraryViewType("open-config", "Open plugin and settings folder", "Review plugin source and configure executable paths", () => FileExplorerHelper.OpenFolder(PathHelper.PersistentDataPath)));
            list.Add(new RemoteLibraryViewType("cookies", "Optional YouTube authentication file", string.IsNullOrEmpty(settings.YtDlpCookiesFile) ? "Select your exported Netscape cookies file when authorized access requires login" : "Configured · select to replace", () =>
            {
                FileExplorerHelper.OpenChooseFile(PathHelper.PersistentDataPath, "txt", file =>
                { settings.YtDlpCookiesFile = file; _remote.Save(); RemoteChanged(); });
            }));
            list.Add(new RemoteLibraryViewType("config", "Advanced settings: remote-library.json", "Paths and local video mappings · restart after changing storage"));
            var devices = new[] { "auto", "cpu", "webgpu", "cuda" };
            list.Add(new RemoteLibraryViewType("device", "Inference device: " + settings.Generation.Device, "Select to cycle; GPU availability depends on your drivers", () =>
            { settings.Generation.Device = devices[(Array.IndexOf(devices, settings.Generation.Device) + 1) % devices.Length]; _remote.Save(); RemoteChanged(); }));
            foreach (var difficulty in new[] { "easy", "medium", "hard", "expert" })
            {
                var captured = difficulty;
                list.Add(new RemoteLibraryViewType("difficulty:" + difficulty, difficulty + ": " + settings.Generation.Difficulties.Contains(difficulty), "Select to toggle generated difficulty", () =>
                {
                    var values = settings.Generation.Difficulties.ToList();
                    if (values.Contains(captured)) { if (values.Count > 1) values.Remove(captured); } else values.Add(captured);
                    settings.Generation.Difficulties = values.ToArray(); _remote.Save(); RemoteChanged();
                }));
            }
            var discovered = _remote.Plugins.Discover(message => _remoteMessage = message);
            var activeModel = discovered.FirstOrDefault(p => p.Id == settings.Generation.PluginId)?.Models.FirstOrDefault(m => m.Id == settings.Generation.ModelId);
            if (activeModel != null)
            {
                foreach (var instrument in activeModel.Instruments)
                {
                    var selectedInstrument = instrument;
                    list.Add(new RemoteLibraryViewType("instrument:" + instrument, instrument + ": " + settings.Generation.Instruments.Contains(instrument), "Select to toggle generated instrument", () =>
                    {
                        var values = settings.Generation.Instruments.ToList();
                        if (values.Contains(selectedInstrument)) { if (values.Count > 1) values.Remove(selectedInstrument); }
                        else values.Add(selectedInstrument);
                        settings.Generation.Instruments = values.ToArray(); _remote.Save(); RemoteChanged();
                    }));
                }
            }
            foreach (var plugin in discovered)
            {
                var captured = plugin;
                list.Add(new RemoteLibraryViewType("plugin:" + plugin.Id, plugin.Id + " " + plugin.Version,
                    _remote.Plugins.IsTrusted(plugin) ? "Enabled · select to disable" : "Select to trust executable code with your user privileges; review its files first", () =>
                    {
                        if (_remote.Plugins.IsTrusted(captured)) settings.TrustedPlugins.Remove(captured.Id);
                        else settings.TrustedPlugins[captured.Id] = captured.Digest;
                        _remote.Save(); RemoteChanged();
                    }));
                list.Add(new RemoteLibraryViewType("runtime:" + plugin.Id, "Install or repair plugin runtime", "Downloads pinned source and runtime dependencies separately from model weights", () => PluginOperation(captured, "installRuntime", null).Forget()));
                foreach (var model in plugin.Models)
                {
                    var selected = model;
                    list.Add(new RemoteLibraryViewType("model:" + model.Id, model.Label + " " + model.Revision +
                        (settings.Generation.ModelId == model.Id && settings.Generation.PluginId == plugin.Id ? " · selected" : ""),
                        string.Join(", ", model.Instruments) + " · " + model.Requirements, () =>
                        {
                            settings.Generation.PluginId = captured.Id; settings.Generation.ModelId = selected.Id;
                            settings.Generation.Instruments = selected.Instruments.Take(1).ToArray();
                            settings.Generation.Difficulties = settings.Generation.Difficulties.Intersect(selected.Difficulties).ToArray();
                            if (settings.Generation.Difficulties.Length == 0) settings.Generation.Difficulties = selected.Difficulties.Take(1).ToArray();
                            _remote.Save(); RemoteChanged();
                        }));
                    list.Add(new RemoteLibraryViewType("install:" + model.Id, "Install / verify / update " + model.Label,
                        "Select to accept and comply with " + model.License + " · weights download separately", () => PluginOperation(captured, "installModel", selected).Forget()));
                }
                list.Add(new RemoteLibraryViewType("models:" + plugin.Id, "Check installed models", "Report model installation status", () => PluginOperation(captured, "listModels", null).Forget()));
            }
        }
        private async UniTaskVoid PluginOperation(PluginManifest plugin, string method, ChartModel model)
        {
            if (_remoteOperation) return;
            _remoteOperation = true; _remoteOperationCancellation = new CancellationTokenSource(); RemoteChanged();
            try
            {
                var result = await _remote.Plugins.Invoke(plugin, method, new JObject
                { ["modelRoot"] = _remote.Settings.ModelRoot, ["modelId"] = model?.Id, ["licenseAccepted"] = true },
                    (stage, fraction) => { _remoteMessage = stage + " " + (int)(fraction * 100) + "%"; RemoteChanged(); }, _remoteOperationCancellation.Token);
                _remoteMessage = result.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception ex) { _remoteMessage = ex.Message; }
            finally { _remoteOperation = false; _remoteOperationCancellation.Dispose(); _remoteOperationCancellation = null; RemoteChanged(); }
        }
        private void UpdateRemoteLibrary()
        {
            if (_remote == null) return;
            if (Interlocked.Exchange(ref _remoteDirty, 0) != 0 && _remoteSource) RequestViewListUpdate();
            if (_remoteSource && !_remoteManagement && !_remoteSearching && CurrentSelection is RemoteLibraryViewType row && row.StableId == "Remote:more")
                SearchRemote(true).Forget();
            if (!_remoteRegistering && Time.unscaledTime >= _remoteRegistrationRetryAt && _remote.Queue.Snapshot().Any(j => j.Stage == ImportStage.Registration)) RegisterRemoteSongs().Forget();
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
                    if (SongContainer.UnfilteredSongs.Any(song => Path.GetFullPath(song.SortBasedLocation).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(job.SongDirectory).TrimEnd(Path.DirectorySeparatorChar)))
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
            _remoteSearchCancellation?.Cancel();
            _remoteArtworkCancellation?.Cancel();
            if (_remote != null) _remote.Queue.Changed -= RemoteChanged;
            foreach (var art in _remoteArtwork.Values) { Destroy(art.texture); Destroy(art); }
            _remoteArtwork.Clear(); _remoteArtworkUse.Clear(); _remoteArtworkFailed.Clear();
        }
    }
}
