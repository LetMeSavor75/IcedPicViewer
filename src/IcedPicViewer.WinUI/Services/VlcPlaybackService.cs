using System.Diagnostics;
using LibVLCSharp.Shared;

namespace IcedPicViewer.Services;

/// <summary>
/// Process-wide LibVLC + one <see cref="MediaPlayer"/> for WinUI fallback when
/// Windows Media Foundation cannot decode the codec (VP8/WebM, ProRes, …).
/// Windows natives come from the LibVLC NuGet packages.
/// </summary>
/// <remarks>
/// Native LibVLC calls that can block (<see cref="MediaPlayer.Stop"/> joins all
/// VLC threads; initial load / media assignment can take noticeable time) are
/// serialized through <see cref="_opGate"/> and executed on a worker thread.
/// The UI thread only touches the managed skin; closing a video must never
/// freeze the window waiting for VLC to tear down.
/// </remarks>
public sealed class VlcPlaybackService : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _media;
    private bool _disposed;
    private volatile bool _initialized;

    public VlcPlaybackService()
    {
        // Warm LibVLC off the UI thread: the first playback should not freeze
        // the window while native libraries load and the player is created.
        _ = Task.Run(EnsureInitialized);
    }

    public MediaPlayer? Player => _player;

    public bool IsPlaying => _player?.IsPlaying == true;

    public bool IsAvailable => !_disposed && _initialized && _player is not null;

    public event EventHandler? PlayingChanged;

    public void EnsureInitialized()
    {
        if (_initialized || _disposed) return;
        lock (_gate)
        {
            if (_initialized || _disposed) return;
            try
            {
                LibVLCSharp.Shared.Core.Initialize();
                _libVlc = new LibVLC("--no-video-title-show", "--quiet");
                _player = new MediaPlayer(_libVlc);
                _player.Playing += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
                _player.Paused += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
                _player.Stopped += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
                _player.EndReached += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
                _initialized = true;
                Trace.TraceInformation("VlcPlaybackService (WinUI): LibVLC ready");
            }
            catch (Exception ex)
            {
                Trace.TraceError($"VlcPlaybackService (WinUI) init failed: {ex.Message}");
            }
        }
    }

    public double Volume
    {
        get => (_player?.Volume ?? 100) / 100.0;
        set
        {
            var player = _player;
            if (player is null) return;
            try
            {
                player.Volume = (int)Math.Clamp(Math.Round(value * 100), 0, 100);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceWarning($"VlcPlaybackService.Volume: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Waits for any pending stop, then creates the media and assigns it to
    /// the player on a worker thread. Safe to await from the UI thread.
    /// </summary>
    public async Task<bool> LoadPathAsync(string path, CancellationToken ct = default)
    {
        if (_disposed) return false;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

        // Warm-up may still be running on its own worker; wait for it off UI.
        try
        {
            await Task.Run(EnsureInitialized, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        if (_disposed || _libVlc is null || _player is null) return false;

        try
        {
            await _opGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (ct.IsCancellationRequested) return false;
            return await Task.Run(() =>
            {
                try
                {
                    // Any previous Stop() queued ahead of us on _opGate has
                    // already completed; make sure the old media is released
                    // before installing the new one.
                    StopCore();
                    _media = new Media(_libVlc, path, FromType.FromPath);
                    _player.Media = _media;
                    return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"VlcPlaybackService.LoadPath: {ex.Message}");
                    return false;
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _opGate.Release();
        }
    }

    public void Play()
    {
        var player = _player;
        if (player is null) return;
        try
        {
            player.Play();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"VlcPlaybackService.Play: {ex.Message}");
        }
    }

    public void Pause()
    {
        if (_player?.IsPlaying == true)
            _player.Pause();
    }

    public void TogglePlayPause()
    {
        var player = _player;
        if (player is null) return;
        if (player.IsPlaying) player.Pause();
        else player.Play();
    }

    /// <summary>
    /// Non-blocking stop: schedules the native stop/join on a worker thread.
    /// A following <see cref="LoadPathAsync"/> waits on the same gate, so the
    /// old player is fully stopped before new media is installed.
    /// </summary>
    public void Stop()
    {
        if (_disposed) return;
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try
        {
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(StopCore).ConfigureAwait(false);
            }
            finally
            {
                _opGate.Release();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"VlcPlaybackService.Stop: {ex.Message}");
        }

        PlayingChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StopCore()
    {
        try
        {
            var player = _player;
            if (player is not null)
            {
                // Runs on a worker: LibVLC Stop is synchronous and joins the
                // vout/decoder/audio threads. Always call it so VLC's Cleanup
                // callback has run before the next LoadPath installs media.
                player.Stop();
                player.Media = null;
            }
            _media?.Dispose();
            _media = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"VlcPlaybackService.Stop: {ex.Message}");
        }
    }

    public void SeekFraction(double fraction)
    {
        var player = _player;
        if (player is null || !player.IsSeekable) return;
        fraction = Math.Clamp(fraction, 0, 1);
        var len = player.Length;
        if (len <= 0) return;
        player.Time = (long)(len * fraction);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var player = _player;
        var libVlc = _libVlc;
        var media = _media;
        _player = null;
        _libVlc = null;
        _media = null;

        if (player is null && libVlc is null && media is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _opGate.WaitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceWarning($"VlcPlaybackService.Dispose gate: {ex.Message}");
            }
            try
            {
                if (player is not null)
                {
                    try
                    {
                        player.Stop();
                        player.Media = null;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Trace.TraceError($"VlcPlaybackService dispose stop: {ex.Message}");
                    }
                }
                try { media?.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"VlcPlaybackService dispose media: {ex.Message}");
                }
                try { player?.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"VlcPlaybackService dispose player: {ex.Message}");
                }
                try { libVlc?.Dispose(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"VlcPlaybackService dispose libvlc: {ex.Message}");
                }
            }
            finally
            {
                try { _opGate.Release(); } catch (ObjectDisposedException) { }
            }
        });
    }
}
