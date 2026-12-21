#if (UNITY_EDITOR_LINUX || UNITY_STANDALONE_LINUX || UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX || UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN)
#define VLC_SUPPORTED
#endif

using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Video;
using YARG.Core.Logging;

/// <summary>
/// Video player wrapper that tries VLC (via vlc-unity) first,
/// falling back to Unity's built-in VideoPlayer if VLC native
/// binaries are not available. On platforms without a native plugin
/// (e.g. WSA), the VLC code path is compiled out entirely
/// (see VLC_SUPPORTED) and the class behaves as a thin Unity VideoPlayer wrapper.
/// </summary>
public class YargVideoPlayer : MonoBehaviour
{
    [SerializeField] private VideoPlayer _unityVideoPlayer;

#if VLC_SUPPORTED
    [SerializeField] private LibVLCSharp.VLCMediaPlayer _vlcPlayer;
    private bool _usingVLC = false;
    private bool _vlcPlayRequested;
#endif

    private string _url = "";
    private bool _isLooping = false;
    private bool _playerEnabled = true;
    private bool _preparing;
    private const double MaximumUnityClockDrift = 0.5;
    private const double UnityClockCorrectionInterval = 1;
    private double _unityPresentedTime = -1;
    private double _unitySeekDeadline;
    private double _nextClockCorrection;
    private double? _clockSeekStarted;
    private double _clockSeekLatency = 0.25;

    public bool isResynchronizing => Time.realtimeSinceStartupAsDouble < _unitySeekDeadline;

    // Unity's time getter can retain the last seek position while video is
    // playing. Diagnostics use the frameReady presentation index instead.
    public double presentedTime
    {
        get
        {
#if VLC_SUPPORTED
            if (_usingVLC) return time;
#endif
            return _unityPresentedTime >= 0 ? _unityPresentedTime : time;
        }
    }

    // ─── Properties matching VideoPlayer API ───

    public string url
    {
        get => _url;
        set => _url = value;
    }

    public RenderTexture targetTexture
    {
        get
        {
#if VLC_SUPPORTED
            if (_usingVLC && _vlcPlayer != null)
            {
                return _vlcPlayer.OutputTexture;
            }
#endif
            return _unityVideoPlayer.targetTexture;
        }
        set
        {
#if VLC_SUPPORTED
            if (_usingVLC && _vlcPlayer != null && value != null)
            {
                YargLogger.LogInfo("[YargVideoPlayer] Ignoring external output texture in vlc mode");
            }
#endif
            // Always set on the built-in player too, so we can fall back to it.
            _unityVideoPlayer.targetTexture = value;
        }
    }

    /// <summary>
    /// Controls whether the underlying player (VLC or VideoPlayer) is enabled.
    /// Does NOT control this MonoBehaviour's Update loop.
    /// </summary>
    public bool playerEnabled
    {
        get => _playerEnabled;
        set
        {
            _playerEnabled = value;
#if VLC_SUPPORTED
            if (_usingVLC)
            {
                if (_vlcPlayer != null)
                    _vlcPlayer.enabled = value;
            }
            else
#endif
            {
                if (_unityVideoPlayer != null)
                    _unityVideoPlayer.enabled = value;
            }
        }
    }

    public double time
    {
#if VLC_SUPPORTED
        get => _usingVLC && _vlcPlayer != null ? _vlcPlayer.Time / 1000.0 : _unityVideoPlayer.time;
#else
        get => _unityVideoPlayer.time;
#endif
        set
        {
            YargLogger.LogFormatDebug("YargVideoPlayer::SetTime {0}", value);
#if VLC_SUPPORTED
            if (_usingVLC && _vlcPlayer != null)
            {
                _vlcPlayer.SetTime((long)(value * 1000));
                // LibVLC's SetTime (SeekTo) is synchronous, so the seek has already
                // completed. VLC exposes no async seek-completion callback, so fire
                // seekCompleted here so BackgroundManager.OnVideoSeeked can resume
                // playback, reset _videoSeeking and (optionally) unpause the game.
                seekCompleted?.Invoke(this);
                return;
            }
#endif
            _unitySeekDeadline = Time.realtimeSinceStartupAsDouble + 2;
            _unityVideoPlayer.time = value;
        }
    }

    public double length
    {
#if VLC_SUPPORTED
        get => _usingVLC && _vlcPlayer != null ? _vlcPlayer.MediaPlayer.Length / 1000000.0 : _unityVideoPlayer.length;
#else
        get => _unityVideoPlayer.length;
#endif
    }

