#if UNITY_EDITOR_LINUX || (UNITY_STANDALONE_LINUX && !UNITY_EDITOR)
using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using YARG.Core.Logging;
using YARG.RemoteLibrary;

public partial class YargVideoPlayer
{
    private CancellationTokenSource _probe;
    private FfmpegVideo _decoder;
    private Texture2D _frameTexture;
    private Action<byte[]> _upload;
    private bool _framesPlaying, _frameSeek, _frameFailed;
    private float _frameSpeed = 1;
    private double _frameClock, _frameDeadline;
    private double? _sourceClock;

    private async void PrepareLinuxVideo()
    {
        ReleaseLinuxVideo();
        var target = _unityVideoPlayer.targetTexture;
        if (target == null)
        {
            PrepareUnityVideo();
            return;
        }

        var settings = RemoteLibraryRuntime.Existing?.Settings;
        var path = _url;
        int width = target.width, height = target.height;
        using var probe = _probe = new CancellationTokenSource();
        try
        {
            var decoder = await Task.Run(() => FfmpegVideo.Probe(path, settings?.FfprobePath ?? "ffprobe",
                settings?.FfmpegPath ?? "ffmpeg", width, height, probe.Token));
            if (probe.IsCancellationRequested) return;
            if (decoder != null)
            {
                _unityVideoPlayer.enabled = false;
                _decoder = decoder;
                _upload = UploadFrame;
                SeekFrames(0);
                return;
            }
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (probe.IsCancellationRequested) return;
            YargLogger.LogWarning("[YargVideoPlayer] Trying Unity VideoPlayer after video probe failed: " + ex.Message);
        }
        finally
        {
            if (_probe == probe) _probe = null;
        }
        PrepareUnityVideo();
    }

    private void SeekFrames(double seconds)
    {
        _frameClock = Math.Max(0, Math.Min(seconds, _decoder.Duration - 1.0 / 30));
        _sourceClock = null;
        _frameFailed = false;
        _frameSeek = true;
        _frameDeadline = Time.realtimeSinceStartupAsDouble + 10;
        _decoder.Seek(_frameClock);
    }

    private void PlayFrames()
    {
        if (_frameFailed) return;
        if (!_frameSeek && _decoder.Presented < 0) SeekFrames(0);
        _framesPlaying = true;
    }

    private void StopFrames()
    {
        _framesPlaying = _frameSeek = false;
        _unityPresentedTime = -1;
        _frameClock = 0;
        _sourceClock = null;
        _decoder.Stop();
    }

    private void ReleaseLinuxVideo()
    {
        _probe?.Cancel();
        if (_decoder != null) StopFrames();
        _decoder = null;
        if (_frameTexture != null) Destroy(_frameTexture);
        _frameTexture = null;
    }

    private void UploadFrame(byte[] pixels)
    {
        if (_frameTexture == null)
            _frameTexture = new Texture2D(_decoder.Width, _decoder.Height, TextureFormat.RGBA32, false);
        _frameTexture.LoadRawTextureData(pixels);
        _frameTexture.Apply(false, false);
        Graphics.Blit(_frameTexture, _unityVideoPlayer.targetTexture);
    }

    private void LateUpdate()
    {
        if (_decoder == null || (!_framesPlaying && !_frameSeek)) return;

        if (!_frameSeek)
        {
            // BackgroundManager supplies song time in Update. Independent venue loops use real time.
            _frameClock = _sourceClock ?? _frameClock + Time.unscaledDeltaTime * _frameSpeed;
            _sourceClock = null;
            if (_frameClock >= _decoder.Duration)
            {
                if (!_isLooping)
                {
                    _framesPlaying = false;
                    _decoder.Stop();
                    return;
                }
                SeekFrames(_frameClock % _decoder.Duration);
            }
            else if (Math.Abs(_frameClock - _decoder.Presented) > MaximumUnityClockDrift &&
                Time.realtimeSinceStartupAsDouble >= _nextClockCorrection)
            {
                // A slow decoder or a stalled game frame must not leave video permanently behind the song.
                SeekFrames(_frameClock);
            }
        }

        try
        {
            if (!_decoder.Present(_frameClock, _upload))
            {
                if (_frameSeek && (_decoder.Ended || Time.realtimeSinceStartupAsDouble >= _frameDeadline))
                    throw new InvalidOperationException("No video frame was available after seeking.");
                return;
            }
        }
        catch (Exception ex)
        {
            bool notify = _frameSeek && !_preparing;
            StopFrames();
            _frameFailed = true;
            _preparing = false;
            YargLogger.LogError("[YargVideoPlayer] FFmpeg playback failed: " + ex.Message);
            if (notify) seekCompleted?.Invoke(this);
            return;
        }
        _unityPresentedTime = _decoder.Presented;
        if (!_frameSeek) return;
        _frameSeek = false;
        _nextClockCorrection = Time.realtimeSinceStartupAsDouble + UnityClockCorrectionInterval;
        if (_preparing)
        {
            _preparing = false;
            YargLogger.LogInfo($"[YargVideoPlayer] FFmpeg video prepared: {_decoder.Width}x{_decoder.Height}");
            prepareCompleted?.Invoke(this);
        }
        else seekCompleted?.Invoke(this);
    }
}
#endif
