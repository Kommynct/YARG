using System;
using System.IO;
using System.Collections.Concurrent;
using System.Globalization;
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

    public sealed class AuthorizedVideoAcquisition : IMediaAcquisition
    {
        public const int PreviewSampleRate = 44100;
        public const int PreviewChannels = 2;
        private const int PreviewSeconds = 12;
        private readonly RemoteLibrarySettings _settings;
        public AuthorizedVideoAcquisition(RemoteLibrarySettings settings) { _settings = settings; }

        private readonly ConcurrentDictionary<string, (Uri Url, DateTime Expiration)> _previewUrls = new();
        private readonly object _previewResolverGate = new();
        private readonly System.Collections.Generic.Dictionary<string, Task<Uri>> _previewResolvers = new();

        public async Task WarmPreview(RemoteTrack track, string directory, CancellationToken token)
        {
            if (_settings.LocalVideos.ContainsKey(track.Identity) ||
                (!_settings.PreviewPermissionConfirmed && !_settings.DownloadPermissionConfirmed)) return;
            track.Validate();
            await ResolvePreviewUrl(track, directory, token);
        }

        public async Task StreamPreview(RemoteTrack track, string directory, Action<byte[], int> onFrames, CancellationToken token)
        {
            track.Validate();
            string[] inputArgs;
            if (_settings.LocalVideos.TryGetValue(track.Identity, out var original))
            {
                int start = Math.Min(45, Math.Max(0, (track.DurationSeconds - PreviewSeconds) / 3));
                inputArgs = new[] { "-ss", start.ToString(CultureInfo.InvariantCulture), "-i", original };
            }
            else
            {
                if (!_settings.PreviewPermissionConfirmed && !_settings.DownloadPermissionConfirmed)
                    throw new InvalidOperationException("YouTube previews are disabled.");
                var url = await ResolvePreviewUrl(track, directory, token);
                inputArgs = new[] { "-rw_timeout", "8000000", "-protocol_whitelist", "https,tls,tcp", "-i", url.AbsoluteUri };
            }

            try
            {
                var arguments = new[] { "-nostdin", "-loglevel", "error" }.Concat(inputArgs).Concat(new[]
                {
                    "-t", PreviewSeconds.ToString(CultureInfo.InvariantCulture), "-vn", "-af", "afade=t=in:d=0.1,afade=t=out:st=11:d=1",
                    "-ar", PreviewSampleRate.ToString(CultureInfo.InvariantCulture), "-ac", PreviewChannels.ToString(CultureInfo.InvariantCulture),
                    "-flush_packets", "1", "-f", "f32le", "pipe:1"
                });
                await WorkerProcess.Run(_settings.FfmpegPath, arguments, directory, null, null, token, 20,
                    background: true, limitCpu: true, mediaWorker: true, onAudioFrames: onFrames);
            }
            catch (IOException)
            {
                _previewUrls.TryRemove(track.Identity, out _);
                // FFmpeg can include the signed media URL in its error output.
                throw new IOException("The preview audio stream could not be opened or decoded.");
            }
        }

        private async Task<Uri> ResolvePreviewUrl(RemoteTrack track, string directory, CancellationToken token)
        {
            if (_previewUrls.TryGetValue(track.Identity, out var cached) && cached.Expiration > DateTime.UtcNow)
                return cached.Url;

            Task<Uri> resolver;
            lock (_previewResolverGate)
            {
                if (!_previewResolvers.TryGetValue(track.Identity, out resolver) || resolver.IsCanceled || resolver.IsFaulted)
                {
                    resolver = FetchPreviewUrl(track, directory, token);
                    _previewResolvers[track.Identity] = resolver;
                    _ = resolver.ContinueWith(completed =>
                    {
                        if (completed.IsFaulted) _ = completed.Exception;
                        lock (_previewResolverGate)
                        {
                            if (_previewResolvers.TryGetValue(track.Identity, out var current) && current == completed)
                                _previewResolvers.Remove(track.Identity);
                        }
                    }, TaskScheduler.Default);
                }
            }
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => cancelled.TrySetResult(true));
            await Task.WhenAny(resolver, cancelled.Task);
            token.ThrowIfCancellationRequested();
            return await resolver;
        }

        private async Task<Uri> FetchPreviewUrl(RemoteTrack track, string directory, CancellationToken token)
        {
            var arguments = new System.Collections.Generic.List<string>
            {
                "--ignore-config", "--no-playlist", "--no-warnings", "--skip-download", "--socket-timeout", "8",
                "--retries", "0", "--format", "bestaudio[protocol=https]",
                "--js-runtimes", "node:" + _settings.NodePath, "--print", "%(id)s %(url)s"
            };
            AddCookies(arguments);
            arguments.Add("--");
            arguments.Add("https://www.youtube.com/watch?v=" + track.VideoId);
            string output;
            try
            {
                output = await WorkerProcess.Run(_settings.YtDlpPath, arguments, directory, null, null, token, 20,
                    background: true, limitCpu: true, mediaWorker: true);
            }
            catch (IOException)
            {
                throw new IOException("YouTube did not provide an audio stream for this preview.");
            }
            var parts = output.Trim().Split(new[] { ' ' }, 2);
            if (parts.Length != 2 || parts[0] != track.VideoId ||
                !Uri.TryCreate(parts[1], UriKind.Absolute, out var url) || !IsPreviewMediaUrl(url))
                throw new InvalidDataException("YouTube did not provide an HTTPS audio stream for the selected video.");
            if (_previewUrls.Count >= 64) _previewUrls.Clear();
            _previewUrls[track.Identity] = (url, DateTime.UtcNow.AddMinutes(5));
            return url;
        }

        internal static bool IsPreviewMediaUrl(Uri url) =>
            url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
            url.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase);

        public async Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token, int maxHeight = 0)
        {
            track.Validate();
            var source = SafePath.Child(workspace, "source.mkv");
            if (_settings.LocalVideos.TryGetValue(track.Identity, out var original))
            {
                // User-selected files may be outside managed storage; copy bytes, never mutate the original.
                using var input = File.OpenRead(original);
                using var output = File.Create(source);
                await input.CopyToAsync(output, 81920, token);
                return source;
            }
            if (!_settings.DownloadPermissionConfirmed)
                throw new InvalidOperationException("Download permission is required. Enable it only for videos you are authorized to download.");
            string resolvedId = null;
            var height = NormalizeVideoHeight(maxHeight == 0 ? _settings.VideoMaxHeight : maxHeight).ToString(CultureInfo.InvariantCulture);
            var arguments = new System.Collections.Generic.List<string>
            {
                "--ignore-config", "--no-playlist", "--progress", "--newline", "--no-warnings", "--no-simulate",
                "--progress-delta", "0.25",
                "--progress-template", "download:yarg-download|%(info.vcodec)s|%(info.acodec)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s",
                "--progress-template", "postprocess:yarg-postprocess|%(progress.postprocessor)s|%(progress.status)s",
                "--print", "after_move:%(id)s",
                "--socket-timeout", "30", "--retries", "3", "--max-filesize", "4G",
                "--js-runtimes", "node:" + _settings.NodePath,
                "--format", $"bestvideo[height<={height}]+bestaudio/best[height<={height}]", "--merge-output-format", "mkv",
                "--remux-video", "mkv", "--ffmpeg-location", WorkerProcess.ResolveExecutable(_settings.FfmpegPath),
                "--output", source
            };
            AddCookies(arguments);
            arguments.Add("--"); arguments.Add("https://www.youtube.com/watch?v=" + track.VideoId);
            try
            {
                void ReadProgress(string line)
                {
                    if (TryReadDownloadProgress(line, out var detail, out var fraction)) progress?.Invoke(detail, fraction);
                }
                await WorkerProcess.Run(_settings.YtDlpPath, arguments,
                    workspace, null, line =>
                    {
                        if (line.Trim() == track.VideoId) resolvedId = track.VideoId;
                        ReadProgress(line);
                    }, token, 3600, background: true, limitCpu: true, onErrorLine: ReadProgress, mediaWorker: true);
            }
            catch (IOException ex) when (ex.Message.IndexOf("Sign in to confirm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ex.Message.IndexOf("Sign in to verify", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidOperationException("YouTube requires authentication for this download. " +
                    "Open Chart plugins and import settings, configure Optional YouTube authentication file with " +
                    "an authorized Netscape cookie export, then retry this import. The selected video was not replaced.", ex);
            }
            if (resolvedId != track.VideoId) throw new InvalidDataException("Acquired media identity was not confirmed by yt-dlp.");
            if (!File.Exists(source) || new FileInfo(source).Length == 0)
                throw new InvalidDataException("The original video was not acquired. No audio-only fallback is allowed.");
            return source;
        }

        internal static bool TryReadDownloadProgress(string line, out string detail, out double fraction)
        {
            detail = "";
            fraction = 0;
            var fields = line.Trim().Split('|');
            if (fields.Length == 3 && fields[0] == "yarg-postprocess" && fields[1] is "Merger" or "VideoRemuxer")
            {
                detail = "Combining audio and video";
                return true;
            }
            if (fields.Length != 6 || fields[0] != "yarg-download" ||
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
        public long VideoStartMilliseconds;
        public long VideoEndMilliseconds;
    }

    public sealed class MediaPreparation
    {
        private readonly RemoteLibrarySettings _settings;
        public MediaPreparation(RemoteLibrarySettings settings) { _settings = settings; }
        public async Task<PreparedMedia> Prepare(string original, string output, CancellationToken token,
            Action<string, double> progress = null, int maxHeight = 0)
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
            // Pad delayed audio to the source timeline origin. Normalize video timestamps separately,
            // then preserve its original delay through YARG's native video_start_time metadata.
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-filter_threads", "1", "-threads", "2", "-y", "-i", original,
                "-map", "0:a:0", "-vn", "-af", "aresample=async=1:first_pts=0", "-c:a", "libvorbis", "-q:a", "5", SafePath.Child(output, "song.ogg"),
                "-map", "0:V:0", "-an", "-c:v", "libvpx", "-crf", "10", "-b:v", height > 1080 ? "8M" : "4M", "-deadline", "good", "-cpu-used", "4",
                // Keep the original moving visuals, frame rate and display aspect ratio.
                // Bound texture/encoding cost on Linux; never enlarge smaller sources.
                "-vf", $"setpts=PTS-STARTPTS,scale=w='trunc(iw*sar*min(1,{height}/ih)/2)*2':h='trunc(ih*min(1,{height}/ih)/2)*2',setsar=1", "-threads", "2",
                SafePath.Child(output, "video.webm")
            }, output, null, line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.Substring(12), out var time))
                    progress?.Invoke("Preparing audio and video", Math.Max(0, Math.Min(1, time / (duration * 1000000))));
            }, token, 7200, background: true, limitCpu: true, mediaWorker: true);
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", original,
                "-map", "0:V:0", "-frames:v", "1", "-update", "1", SafePath.Child(output, "album.jpg")
            }, output, null, null, token, 60, background: true, limitCpu: true, mediaWorker: true);
            var preparedVideo = JObject.Parse(await WorkerProcess.Run(_settings.FfprobePath, new[]
            { "-v", "error", "-show_format", "-of", "json", SafePath.Child(output, "video.webm", true) }, output, null, null, token, 60));
            return new PreparedMedia
            {
                DurationSeconds = duration,
                VideoStartMilliseconds = -(long)Math.Round(videoDelay * 1000),
                VideoEndMilliseconds = (long)Math.Round(((double?)preparedVideo["format"]?["duration"] ?? duration - videoDelay) * 1000)
            };
        }
    }
}