    public float playbackSpeed
    {
#if VLC_SUPPORTED
        get => _usingVLC && _vlcPlayer != null ? _vlcPlayer.MediaPlayer.Rate : _unityVideoPlayer.playbackSpeed;
#else
        get => _unityVideoPlayer.playbackSpeed;
#endif
        set
        {
#if VLC_SUPPORTED
            if (_usingVLC && _vlcPlayer != null)
                _vlcPlayer.MediaPlayer.SetRate(value);
            else if (_unityVideoPlayer != null)
                _unityVideoPlayer.playbackSpeed = value;
#else
            if (_unityVideoPlayer != null)
                _unityVideoPlayer.playbackSpeed = value;
#endif
        }
    }

    public bool isLooping
    {
#if VLC_SUPPORTED
        get => _usingVLC ? _isLooping : _unityVideoPlayer.isLooping;
        set
        {
            _isLooping = value;
            if (!_usingVLC)
                _unityVideoPlayer.isLooping = value;
        }
#else
        get => _unityVideoPlayer.isLooping;
        set => _unityVideoPlayer.isLooping = value;
#endif
    }

    public bool isPaused
    {
#if VLC_SUPPORTED
        get => _usingVLC && _vlcPlayer != null
            ? !_vlcPlayer.MediaPlayer.IsPlaying
            : !_unityVideoPlayer.isPlaying;
#else
        get => !_unityVideoPlayer.isPlaying;
#endif
    }

    public Camera targetCamera => _unityVideoPlayer?.targetCamera;

    // ─── Events ───

    public event Action<YargVideoPlayer> prepareCompleted;
    public event Action<YargVideoPlayer> seekCompleted;

    // ─── Methods ───

    public void Prepare()
    {
        _preparing = true;
        _unityPresentedTime = -1;
        _unitySeekDeadline = 0;
        _nextClockCorrection = 0;
        _clockSeekStarted = null;
#if VLC_SUPPORTED
        if (_usingVLC && _vlcPlayer != null)
        {
            // Local files do not need asynchronous metadata parsing. The
            // bundled runtime supports Open/Play, but not the newer parser API
            // used by this SDK's OpenAsync (libvlc_parser_queue).
            _vlcPlayRequested = false;
            try { _vlcPlayer.Open(_url); }
            catch (Exception ex) { RecoverVideoPlayback("VLC could not open the video: " + ex.Message); }
            StartCoroutine(WatchVLCPreparation());
            return;
        }
#endif
        // Unity VideoPlayer path. Works identically on Windows (VLC compiled out) and
        // on the VLC fallback path, so it must fully configure the player itself:
        // SwitchToVideoPlayerFallback (which also set renderMode) is VLC-only.
        _unityVideoPlayer.url = _url;
        _unityVideoPlayer.renderMode = VideoRenderMode.RenderTexture;
        _unityVideoPlayer.aspectRatio = VideoAspectRatio.FitInside;
        _unityVideoPlayer.timeReference = VideoTimeReference.Freerun;
        _unityVideoPlayer.frameReady -= OnUnityFrameReady;
        _unityVideoPlayer.frameReady += OnUnityFrameReady;
        _unityVideoPlayer.sendFrameReadyEvents = Environment.GetEnvironmentVariable("YARG_VIDEO_DIAGNOSTICS") == "1";
        // (Re)wire native events idempotently so per-song Prepare() calls on a persisted
        // player don't stack seekCompleted handlers. OnUnityVideoPrepared self-unregisters
        // after the first fire; seekCompleted stays attached for every seek.
        _unityVideoPlayer.prepareCompleted -= OnUnityVideoPrepared;
        _unityVideoPlayer.seekCompleted -= OnUnitySeekCompleted;
        _unityVideoPlayer.errorReceived -= OnUnityVideoError;
        _unityVideoPlayer.prepareCompleted += OnUnityVideoPrepared;
        _unityVideoPlayer.seekCompleted += OnUnitySeekCompleted;
        _unityVideoPlayer.errorReceived += OnUnityVideoError;
        _unityVideoPlayer.Prepare();
    }

