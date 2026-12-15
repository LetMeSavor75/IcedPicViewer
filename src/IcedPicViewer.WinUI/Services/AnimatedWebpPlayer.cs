// Copyright (c) IcedPicViewer. All rights reserved.

using System.Diagnostics;
using System.Threading.Channels;
using IcedPicViewer.Core.Media;
using IcedPicViewer.Services.Implementations;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using WinImageSource = Microsoft.UI.Xaml.Media.ImageSource;

namespace IcedPicViewer.Services;

/// <summary>
/// Streaming frame source for animated WebP playback.
///
/// <para>
/// A single FFmpeg decoder context is kept open on a worker thread and frames
/// are produced on demand into a small bounded channel (<see cref="PrefetchFrames"/>
/// frames ahead), wrapping each decoded BGRA frame into a SoftwareBitmap on the
/// worker and only calling <see cref="SoftwareBitmapSource.SetBitmapAsync"/> on
/// the UI thread. This replaces the old "decode every frame up front (up to
/// 300 frames / 512 MB) then create every source on the UI thread" behaviour.
/// At end-of-stream the producer seamlessly reopens the file (looping), still
/// ahead of the consumer because of the prefetch queue.
/// </para>
///
/// <para>
/// Thread affinity: construct and call <see cref="NextAsync"/> on the UI
/// thread. Producer continuations capture the UI SynchronizationContext so
/// all SoftwareBitmapSource work stays on the UI thread while FFmpeg decode
/// runs in <see cref="Task.Run(Action)"/>.
/// </para>
/// </summary>
public sealed class AnimatedWebpPlayer : IDisposable
{
    private const int PrefetchFrames = 4;

    private readonly string _path;
    private readonly Channel<(WinImageSource Frame, int DelayMs)> _frames;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _producer;
    private bool _disposed;

    public AnimatedWebpPlayer(string path)
    {
        _path = path;
        _frames = Channel.CreateBounded<(WinImageSource Frame, int DelayMs)>(
            new BoundedChannelOptions(PrefetchFrames)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        _producer = ProduceAsync(_cts.Token);
    }

    private async Task ProduceAsync(CancellationToken ct)
    {
        AnimatedWebpDecoder? stream = null;
        var producedInStream = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (stream is null)
                {
                    var opened = await Task.Run(() => AnimatedWebpDecoder.Open(_path, ct), ct);
                    if (opened is null) break;
                    stream = opened;
                    producedInStream = false;
                }

                var currentStream = stream;
                var decoded = await Task.Run<(SoftwareBitmap? Bitmap, int DelayMs)>(() =>
                {
                    var frame = currentStream.ReadNextFrame(ct);
                    if (frame is null) return default;
                    var bitmap = MediaLoader.CreateSoftwareBitmap(
                        frame.Value.Bgra, frame.Value.Width, frame.Value.Height);
                    return (bitmap, frame.Value.DelayMs);
                }, ct);

                if (decoded.Bitmap is not { } bitmap)
                {
                    // End of this pass: loop by reopening ahead of the
                    // consumer. If this freshly opened stream produced nothing
                    // at all, the file is not playable — stop instead of
                    // spinning forever.
                    stream.Dispose();
                    stream = null;
                    if (!producedInStream) break;
                    continue;
                }

                producedInStream = true;
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                if (ct.IsCancellationRequested) break;
                await _frames.Writer.WriteAsync((source, decoded.DelayMs), ct);
                // loop continues to decode ahead while the consumer takes frames
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"AnimatedWebpPlayer({_path}): {ex.Message}");
        }
        finally
        {
            stream?.Dispose();
            _frames.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Next frame (ordered), or null when the stream has ended/failed or
    /// <paramref name="ct"/> was cancelled. Safe to await from the UI thread.
    /// </summary>
    public async Task<(WinImageSource Frame, int DelayMs)?> NextAsync(CancellationToken ct = default)
    {
        try
        {
            while (await _frames.Reader.WaitToReadAsync(ct))
            {
                if (_frames.Reader.TryRead(out var item))
                {
                    return item;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _frames.Writer.TryComplete();
        // Dispose the CTS only after the producer has stopped using its token.
        _ = _producer.ContinueWith(
            _ => _cts.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
