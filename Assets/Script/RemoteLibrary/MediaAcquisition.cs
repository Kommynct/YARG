using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public interface IMediaAcquisition
    {
        Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token, int maxHeight = 0);
    }

    // Previews and imports share one instance. Keep normal downloads parallel,
    // but stagger their restarts after YouTube asks us to slow down.
    internal sealed class YouTubeBackoff
    {
        private readonly object _gate = new();
        private readonly Func<TimeSpan> _now;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private TimeSpan _resume, _previewResume;
        private int _waitMinutes;

        internal YouTubeBackoff(Func<TimeSpan> now = null, Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _now = now ?? (() => clock.Elapsed);
            _delay = delay ?? Task.Delay;
        }

        internal bool PreviewsPaused { get { lock (_gate) return _now() < _previewResume; } }

        internal static bool IsLimited(string error) =>
            error.IndexOf("HTTP Error 429", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("429 Too Many Requests", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("429: Too Many Requests", StringComparison.OrdinalIgnoreCase) >= 0;

        internal static bool IsChallenge(string error) =>
            error.IndexOf("not a bot", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("confirm you're human", StringComparison.OrdinalIgnoreCase) >= 0;

        internal void PausePreviews()
        {
            lock (_gate) _previewResume = Later(_previewResume, _now() + TimeSpan.FromMinutes(5));
        }

        private static TimeSpan Later(TimeSpan a, TimeSpan b) => a > b ? a : b;

        internal void Limited(string error)
        {
            var requested = TimeSpan.Zero;
            foreach (var line in error.Split('\n'))
            {
                var header = line.IndexOf("Retry-After:", StringComparison.OrdinalIgnoreCase);
                if (header < 0) continue;
                string value = line.Substring(header + "Retry-After:".Length).Trim();
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                    requested = Later(requested, TimeSpan.FromSeconds(seconds));
                else if (DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var until))
                    requested = Later(requested, until - DateTimeOffset.UtcNow);
            }
            lock (_gate)
            {
                var now = _now();
                if (now >= _previewResume) _waitMinutes = 0;
                // Concurrent failures in the same window count as a single incident.
                if (now >= _resume - TimeSpan.FromSeconds(5))
                    _waitMinutes = Math.Clamp(2 * _waitMinutes, 2, 16);
                var wait = TimeSpan.FromMinutes(_waitMinutes);
                _resume = Later(_resume, now + Later(wait, requested));
                _previewResume = Later(_previewResume, _resume + TimeSpan.FromMinutes(1));
            }
        }

        internal async Task WaitForDownload(Action<string, double> progress, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan remaining;
                lock (_gate)
                {
                    var now = _now();
                    remaining = _resume - now;
                    if (remaining <= TimeSpan.Zero)
                    {
                        if (now >= _previewResume) _waitMinutes = 0;
                        if (_waitMinutes > 0) _resume = now + TimeSpan.FromSeconds(5);
                        return;
                    }
                }
                if (remaining > TimeSpan.FromMinutes(10)) throw new InvalidOperationException(LimitMessage);
                progress?.Invoke("YouTube rate limit · retry in " + (int)Math.Ceiling(remaining.TotalSeconds) + "s", 0);
                await _delay(remaining > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : remaining, token);
            }
        }

        internal const string LimitMessage = "YouTube is limiting requests (HTTP 429). Previews are paused. " +
            "Wait before choosing Retry in Downloads. The selected video has not changed.";
    }

    public sealed class AuthorizedVideoAcquisition : IMediaAcquisition
    {
        public const int PreviewSampleRate = 44100;
        public const int PreviewChannels = 2;
        private const int PreviewSeconds = 12;
        internal const string Merging = "Combining audio and video";
        private readonly RemoteLibrarySettings _settings;
        private readonly YouTubeBackoff _backoff;
        public AuthorizedVideoAcquisition(RemoteLibrarySettings settings) : this(settings, new YouTubeBackoff()) { }
        internal AuthorizedVideoAcquisition(RemoteLibrarySettings settings, YouTubeBackoff backoff)
        {
            _settings = settings;
            _backoff = backoff;
        }

        internal bool RemotePreviewsPaused => _backoff.PreviewsPaused;

        private const int PreviewCacheCapacity = 64;
        private readonly object _previewResolverGate = new();
        private readonly Dictionary<(string VideoId, bool Fast), (Uri Url, DateTime Expiration)> _previewUrls = new();
        private readonly Dictionary<(string VideoId, bool Fast), PreviewLookup> _previewResolvers = new();

        private sealed class PreviewLookup
        {
            public readonly CancellationTokenSource Cancellation = new();
            public Task<Uri> Task;
            public int Waiters;
        }

        public async Task WarmPreview(RemoteTrack track, string directory, CancellationToken token)
        {
            if (_settings.LocalVideos.ContainsKey(track.Identity) ||
                (!_settings.PreviewPermissionConfirmed && !_settings.DownloadPermissionConfirmed)) return;
            track.Validate();
            bool fast = UseFastPreviewClient(track);
            try { await ResolvePreviewUrl(track, directory, fast, token); }
            catch (Exception ex) when (fast && IsPreviewLookupFailure(ex))
            {
                await ResolvePreviewUrl(track, directory, false, token);
            }
        }

        public async Task StreamPreview(RemoteTrack track, string directory, Action<byte[], int> onFrames, CancellationToken token)
        {
            track.Validate();
            if (_settings.LocalVideos.TryGetValue(track.Identity, out var original))
            {
                int start = Math.Min(45, Math.Max(0, (track.DurationSeconds - PreviewSeconds) / 3));
                await DecodePreview(new[] { "-ss", start.ToString(CultureInfo.InvariantCulture), "-i", original },
                    directory, onFrames, token);
                return;
            }
            if (!_settings.PreviewPermissionConfirmed && !_settings.DownloadPermissionConfirmed)
                throw new InvalidOperationException("YouTube previews are disabled.");

            bool fast = UseFastPreviewClient(track);
            if (fast)
            {
                bool started = false;
                try
                {
                    await StreamRemotePreview(track, directory, true, (audio, count) =>
                    {
                        started = true;
                        onFrames(audio, count);
                    }, token);
                    return;
                }
                catch (Exception ex) when (!started && IsPreviewLookupFailure(ex))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            await StreamRemotePreview(track, directory, false, onFrames, token);
        }

        private bool UseFastPreviewClient(RemoteTrack track)
        {
            if (!string.IsNullOrWhiteSpace(_settings.YtDlpCookiesFile)) return false;
            lock (_previewResolverGate)
                return !_previewUrls.TryGetValue((track.VideoId, false), out var fallback) ||
                    fallback.Expiration <= DateTime.UtcNow;
        }

        private static bool IsPreviewLookupFailure(Exception exception) =>
            exception is IOException or InvalidDataException or TimeoutException;

        private async Task StreamRemotePreview(RemoteTrack track, string directory, bool fast, Action<byte[], int> onFrames,
            CancellationToken token)
        {
            var url = await ResolvePreviewUrl(track, directory, fast, token);
            var inputArgs = new[] { "-rw_timeout", "8000000", "-protocol_whitelist", "https,tls,tcp", "-i", url.AbsoluteUri };
            try
            {
                bool hasAudio = false;
                await DecodePreview(inputArgs, directory, (audio, count) =>
                {
                    hasAudio = true;
                    onFrames(audio, count);
                }, token);
                if (!hasAudio) throw new IOException("The preview stream contained no audio.");
            }
            catch (Exception ex) when (IsPreviewLookupFailure(ex))
            {
                lock (_previewResolverGate)
                {
                    var key = (track.VideoId, fast);
                    if (_previewUrls.TryGetValue(key, out var cached) && ReferenceEquals(cached.Url, url))
                        _previewUrls.Remove(key);
                }
                if (ex is IOException) CheckPreviewRejection(ex.Message);
                // FFmpeg can include the signed media URL in its error output.
                throw new IOException("The preview audio stream could not be opened or decoded.");
            }
        }

        private async Task DecodePreview(string[] inputArgs, string directory, Action<byte[], int> onFrames, CancellationToken token)
        {
            var arguments = new[] { "-nostdin", "-loglevel", "error" }.Concat(inputArgs).Concat(new[]
            {
                "-t", PreviewSeconds.ToString(CultureInfo.InvariantCulture), "-vn", "-af", "afade=t=in:d=0.1,afade=t=out:st=11:d=1",
                "-ar", PreviewSampleRate.ToString(CultureInfo.InvariantCulture), "-ac", PreviewChannels.ToString(CultureInfo.InvariantCulture),
                "-flush_packets", "1", "-f", "f32le", "pipe:1"
            });
            await WorkerProcess.Run(_settings.FfmpegPath, arguments, directory, null, null, token, 20,
                background: true, limitCpu: true, mediaWorker: true, onAudioFrames: onFrames, audioFrameSize: sizeof(float) * PreviewChannels);
        }

        private async Task<Uri> ResolvePreviewUrl(RemoteTrack track, string directory, bool fast, CancellationToken token)
        {
            var key = (track.VideoId, fast);
            token.ThrowIfCancellationRequested();
            if (_backoff.PreviewsPaused) throw new InvalidOperationException("YouTube previews are paused. Try again later.");

            PreviewLookup lookup;
            lock (_previewResolverGate)
            {
                if (_previewUrls.TryGetValue(key, out var cached) && cached.Expiration > DateTime.UtcNow)
                    return cached.Url;

                if (!_previewResolvers.TryGetValue(key, out lookup))
                {
                    lookup = new PreviewLookup();
                    var worker = lookup;
                    _previewResolvers.Add(key, worker);
                    worker.Task = Task.Run(async () =>
                    {
                        var url = await FetchPreviewUrl(track, directory, fast, worker.Cancellation.Token).ConfigureAwait(false);
                        lock (_previewResolverGate)
                        {
                            if (worker.Waiters > 0)
                                CachePreviewUrl(key, url);
                        }
                        return url;
                    });
                }
                lookup.Waiters++;
            }

            try
            {
                if (token.CanBeCanceled && !lookup.Task.IsCompleted)
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() => cancelled.TrySetResult(true));
                    await Task.WhenAny(lookup.Task, cancelled.Task).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return await lookup.Task.ConfigureAwait(false);
            }
            finally
            {
                bool lastWaiter;
                lock (_previewResolverGate)
                {
                    lastWaiter = --lookup.Waiters == 0;
                    if (lastWaiter)
                        _previewResolvers.Remove(key);
                }
                if (lastWaiter)
                    _ = StopPreviewLookup(lookup);
            }
        }

        private static async Task StopPreviewLookup(PreviewLookup lookup)
        {
            using var cancellation = lookup.Cancellation;
            if (!lookup.Task.IsCompleted) cancellation.Cancel();
            try { await lookup.Task.ConfigureAwait(false); }
            catch (Exception) { /* Each active waiter handles its own result. */ }
        }

        private void CachePreviewUrl((string VideoId, bool Fast) key, Uri url)
        {
            if (_previewUrls.Count == PreviewCacheCapacity && !_previewUrls.ContainsKey(key))
            {
                var oldest = default((string VideoId, bool Fast));
                var expiry = DateTime.MaxValue;
                foreach (var entry in _previewUrls)
                {
                    if (entry.Value.Expiration >= expiry) continue;
                    oldest = entry.Key;
                    expiry = entry.Value.Expiration;
                }
                _previewUrls.Remove(oldest);
            }
            _previewUrls[key] = (url, DateTime.UtcNow.AddMinutes(5));
        }

        private void CheckPreviewRejection(string error)
        {
            // InvalidOperationException prevents an immediate second lookup via the fallback.
            if (YouTubeBackoff.IsLimited(error))
            {
                _backoff.Limited(error);
                throw new InvalidOperationException(YouTubeBackoff.LimitMessage);
            }
            if (YouTubeBackoff.IsChallenge(error))
            {
                _backoff.PausePreviews();
                throw new InvalidOperationException("YouTube requested verification. Previews are paused.");
            }
            if (NeedsSignIn(error)) throw new InvalidOperationException("YouTube restricted this preview.");
        }

        private static bool NeedsSignIn(string error) =>
            error.IndexOf("Sign in to confirm", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("Sign in to verify", StringComparison.OrdinalIgnoreCase) >= 0 ||
            error.IndexOf("Sign in if", StringComparison.OrdinalIgnoreCase) >= 0;

        private async Task<Uri> FetchPreviewUrl(RemoteTrack track, string directory, bool fast, CancellationToken token)
        {
            var arguments = new List<string>
            {
                "--ignore-config", "--no-playlist", "--skip-download", "--socket-timeout", "8",
                "--retries", "0", "--format", "bestaudio[protocol=https]",
                "--js-runtimes", "node:" + _settings.NodePath, "--print", "%(id)s %(url)s"
            };
            if (fast)
            {
                // Previews only need direct HTTPS audio, so try one client without manifest or related-video requests.
                arguments.Add("--extractor-args");
                arguments.Add("youtube:player_client=visionos;skip=hls,dash,translated_subs;player_skip=initial_data");
            }
            else AddCookies(arguments);
            arguments.Add("--");
            arguments.Add("https://www.youtube.com/watch?v=" + track.VideoId);
            string output;
            try
            {
                output = await WorkerProcess.Run(_settings.YtDlpPath, arguments, directory, null, null, token, fast ? 6 : 20,
                    background: true, limitCpu: true, mediaWorker: true);
            }
            catch (IOException ex)
            {
                CheckPreviewRejection(ex.Message);
                throw new IOException("YouTube did not provide an audio stream for this preview.");
            }
            var parts = output.Trim().Split(new[] { ' ' }, 2);
            if (parts.Length != 2 || parts[0] != track.VideoId ||
                !Uri.TryCreate(parts[1], UriKind.Absolute, out var url) || !IsPreviewMediaUrl(url))
                throw new InvalidDataException("YouTube did not provide an HTTPS audio stream for the selected video.");
            return url;
        }

        internal static bool IsPreviewMediaUrl(Uri url) =>
            url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
            url.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase);

        public Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token, int maxHeight = 0) =>
            AcquireForImport(track, workspace, progress, token, maxHeight, null, false);

        internal async Task<string> AcquireForImport(RemoteTrack track, string workspace, Action<string, double> progress,
            CancellationToken token, int maxHeight, Action<string> audioAvailable, bool singleDownload)
        {
            track.Validate();
            var source = SafePath.Child(workspace, "source.mkv");
            var receipt = SafePath.Child(workspace, "source.receipt.json");
            bool local = _settings.LocalVideos.TryGetValue(track.Identity, out var original);
            if (!local && !_settings.DownloadPermissionConfirmed)
                throw new InvalidOperationException("Download permission is required. Enable it only for videos you are authorized to download.");
            var height = NormalizeVideoHeight(maxHeight == 0 ? _settings.VideoMaxHeight : maxHeight).ToString(CultureInfo.InvariantCulture);
            var key = SafePath.Hash("source-v1\n" + track.Identity + "\n" + height + "\n" + (local ? Path.GetFullPath(original) : "remote"));
            token.ThrowIfCancellationRequested();
            if (TryReuseSource(source, receipt, key, local ? original : null))
            {
                progress?.Invoke("Reusing verified original media", 1);
                return source;
            }
            // An unreceipted final file must not be mistaken for an exact-video download.
            // Ordinary HTTP downloads keep their partial files for resumption.
            File.Delete(receipt);
            File.Delete(source);
            if (local)
            {
                var temporary = SafePath.Child(workspace, "source.copy");
                using (var input = File.OpenRead(original))
                using (var output = File.Create(temporary))
                    await input.CopyToAsync(output, 81920, token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, source);
                SaveSourceReceipt(source, receipt, key);
                return source;
            }
            ResetPartialFragments(workspace);
            // The two selectors still request the same best separate streams.
            // Audio first lets the chart worker run during the larger video transfer.
            string video = $"bestvideo[height<={height}]";
            string streams = audioAvailable == null ? video + "+bestaudio" : "bestaudio+" + video;
            string resolvedId = null;
            var arguments = new List<string>
            {
                "--ignore-config", "--no-playlist", "--progress", "--newline", "--no-simulate",
                "--progress-delta", "0.25",
                "--progress-template", "download:yarg-download|%(info.vcodec)s|%(info.acodec)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s" +
                    "|%(progress.status)s|%(info.id)s|%(info.format_id)s|%(info.ext)s",
                "--progress-template", "postprocess:yarg-postprocess|%(progress.postprocessor)s|%(progress.status)s",
                "--print", "after_move:%(id)s",
                "--socket-timeout", "30", "--retries", "3", "--max-filesize", "4G",
                // Fetch several segments of the same selected stream in flight.
                // A skipped fragment could shift every subsequent note.
                "--concurrent-fragments", singleDownload ? "8" : "4", "--abort-on-unavailable-fragments",
                "--js-runtimes", "node:" + _settings.NodePath,
                "--format", $"{streams}/best[height<={height}]", "--merge-output-format", "mkv",
                "--remux-video", "mkv", "--ffmpeg-location", WorkerProcess.ResolveExecutable(_settings.FfmpegPath),
                "--output", source
            };
            AddCookies(arguments);
            arguments.Add("--"); arguments.Add("https://www.youtube.com/watch?v=" + track.VideoId);
            for (int attempt = 0; ; attempt++)
            {
                await _backoff.WaitForDownload(progress, token);
                // During recovery, keep the same streams but reduce parallel requests.
                if (_backoff.PreviewsPaused) arguments[arguments.IndexOf("--concurrent-fragments") + 1] = "1";
                resolvedId = null;
                bool started = false;
                try
                {
                    var tracker = new DownloadProgress();
                    bool announced = false;
                    void ReadProgress(string line)
                    {
                        if (!TryReadDownloadProgress(line, out var detail, out var fraction)) return;
                        // yt-dlp can report on both stdout and stderr concurrently.
                        lock (tracker)
                        {
                            started = true;
                            if (!announced && audioAvailable != null && TryAudioFile(line, track.VideoId, out var file))
                            {
                                announced = true;
                                audioAvailable(SafePath.Child(workspace, file));
                            }
                            double estimate = tracker.Update(detail, fraction);
                            progress?.Invoke(detail == Merging ? detail : "Downloading " + detail.ToLowerInvariant(), estimate);
                        }
                    }
                    await WorkerProcess.Run(_settings.YtDlpPath, arguments,
                        workspace, null, line =>
                        {
                            if (line.Trim() == track.VideoId) resolvedId = track.VideoId;
                            ReadProgress(line);
                        }, token, 3600, background: true, limitCpu: true, onErrorLine: ReadProgress, mediaWorker: true);
                }
                catch (IOException ex)
                {
                    // yt-dlp often reports the actual HTTP 429 as a warning before
                    // a generic bot check. Keep warnings for classification only.
                    if (NeedsSignIn(ex.Message) && !YouTubeBackoff.IsChallenge(ex.Message))
                        throw new InvalidOperationException("YouTube asked for sign-in to verify access to this video. " +
                            "Check its availability on YouTube before retrying.");
                    if (YouTubeBackoff.IsLimited(ex.Message))
                    {
                        _backoff.Limited(ex.Message);
                        if (!started && attempt == 0 && !File.Exists(source)) continue;
                        throw new InvalidOperationException(YouTubeBackoff.LimitMessage);
                    }
                    if (YouTubeBackoff.IsChallenge(ex.Message))
                    {
                        _backoff.PausePreviews();
                        throw new InvalidOperationException("YouTube requested verification for this connection. " +
                            "Previews are paused. Try the same video later from Downloads.");
                    }
                    // Do not persist signed media URLs or the warning stream in the job journal.
                    var message = ex.Message.Split('\n').LastOrDefault(line => line.StartsWith("ERROR:", StringComparison.Ordinal));
                    if (message == null && !ex.Message.Contains("WARNING:")) message = ex.Message;
                    throw new IOException(message == null || message.Contains("://") ?
                        "The downloader could not retrieve the selected video. Check its availability and retry." : message.Trim());
                }
                break;
            }
            if (resolvedId != track.VideoId) throw new InvalidDataException("Acquired media identity was not confirmed by yt-dlp.");
            if (!File.Exists(source) || new FileInfo(source).Length == 0)
                throw new InvalidDataException("The original video was not acquired. No audio-only fallback is allowed.");
            token.ThrowIfCancellationRequested();
            SaveSourceReceipt(source, receipt, key);
            return source;
        }

        internal static bool TryAudioFile(string line, string videoId, out string file)
        {
            // Never open a path supplied by a downloader. Accept only the regular
            // split-stream name for a finished audio track from the selected ID.
            file = null;
            var fields = line.Trim().Split('|');
            if (fields.Length != 10 || fields[0] != "yarg-download" || fields[1] != "none" ||
                fields[2] is "" or "none" or "NA" || fields[6] != "finished" || fields[7] != videoId ||
                fields[8].Length is < 1 or > 16 || fields[8].Any(c => c < '0' || c > '9') ||
                fields[9] is not ("webm" or "m4a")) return false;
            file = "source.f" + fields[8] + "." + fields[9];
            return true;
        }

        internal static void ResetPartialFragments(string workspace)
        {
            // During a parallel download the .ytdl index may run ahead of the
            // bytes actually appended to .part. Even --no-continue can append
            // to that file. Restart only the affected stream in this job.
            var files = Directory.GetFiles(workspace, "source.*").Select(Path.GetFileName).ToArray();
            const string fragment = ".part-Frag";
            var streams = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in files)
            {
                int index = name.IndexOf(fragment, StringComparison.Ordinal);
                if (index > 0) streams.Add(name.Substring(0, index));
                else if (name.EndsWith(".ytdl", StringComparison.Ordinal))
                    streams.Add(name.Substring(0, name.Length - ".ytdl".Length));
            }
            foreach (string stream in streams)
            {
                File.Delete(SafePath.Child(workspace, stream + ".part"));
                foreach (string name in files)
                    if (name.StartsWith(stream + fragment, StringComparison.Ordinal))
                        File.Delete(SafePath.Child(workspace, name));
                File.Delete(SafePath.Child(workspace, stream + ".ytdl"));
            }
        }

        private static void SaveSourceReceipt(string source, string receipt, string key)
        {
            SafePath.AtomicJson(receipt, new JObject { ["key"] = key, ["sha256"] = SafePath.FileHash(source) });
        }

        private static bool TryReuseSource(string source, string receipt, string key, string original)
        {
            if (!File.Exists(source) || !File.Exists(receipt)) return false;
            try
            {
                var saved = JObject.Parse(File.ReadAllText(receipt));
                if ((string)saved["key"] != key) return false;
                var hash = SafePath.FileHash(source);
                return new FileInfo(source).Length > 0 && (string)saved["sha256"] == hash &&
                    (original == null || SafePath.FileHash(original) == hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
            { return false; }
        }

        internal sealed class DownloadProgress
        {
            private double _video, _audio, _maximum;

            internal double Update(string detail, double fraction)
            {
                double estimate = 0;
                fraction = ImportJob.BoundedProgress(fraction);
                if (detail.StartsWith("Video", StringComparison.Ordinal))
                {
                    _video = Math.Max(_video, fraction);
                    estimate = 0.80 * _video + 0.15 * _audio;
                }
                else if (detail.StartsWith("Audio", StringComparison.Ordinal))
                {
                    _audio = Math.Max(_audio, fraction);
                    estimate = 0.80 * _video + 0.15 * _audio;
                }
                else if (detail.StartsWith("Media", StringComparison.Ordinal)) estimate = 0.95 * fraction;
                else if (detail == Merging) estimate = 0.95;
                return _maximum = Math.Max(_maximum, estimate);
            }
        }

        internal static bool TryReadDownloadProgress(string line, out string detail, out double fraction)
        {
            detail = "";
            fraction = 0;
            var fields = line.Trim().Split('|');
            if (fields.Length == 3 && fields[0] == "yarg-postprocess" && fields[1] is "Merger" or "VideoRemuxer")
            {
                detail = Merging;
                return true;
            }
            if (fields.Length is not (6 or 10) || fields[0] != "yarg-download" ||
                !long.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)) return false;
            if (!long.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total) || total <= 0)
                long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out total);
            var stream = fields[1] == "none" ? "Audio" : fields[2] == "none" ? "Video" : "Media";
            fraction = total > 0 ? Math.Clamp((double)bytes / total, 0, 1) : 0;
            detail = total > 0 ? stream : FormattableString.Invariant($"{stream} {bytes / 1048576.0:F1} MiB");
            return true;
        }

        internal static int NormalizeVideoHeight(int value) => value is 480 or 720 or 1080 or 1440 or 2160 ? value : 1080;

        private void AddCookies(System.Collections.Generic.List<string> arguments)
        {
            if (string.IsNullOrWhiteSpace(_settings.YtDlpCookiesFile)) return;
            if (!File.Exists(_settings.YtDlpCookiesFile)) throw new FileNotFoundException("Configured cookies file is missing.");
            arguments.Add("--cookies");
            arguments.Add(_settings.YtDlpCookiesFile);
        }
    }

    public sealed class PreparedMedia
    {
        public double DurationSeconds;
        public string VideoFile = "video.webm";
        public long VideoStartMilliseconds;
        public long VideoEndMilliseconds;
        // Assigned only after the queue has hashed or verified the three media files.
        internal Dictionary<string, string> VerifiedHashes;
    }

    public sealed class MediaPreparation
    {
        private readonly RemoteLibrarySettings _settings;
        public MediaPreparation(RemoteLibrarySettings settings) { _settings = settings; }
        private static string[] AudioArguments(string audioPath) => new[]
        {
            "-map", "0:a:0", "-vn", "-af", "aresample=async=1:first_pts=0",
            // Keep a stable Ogg serial without changing encoder quality or timestamps.
            "-c:a", "libvorbis", "-q:a", "5", "-fflags", "+bitexact", audioPath
        };

        internal async Task<string> PrepareEarlyAudio(string stream, string output, CancellationToken token)
        {
            // Match the container and timestamp rounding of the final Matroska
            // merge. The queue still compares the entire final Ogg before reuse.
            var remux = SafePath.Child(output, "audio.mka");
            var audio = SafePath.Child(output, "song.ogg");
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-v", "error", "-y", "-i", stream, "-map", "0:a:0", "-c:a", "copy", remux
            }, output, null, null, token, 300, background: true, limitCpu: true, mediaWorker: true);
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-v", "error", "-y", "-filter_threads", "1", "-threads", "2", "-i", remux
            }.Concat(AudioArguments(audio)), output, null, null, token, 7200, background: true, limitCpu: true, mediaWorker: true);
            return audio;
        }

        public async Task<PreparedMedia> Prepare(string original, string output, CancellationToken token,
            Action<string, double> progress = null, int maxHeight = 0, Action audioReady = null, VideoPreparationMode? videoMode = null)
        {
            var json = await WorkerProcess.Run(_settings.FfprobePath, new[]
            {
                "-v", "error", "-show_streams", "-show_format", "-of", "json", original
            }, output, null, null, token, 60);
            var probe = JObject.Parse(json);
            var streams = (JArray)probe["streams"];
            if (streams == null || !streams.Any(s => (string)s["codec_type"] == "audio") ||
                !streams.Any(s => (string)s["codec_type"] == "video" && (int?)s["disposition"]?["attached_pic"] != 1))
                throw new InvalidDataException("An original video with both audio and moving video is required.");
            var duration = (double?)probe["format"]?["duration"] ?? 0;
            if (duration <= 0 || duration > 7200) throw new InvalidDataException("Video duration must be between zero and two hours.");
            var videoStream = streams.First(stream => (string)stream["codec_type"] == "video" && (int?)stream["disposition"]?["attached_pic"] != 1);
            var origin = (double?)probe["format"]?["start_time"] ?? 0;
            var videoDelay = Math.Max(0, ((double?)videoStream["start_time"] ?? origin) - origin);
            var height = AuthorizedVideoAcquisition.NormalizeVideoHeight(maxHeight == 0 ? _settings.VideoMaxHeight : maxHeight);
            var mode = videoMode ?? _settings.VideoMode;
            bool native = mode is VideoPreparationMode.Native or VideoPreparationMode.Hardware;
            // Pad delayed audio to the source timeline origin. Normalize video timestamps separately,
            // then preserve its original delay through YARG's native video_start_time metadata.
            var audioPath = SafePath.Child(output, "song.ogg");
            var videoFile = "video.webm";
            var videoPath = SafePath.Child(output, videoFile);
            var common = new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1",
                "-filter_threads", "1", "-threads", "2", "-y", "-i", original
            };
            var audioArguments = AudioArguments(audioPath);
            var videoArguments = new[] { "-map", "0:V:0", "-an" };
            // Native formats require VLC. Keep the VP8 fallback for compatible mode.
            string codec = (string)videoStream["codec_name"];
            string pixelFormat = (string)videoStream["pix_fmt"];
            bool h264 = native && codec == "h264" && pixelFormat == "yuv420p" &&
                videoStream["start_time"] != null && Math.Abs((double)videoStream["start_time"]) <= 7200;
            var copyVideo = (codec == "vp8" || native && codec is "vp9" or "av1" || h264) &&
                (pixelFormat == "yuv420p" || native && codec != "vp8" && pixelFormat == "yuv420p10le") && (string)videoStream["sample_aspect_ratio"] == "1:1" &&
                (h264 || (string)videoStream["time_base"] == "1/1000") &&
                (int?)videoStream["width"] is int w && w > 0 && w % 2 == 0 &&
                (int?)videoStream["height"] is int h && h > 0 && h <= height && h % 2 == 0 &&
                videoStream["tags"]?["rotate"] == null && videoStream["side_data_list"] == null;
            // A separate audio pass lets charting start before video validation.
            // H.264 copy also needs its own input for timestamp normalization.
            bool split = audioReady != null || (copyVideo && h264);
            bool parallel = split && copyVideo && Environment.ProcessorCount >= 8 && WorkerProcess.FrameBudget.Level == 0;
            var progressGate = new object();
            double audioFraction = 0, videoFraction = 0;
            void ReportConversion(string stage, double value, bool audio = false)
            {
                if (progress == null) return;
                if (!parallel) { progress(stage, value); return; }
                lock (progressGate)
                {
                    if (audio) audioFraction = Math.Max(audioFraction, value);
                    else videoFraction = Math.Max(videoFraction, value - 0.15);
                    progress(stage, audioFraction + videoFraction);
                }
            }

            void ReportTime(string line, string stage, bool audio = false)
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(line.Substring(12), out var time)) return;
                double fraction = Math.Clamp(time / (duration * 1000000), 0, 1);
                ReportConversion(stage, audio ? 0.15 * fraction : split ? 0.15 + 0.75 * fraction : 0.90 * fraction, audio);
            }

            async Task PrepareAudio(CancellationToken cancellation)
            {
                ReportConversion("Preparing audio", 0, true);
                await WorkerProcess.Run(_settings.FfmpegPath, common.Concat(audioArguments), output, null,
                    line => ReportTime(line, "Preparing audio", true), cancellation,
                    7200, background: true, limitCpu: true, mediaWorker: true);
                cancellation.ThrowIfCancellationRequested();
                ReportConversion("Audio ready for charting", 0.15, true);
                audioReady?.Invoke();
            }
            var videoInput = split ? common.Concat(videoArguments) : common.Concat(audioArguments).Concat(videoArguments);
            var encode = new[]
            {
                "-c:v", "libvpx", "-crf", "10", "-b:v", height > 1080 ? "8M" : "4M", "-deadline", "good", "-cpu-used", "4",
                "-vf", $"setpts=PTS-STARTPTS,scale=w='trunc(iw*sar*min(1,{height}/ih)/2)*2':h='trunc(ih*min(1,{height}/ih)/2)*2',setsar=1",
                "-threads", "2"
            };
            Task Convert(bool copy, CancellationToken cancellation) => WorkerProcess.Run(_settings.FfmpegPath,
                videoInput.Concat(copy ? new[] { "-c:v", "copy", "-avoid_negative_ts", "make_zero" } : encode).Append(videoPath),
                output, null, line => ReportTime(line,
                    split ? (copy ? "Copying video" : "Encoding video") :
                        (copy ? "Copying video and preparing audio" : "Preparing audio and video")),
                cancellation, 7200, background: true, limitCpu: true, mediaWorker: true);

            async Task EncodeVideo(CancellationToken cancellation)
            {
                if (mode == VideoPreparationMode.Hardware && WorkerProcess.FrameBudget.Level == 0 &&
                    System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux))
                {
                    foreach (string device in VaapiDevices())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var mp4 = SafePath.Child(output, "video.mp4");
                        try
                        {
                            ReportConversion("Encoding H.264 using VA-API", split ? 0.15 : 0);
                            // Use the same source-time normalization and aspect-ratio handling as CPU encoding.
                            var hw = new[] { "-c:v", "h264_vaapi", "-qp", "18", "-vf",
                                encode[Array.IndexOf(encode, "-vf") + 1] + ",format=nv12,hwupload", "-movflags", "+faststart" };
                            await WorkerProcess.Run(_settings.FfmpegPath,
                                new[] { "-vaapi_device", device }.Concat(videoInput).Concat(hw).Append(mp4),
                                output, null, line => ReportTime(line, "Encoding H.264 using VA-API"),
                                cancellation, 7200, background: true, limitCpu: true, mediaWorker: true);
                            var result = JObject.Parse(await WorkerProcess.Run(_settings.FfprobePath, new[] {
                                "-v", "error", "-select_streams", "v:0", "-show_streams", "-show_format", "-of", "json", mp4
                            }, output, null, null, cancellation, 60, background: true, limitCpu: true, mediaWorker: true));
                            var stream = result["streams"]?.FirstOrDefault();
                            double start = (double?)stream?["start_time"] ?? double.NaN;
                            double length = (double?)result["format"]?["duration"] ?? 0;
                            if ((string)stream?["codec_name"] != "h264" || !(Math.Abs(start) < 0.05) ||
                                length <= 0 || (int?)stream?["height"] > height)
                                throw new InvalidDataException("Hardware encoder produced incompatible timing or format.");
                            videoFile = "video.mp4";
                            videoPath = mp4;
                            File.Delete(SafePath.Child(output, "video.webm"));
                            return;
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            File.Delete(mp4);
                        }
                    }
                    ReportConversion("Hardware encode unavailable; using compatible VP8", split ? 0.15 : 0);
                }
                await Convert(false, cancellation);
            }

            async Task PrepareVideo(CancellationToken cancellation)
            {
                if (copyVideo)
                {
                    var copyPath = h264 ? SafePath.Child(output, "video.mp4") : videoPath;
                    try
                    {
                        if (h264)
                        {
                            // Set the first presentation time to zero. Moving the first
                            // decode time to zero would delay video with B-frames.
                            var shift = (-(double)videoStream["start_time"]).ToString("R", CultureInfo.InvariantCulture);
                            await WorkerProcess.Run(_settings.FfmpegPath, new[]
                            {
                                "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-copyts", "-itsoffset", shift,
                                "-i", original, "-map", "0:V:0", "-an", "-c:v", "copy", "-avoid_negative_ts", "disabled",
                                "-movflags", "+faststart", copyPath
                            }, output, null, null, cancellation, 7200, background: true, limitCpu: true, mediaWorker: true);
                            var info = JObject.Parse(await WorkerProcess.Run(_settings.FfprobePath, new[]
                            {
                                "-v", "error", "-show_streams", "-of", "json", copyPath
                            }, output, null, null, cancellation, 60));
                            var stream = info["streams"]?.SingleOrDefault();
                            if ((string)stream?["codec_name"] != "h264" ||
                                !(Math.Abs((double?)stream?["start_time"] ?? double.NaN) <= 0.001) ||
                                !((double?)stream?["duration"] > 0) ||
                                (int?)stream?["width"] != (int?)videoStream["width"] ||
                                (int?)stream?["height"] != (int?)videoStream["height"])
                                throw new InvalidDataException("Invalid MP4 video timing or dimensions.");
                        }
                        else await Convert(true, cancellation);
                        // Decode the complete output before allowing any copied stream into the library.
                        ReportConversion("Validating copied video", 0.90);
                        var threads = WorkerProcess.FrameBudget.Level == 0 ? Math.Clamp(Environment.ProcessorCount / 4, 2, 6) : 2;
                        await WorkerProcess.Run(_settings.FfmpegPath, new[]
                        {
                            "-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-threads", threads.ToString(CultureInfo.InvariantCulture),
                            "-i", copyPath, "-map", "0:V:0", "-an", "-f", "null", "-"
                        }, output, null, null, cancellation, 7200, background: true, limitCpu: true, mediaWorker: true);
                        if (h264) videoFile = "video.mp4";
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or Newtonsoft.Json.JsonException)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        File.Delete(copyPath);
                        ReportConversion("Video copy failed; encoding compatible video", split ? 0.15 : 0);
                    }
                }
                await EncodeVideo(cancellation);
            }

            if (parallel)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                async Task RunPart(Func<CancellationToken, Task> part)
                {
                    try { await part(linked.Token); }
                    catch { linked.Cancel(); throw; }
                }
                await Task.WhenAll(RunPart(PrepareAudio), RunPart(PrepareVideo));
            }
            else
            {
                if (split) await PrepareAudio(token);
                await PrepareVideo(token);
            }
            progress?.Invoke("Saving artwork and verifying video", 0.95);
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", original,
                "-map", "0:V:0", "-frames:v", "1", "-update", "1", SafePath.Child(output, "album.jpg")
            }, output, null, null, token, 60, background: true, limitCpu: true, mediaWorker: true);
            var preparedVideo = JObject.Parse(await WorkerProcess.Run(_settings.FfprobePath, new[]
            { "-v", "error", "-show_format", "-of", "json", SafePath.Child(output, videoFile, true) }, output, null, null, token, 60));
            return new PreparedMedia
            {
                DurationSeconds = duration,
                VideoFile = videoFile,
                VideoStartMilliseconds = -(long)Math.Round(videoDelay * 1000),
                VideoEndMilliseconds = (long)Math.Round(((double?)preparedVideo["format"]?["duration"] ?? duration - videoDelay) * 1000)
            };
        }
        private static string[] VaapiDevices()
        {
            try
            {
                if (!Directory.Exists("/dev/dri")) return Array.Empty<string>();
                return Directory.GetFiles("/dev/dri", "renderD*").OrderByDescending(device =>
                {
                    try { return File.ReadAllText("/sys/class/drm/" + Path.GetFileName(device) + "/device/vendor").Trim() == "0x1002"; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
                }).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
    }
}
