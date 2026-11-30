using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    public interface IMediaAcquisition
    {
        Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token);
    }

    public sealed class AuthorizedVideoAcquisition : IMediaAcquisition
    {
        private readonly RemoteLibrarySettings _settings;
        public AuthorizedVideoAcquisition(RemoteLibrarySettings settings) { _settings = settings; }
        public async Task<string> Acquire(RemoteTrack track, string workspace, Action<string, double> progress, CancellationToken token)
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
            var arguments = new System.Collections.Generic.List<string>
            {
                "--ignore-config", "--no-playlist", "--progress", "--newline", "--no-warnings", "--no-simulate",
                "--progress-template", @"download:{""downloaded"":%(progress.downloaded_bytes)j,""total"":%(progress.total_bytes_estimate)j}",
                "--print", "after_move:%(id)s",
                "--socket-timeout", "30", "--retries", "3", "--max-filesize", "4G",
                "--js-runtimes", "node:" + _settings.NodePath,
                "--format", "bestvideo+bestaudio/best", "--merge-output-format", "mkv",
                "--remux-video", "mkv", "--ffmpeg-location", WorkerProcess.ResolveExecutable(_settings.FfmpegPath),
                "--output", source
            };
            if (!string.IsNullOrWhiteSpace(_settings.YtDlpCookiesFile))
            {
                if (!File.Exists(_settings.YtDlpCookiesFile)) throw new FileNotFoundException("Configured cookies file is missing.");
                arguments.Add("--cookies"); arguments.Add(_settings.YtDlpCookiesFile);
            }
            arguments.Add("--"); arguments.Add("https://www.youtube.com/watch?v=" + track.VideoId);
            try
            {
                await WorkerProcess.Run(_settings.YtDlpPath, arguments,
                    workspace, null, line =>
                    {
                        if (line.Trim() == track.VideoId) resolvedId = track.VideoId;
                        try
                        {
                            var start = line.IndexOf('{');
                            if (start >= 0)
                            {
                                var status = JObject.Parse(line.Substring(start));
                                var total = (double?)status["total"] ?? 0;
                                progress?.Invoke("acquisition", total > 0 ? ((double?)status["downloaded"] ?? 0) / total : 0);
                            }
                        }
                        catch (Exception) { }
                    }, token, 3600);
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
            Action<string, double> progress = null)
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
            // Pad delayed audio to the source timeline origin. Normalize video timestamps separately,
            // then preserve its original delay through YARG's native video_start_time metadata.
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y", "-i", original,
                "-map", "0:a:0", "-vn", "-af", "aresample=async=1:first_pts=0", "-c:a", "libvorbis", "-q:a", "5", SafePath.Child(output, "song.ogg"),
                "-map", "0:V:0", "-an", "-c:v", "libvpx", "-crf", "10", "-b:v", "2M", "-deadline", "good", "-cpu-used", "4",
                // Keep the original moving visuals, frame rate and display aspect ratio.
                // Bound texture/encoding cost on Linux; never enlarge smaller sources.
                "-vf", "setpts=PTS-STARTPTS,scale=w='trunc(iw*sar*min(1,1080/ih)/2)*2':h='trunc(ih*min(1,1080/ih)/2)*2',setsar=1", "-threads", "2",
                SafePath.Child(output, "video.webm")
            }, output, null, line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.Substring(12), out var time))
                    progress?.Invoke("preparation", Math.Max(0, Math.Min(1, time / (duration * 1000000))));
            }, token, 7200);
            await WorkerProcess.Run(_settings.FfmpegPath, new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", original,
                "-map", "0:V:0", "-frames:v", "1", "-update", "1", SafePath.Child(output, "album.jpg")
            }, output, null, null, token, 60);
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