    public void Play()
    {
#if VLC_SUPPORTED
        if (_usingVLC && _vlcPlayer != null)
        {
            _vlcPlayRequested = true;
            if (_vlcPlayer.MediaPlayer.State == LibVLCSharp.VLCState.Paused)
                _vlcPlayer.MediaPlayer.SetPause(false);
            else
                _vlcPlayer.Play();
            return;
        }
#endif
        if (_unityVideoPlayer != null)
            _unityVideoPlayer.Play();
    }

    public void Pause()
    {
#if VLC_SUPPORTED
        if (_usingVLC && _vlcPlayer != null)
        {
            _vlcPlayRequested = false;
            _vlcPlayer.MediaPlayer.SetPause(true);
            return;
        }
#endif
        if (_unityVideoPlayer != null)
            _unityVideoPlayer.Pause();
    }

    public void Stop()
    {
#if VLC_SUPPORTED
        if (_usingVLC && _vlcPlayer != null)
        {
            _vlcPlayRequested = false;
            _vlcPlayer.Stop();
            return;
        }
#endif
        if (_unityVideoPlayer != null)
            _unityVideoPlayer.Stop();
    }

    // ─── Unity lifecycle ───

    private void Start()
    {
#if VLC_SUPPORTED
        TryInitializeVLC();
#endif
    }

    private void OnDestroy()
    {
#if VLC_SUPPORTED
        if (_vlcPlayer != null)
        {
            try
            {
                _vlcPlayer.Stop();
            }
            catch (Exception ex)
            {
                YargLogger.LogWarning("[YargVideoPlayer] Error stopping VLC player: " + ex.Message);
            }
            Destroy(_vlcPlayer.gameObject);
        }
#endif
    }

    // ─── VLC initialization ───

#if VLC_SUPPORTED
    private void TryInitializeVLC()
    {
#if UNITY_STANDALONE_LINUX || UNITY_EDITOR_LINUX
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore &&
            SystemInfo.graphicsDeviceName.IndexOf("llvmpipe", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            YargLogger.LogInfo("[YargVideoPlayer] Using Unity VideoPlayer for software OpenGL. VLC rejects the software rasterizer.");
            if (_vlcPlayer != null) _vlcPlayer.enabled = false;
            SwitchToVideoPlayerFallback();
            return;
        }
#endif
        try
        {
            _vlcPlayer.enabled = true;
            _vlcPlayer.playOnAwake = false;
            _vlcPlayer.flipTextureX = true;
            _vlcPlayer.flipTextureY = true;
            _vlcPlayer.logPlayerActivity = false;
            _vlcPlayer.OnTextureResized += OnVLCTextureResized;
            _vlcPlayer.OnPlayerStateChanged.AddListener(OnVLCStateChanged);

            if (!_vlcPlayer.enabled || !_vlcPlayer.didAwake || _vlcPlayer.MediaPlayer == null)
            {
                throw new InvalidOperationException("VLC player failed initialization");
            }

            if (LibVLCSharp.VLCMediaPlayer.LibVLC == null)
            {
                _usingVLC = false;
                YargLogger.LogInfo("[YargVideoPlayer] VLC not available, using Unity VideoPlayer");
                SwitchToVideoPlayerFallback();
                return;
            }

            _usingVLC = true;
            YargLogger.LogInfo("[YargVideoPlayer] VLC initialized successfully");
        }
        catch (Exception ex)
        {
            YargLogger.LogInfo("[YargVideoPlayer] VLC initialization failed, falling back to Unity VideoPlayer: " + ex.Message);
            _usingVLC = false;
            if (_vlcPlayer != null)
            {
                _vlcPlayer = null;
            }
            SwitchToVideoPlayerFallback();
        }
    }

    private void OnVLCTextureResized(RenderTexture texture)
    {
        if (!_usingVLC || !_preparing || texture == null || texture.height == 0)
        {
            return;
        }

        // Keep the decoder and its output texture alive. Stop tears down native
        // output; starting it again can resize the texture and repeat preparation.
        _vlcPlayer.MediaPlayer.SetPause(true);
        _preparing = false;
        YargLogger.LogInfo($"[YargVideoPlayer] VLC video prepared: {texture.width}x{texture.height}");

        prepareCompleted?.Invoke(this);
    }

    private IEnumerator WatchVLCPreparation()
    {
        yield return new WaitForSecondsRealtime(10f);
        if (_usingVLC && _preparing)
            RecoverVideoPlayback("VLC did not produce a video texture within ten seconds.");
    }

