using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace IcedPicViewer.Controls;

/// <summary>
/// Software-rendered LibVLC video surface for WinUI (Image + WriteableBitmap).
/// Deliberately no HWND VideoView — avoids airspace/child-window issues.
/// </summary>
/// <remarks>
/// Frame handoff is triple-buffered and drop-oldest: VLC renders into its
/// pinned buffer, <see cref="Display"/> copies the latest frame into a pooled
/// snapshot (recycling any unconsumed snapshot), and a single coalesced UI
/// callback writes whichever snapshot is newest into the WriteableBitmap.
/// That avoids a fresh multi-MB <c>byte[]</c> per frame and prevents an
/// unbounded dispatcher queue when the UI falls behind (4K @ 30 fps is
/// ~1 GB/s of pixel traffic otherwise).
/// </remarks>
public sealed class VlcImageSurface : UserControl, IDisposable
{
    private static readonly byte[] FourccRv32 = "RV32"u8.ToArray();

    public static readonly DependencyProperty MediaPlayerProperty =
        DependencyProperty.Register(
            nameof(MediaPlayer),
            typeof(MediaPlayer),
            typeof(VlcImageSurface),
            new PropertyMetadata(null, OnMediaPlayerChanged));

    private readonly Image _image = new()
    {
        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private MediaPlayer? _player;
    private WriteableBitmap? _bitmap;
    private byte[]? _buffer;
    private GCHandle _bufferHandle;
    private int _width;
    private int _height;
    private int _pitch;
    private MediaPlayer? _callbacksPlayer;
    private bool _disposed;
    private readonly object _frameLock = new();

    // Latest snapshot waiting for the UI thread (only one is kept; Display
    // recycles an older unconsumed snapshot back into the pool).
    private byte[]? _latestSnapshot;
    private int _snapshotWidth;
    private int _snapshotHeight;
    private int _snapshotPitch;
    private bool _uiUpdateQueued;

    // Bumped whenever the format is (re)configured or freed, so a queued UI
    // callback from an old format exits without touching the new state.
    private int _formatGeneration;

    // Recycled snapshot buffers. Access guarded by _frameLock.
    private readonly Stack<byte[]> _bufferPool = new();

    public VlcImageSurface()
    {
        Content = _image;
    }

    public MediaPlayer? MediaPlayer
    {
        get => (MediaPlayer?)GetValue(MediaPlayerProperty);
        set => SetValue(MediaPlayerProperty, value);
    }

    private static void OnMediaPlayerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VlcImageSurface surface) return;
        surface.DetachCallbacks();
        surface._player = e.NewValue as MediaPlayer;
        surface.AttachCallbacks();
    }

    private void AttachCallbacks()
    {
        if (_player is null || ReferenceEquals(_callbacksPlayer, _player)) return;
        try
        {
            _player.SetVideoFormatCallbacks(VideoFormat, Cleanup);
            _player.SetVideoCallbacks(Lock, null, Display);
            _callbacksPlayer = _player;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"VlcImageSurface.AttachCallbacks: {ex.Message}");
        }
    }

    private void DetachCallbacks()
    {
        // Do not call back into libvlc from the UI thread here: the service
        // stops the player asynchronously on a worker, and SetVideo*Callbacks
        // may wait for the vout/decoder threads. Keeping the callbacks and the
        // pinned frame buffer alive until VLC's Cleanup callback (or the next
        // playback's VideoFormat) avoids both the UI stall and a use-after-free
        // on the pinned buffer while the old player is still winding down.
        _player = null;
    }

    private uint VideoFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        Marshal.Copy(FourccRv32, 0, chroma, 4);

        var w = (int)width;
        var h = (int)height;
        lock (_frameLock)
        {
            FreeBufferCore();
            _width = w;
            _height = h;
            _pitch = w * 4;
            pitches = (uint)_pitch;
            lines = (uint)h;
            _buffer = new byte[_pitch * h];
            _bufferHandle = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
        }

        _dispatcher.TryEnqueue(() =>
        {
            try
            {
                if (_disposed) return;
                _bitmap = new WriteableBitmap(w, h);
                _image.Source = _bitmap;
            }
            catch (Exception ex)
            {
                Trace.TraceError($"VlcImageSurface bitmap create: {ex.Message}");
            }
        });

        return 1;
    }

    private void Cleanup(ref IntPtr opaque) => FreeBuffer();

    private IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        lock (_frameLock)
        {
            if (!_bufferHandle.IsAllocated || _buffer is null)
                return IntPtr.Zero;
            Marshal.WriteIntPtr(planes, _bufferHandle.AddrOfPinnedObject());
            return IntPtr.Zero;
        }
    }

    private void Display(IntPtr opaque, IntPtr picture)
    {
        int generation;
        lock (_frameLock)
        {
            if (_buffer is null || _width <= 0 || _height <= 0) return;
            var length = _buffer.Length;
            var snapshot = _bufferPool.Count > 0 ? _bufferPool.Pop() : null;
            if (snapshot is null || snapshot.Length != length)
                snapshot = new byte[length];
            System.Buffer.BlockCopy(_buffer, 0, snapshot, 0, length);

            if (_latestSnapshot is not null)
            {
                // Drop the previous unconsumed frame — only the newest matters.
                _bufferPool.Push(_latestSnapshot);
            }
            _latestSnapshot = snapshot;
            _snapshotWidth = _width;
            _snapshotHeight = _height;
            _snapshotPitch = _pitch;
            if (_uiUpdateQueued) return;
            _uiUpdateQueued = true;
            generation = _formatGeneration;
        }

        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => DrainLatestFrame(generation));
    }

    /// <summary>
    /// UI thread: writes one newest snapshot into the WriteableBitmap. If
    /// another frame arrived while uploading, re-queues one callback instead of
    /// tight-looping inside a single dispatcher item — that keeps input/render
    /// messages flowing even when the machine cannot keep up with the video.
    /// </summary>
    private void DrainLatestFrame(int generation)
    {
        if (_disposed) return;

        byte[] snapshot;
        int w, h, pitch;
        lock (_frameLock)
        {
            if (generation != _formatGeneration)
            {
                // A newer format already reset _uiUpdateQueued; do not
                // touch it here or we could clear the new generation's
                // queued flag.
                return;
            }
            var latest = _latestSnapshot;
            if (latest is null)
            {
                _uiUpdateQueued = false;
                return;
            }
            snapshot = latest;
            _latestSnapshot = null;
            w = _snapshotWidth;
            h = _snapshotHeight;
            pitch = _snapshotPitch;
        }

        try
        {
            if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
            {
                _bitmap = new WriteableBitmap(w, h);
                _image.Source = _bitmap;
            }

            using (var stream = _bitmap.PixelBuffer.AsStream())
            {
                if (pitch == w * 4)
                {
                    stream.Write(snapshot, 0, Math.Min(snapshot.Length, pitch * h));
                }
                else
                {
                    for (var y = 0; y < h; y++)
                        stream.Write(snapshot, y * pitch, w * 4);
                }
            }

            _bitmap.Invalidate();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"VlcImageSurface.Display: {ex.Message}");
        }
        finally
        {
            lock (_frameLock)
            {
                _bufferPool.Push(snapshot);
            }
        }

        bool more;
        lock (_frameLock)
        {
            if (generation != _formatGeneration)
            {
                return;
            }
            more = _latestSnapshot is not null;
            if (!more)
            {
                _uiUpdateQueued = false;
            }
        }

        if (more && !_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => DrainLatestFrame(generation)))
        {
            lock (_frameLock)
            {
                if (generation == _formatGeneration) _uiUpdateQueued = false;
            }
        }
    }

    private void FreeBuffer()
    {
        lock (_frameLock)
        {
            FreeBufferCore();
        }
    }

    private void FreeBufferCore()
    {
        if (_bufferHandle.IsAllocated)
            _bufferHandle.Free();
        _buffer = null;
        _latestSnapshot = null;
        _bufferPool.Clear();
        _formatGeneration++;
        _uiUpdateQueued = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachCallbacks();
        _callbacksPlayer = null;
        FreeBuffer();
        _image.Source = null;
        _bitmap = null;
    }
}
