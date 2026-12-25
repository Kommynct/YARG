using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YARG.RemoteLibrary
{
    // Local video only. Unity consumes the frames on its render surface and YARG owns the audio.
    internal sealed class FfmpegVideo : IDisposable
    {
        private const int FrameRate = 30;
        private const int BufferCount = 3;
        private const string Containers = "matroska,webm,mov,mp4,m4a,3gp,3g2,mj2,ogg,avi";
        private readonly string _path, _ffmpeg;
        private readonly byte[][] _buffers = new byte[BufferCount][];
        private Task _worker = Task.CompletedTask;
        private CancellationTokenSource _cancel;
        private StreamState _stream;

        public int Width { get; }
        public int Height { get; }
        public double Duration { get; }
        public double Presented { get; private set; } = -1;
        public Task Completion => _worker;
        public bool Ended => _worker.IsCompleted && (_stream == null || _stream.Consumed == Volatile.Read(ref _stream.Produced));

        // Each seek starts a new timeline. A retired producer finishes before its buffers are reused.
        private sealed class StreamState
        {
            public readonly SemaphoreSlim Slots = new SemaphoreSlim(BufferCount);
            public readonly double Start;
            public int Produced;
            public int Consumed;
            public StreamState(double start) => Start = start;
        }

        private FfmpegVideo(string path, string ffmpeg, int width, int height, double duration)
        {
            _path = path;
            _ffmpeg = ffmpeg;
            Width = width;
            Height = height;
            Duration = duration;
        }

        public static async Task<FfmpegVideo> Probe(string path, string ffprobe, string ffmpeg,
            int targetWidth, int targetHeight, CancellationToken token)
        {
            if (targetWidth <= 0 || targetHeight <= 0 || !Path.IsPathRooted(path) || !File.Exists(path))
                return null;
            var probe = JObject.Parse(await WorkerProcess.Run(ffprobe, new[]
            {
                "-v", "error", "-protocol_whitelist", "file", "-format_whitelist", Containers,
                "-select_streams", "V:0", "-show_entries", "stream=codec_name,width,height,duration:format=duration",
                "-of", "json", path
            }, Path.GetDirectoryName(path), null, null, token, 10));
            var video = probe["streams"]?.First;
            if (video == null) throw new InvalidDataException("No video stream found.");
            if ((string)video["codec_name"] == "vp8" &&
                string.Equals(Path.GetExtension(path), ".webm", StringComparison.OrdinalIgnoreCase)) return null;

            double duration = (double?)video["duration"] ?? (double?)probe["format"]?["duration"] ?? 0;
            int width = (int?)video["width"] ?? 0, height = (int?)video["height"] ?? 0;
            if (!(duration > 0) || double.IsInfinity(duration) || width <= 0 || height <= 0)
                throw new InvalidDataException("Invalid video dimensions or duration.");

            // Bound the pipe bandwidth and fit the source inside the existing Unity texture.
            double scale = Math.Min(1, Math.Min(1920.0 / targetWidth, 1080.0 / targetHeight));
            scale = Math.Min(scale, Math.Max((double)width / targetWidth, (double)height / targetHeight));
            int Even(int size) => Math.Max(2, (int)(size * scale) & ~1);
            return new FfmpegVideo(path, ffmpeg, Even(targetWidth), Even(targetHeight), duration);
        }

        public void Seek(double seconds)
        {
            Stop();
            var state = _stream = new StreamState(Math.Max(0, seconds));
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            var previous = _worker;
            _worker = Task.Run(async () =>
            {
                try { await previous; }
                catch (Exception) { /* Superseded playback cannot report into the new timeline. */ }
                token.ThrowIfCancellationRequested();
                var filter = $"fps={FrameRate}:start_time=0,scale={Width}:{Height}:force_original_aspect_ratio=decrease:flags=bilinear," +
                    $"pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2,setsar=1,vflip";
                await WorkerProcess.Run(_ffmpeg, new[]
                {
                    "-nostdin", "-v", "error", "-protocol_whitelist", "file", "-format_whitelist", Containers,
                    "-ss", state.Start.ToString("F6", CultureInfo.InvariantCulture), "-threads", "2", "-i", _path,
                    "-map", "0:V:0", "-an", "-sn", "-dn", "-filter_threads", "2", "-vf", filter,
                    "-pix_fmt", "rgba", "-threads", "1", "-f", "rawvideo", "pipe:1"
                }, Path.GetDirectoryName(_path), null, null, token, timeoutSeconds: 86400,
                    readOutput: (pipe, ct) => ReadFrames(pipe, state, ct));
            });
        }

        private async Task<string> ReadFrames(Stream pipe, StreamState state, CancellationToken token)
        {
            // Read on a worker thread. Cancellation closes the pipe even on Unity's Mono runtime.
            await Task.Yield();
            while (true)
            {
                state.Slots.Wait(token);
                int index = state.Produced % BufferCount;
                var buffer = _buffers[index] ??= new byte[Width * Height * 4];
                int used = 0;
                while (used < buffer.Length)
                {
                    int count = pipe.Read(buffer, used, buffer.Length - used);
                    if (count == 0)
                    {
                        if (used != 0) throw new EndOfStreamException("Incomplete video frame.");
                        return "";
                    }
                    used += count;
                }
                Interlocked.Increment(ref state.Produced);
            }
        }

        public bool Present(double seconds, Action<byte[]> upload)
        {
            var state = _stream;
            if (state == null) return false;
            if (_worker.IsFaulted) throw _worker.Exception.GetBaseException();
            int ready = Volatile.Read(ref state.Produced);
            int wanted = (int)Math.Floor((seconds - state.Start) * FrameRate + 1e-6);
            int frame = Math.Min(ready - 1, wanted);
            if (frame < state.Consumed) return false;
            upload(_buffers[frame % BufferCount]);
            Presented = state.Start + (double)frame / FrameRate;
            state.Slots.Release(frame + 1 - state.Consumed);
            state.Consumed = frame + 1;
            return true;
        }

        public void Stop()
        {
            _stream = null;
            Presented = -1;
            if (_cancel == null) return;
            var cancel = _cancel;
            _cancel = null;
            cancel.Cancel();
            _ = _worker.ContinueWith(task =>
            {
                _ = task.Exception;
                cancel.Dispose();
            }, TaskScheduler.Default);
        }

        public void Dispose() => Stop();
    }
}