    private void OnVLCStateChanged(LibVLCSharp.VLCState state)
    {
        // Texture creation and libVLC pause acknowledgement are asynchronous.
        // If the song started in between, the prepare-time pause arrived late.
        if (_usingVLC && _vlcPlayRequested && state == LibVLCSharp.VLCState.Paused &&
            _vlcPlayer.MediaPlayer?.State == LibVLCSharp.VLCState.Paused)
            _vlcPlayer.MediaPlayer.SetPause(false);

        if (_usingVLC && state == LibVLCSharp.VLCState.Error)
            RecoverVideoPlayback("VLC reported a video playback error.");
    }

    private void RecoverVideoPlayback(string reason)
    {
        YargLogger.LogWarning("[YargVideoPlayer] " + reason + " Retrying the same video with Unity VideoPlayer.");
        _usingVLC = false;
        _vlcPlayer.Stop();
        _vlcPlayer.enabled = false;
        SwitchToVideoPlayerFallback();
        Prepare();
    }

    private void SwitchToVideoPlayerFallback()
    {
        _usingVLC = false;
        _unityVideoPlayer.enabled = true;
        _unityVideoPlayer.url = _url;
        _unityVideoPlayer.renderMode = VideoRenderMode.RenderTexture;
        _unityVideoPlayer.aspectRatio = VideoAspectRatio.FitInside;
        // prepareCompleted/seekCompleted are wired in Prepare() instead, so the Unity
        // path stays identical whether we got here via fallback or via a VLC-less build.
    }
#endif

    public void SynchronizeSourceTime(double sourceTime)
    {
#if VLC_SUPPORTED
        if (_usingVLC) return;
#endif
        if (!_unityVideoPlayer.isPrepared) return;
        if (_unityVideoPlayer.timeReference != VideoTimeReference.ExternalTime)
        {
            _unityVideoPlayer.timeReference = VideoTimeReference.ExternalTime;
            _unityVideoPlayer.sendFrameReadyEvents = true;
            if (_unityVideoPlayer.canSetSkipOnDrop) _unityVideoPlayer.skipOnDrop = true;
        }

        var targetTime = Math.Max(0, sourceTime);
        _unityVideoPlayer.externalReferenceTime = targetTime;
        var now = Time.realtimeSinceStartupAsDouble;

        // Some Unity video backends keep advancing at the original clock after
        // a late prepare. Compare the presented frame and correct persistent drift.
        if (!_unityVideoPlayer.isPlaying || !_unityVideoPlayer.canSetTime || _unityPresentedTime < 0 ||
            isResynchronizing || now < _nextClockCorrection || targetTime >= _unityVideoPlayer.length)
            return;
        if (Math.Abs(_unityPresentedTime - targetTime) <= MaximumUnityClockDrift) return;

        _nextClockCorrection = now + UnityClockCorrectionInterval;
        _clockSeekStarted = now;
        // The audio clock keeps running while the decoder seeks. Compensate only
        // for clock corrections, leaving explicit player seeks at the requested time.
        var predictedTime = targetTime + _clockSeekLatency * _unityVideoPlayer.playbackSpeed;
        time = Math.Min(predictedTime, _unityVideoPlayer.length - 1 / Math.Max(1, _unityVideoPlayer.frameRate));
    }

    private void OnUnityFrameReady(VideoPlayer player, long frameIndex)
    {
        if (frameIndex >= 0 && player.frameRate > 0)
            _unityPresentedTime = frameIndex / player.frameRate;
    }

    private void OnUnityVideoPrepared(VideoPlayer vp)
    {
        _preparing = false;
        _unityVideoPlayer.prepareCompleted -= OnUnityVideoPrepared;
        YargLogger.LogInfo($"[YargVideoPlayer] Unity video prepared: {vp.width}x{vp.height}");
        prepareCompleted?.Invoke(this);
    }

    private void OnUnitySeekCompleted(VideoPlayer vp)
    {
        _unitySeekDeadline = 0;
        if (_clockSeekStarted is double start)
        {
            var elapsed = Math.Min(0.75, Time.realtimeSinceStartupAsDouble - start);
            _clockSeekLatency = (_clockSeekLatency + elapsed) / 2;
            _clockSeekStarted = null;
        }
        seekCompleted?.Invoke(this);
    }

    private void OnUnityVideoError(VideoPlayer vp, string message)
    {
        YargLogger.LogError(message);
    }
}
