// Copyright (c) IcedPicViewer. All rights reserved.

using System.Buffers.Binary;
using System.Diagnostics;
using FFmpeg.AutoGen;
using IcedPicViewer.Models;

namespace IcedPicViewer.Core.Media;

/// <summary>
/// One frame of an animated image: tightly packed top-down BGRA8 pixels
/// (<c>Width * Height * 4</c> bytes, no row padding) plus the frame's display
/// duration.
/// </summary>
public readonly record struct AnimatedFrame(byte[] Bgra, int Width, int Height, int DelayMs);

/// <summary>
/// Incremental animated-WebP decoder that keeps one FFmpeg context open and
/// produces frames on demand. Used by the viewer's streaming frame player so
/// a long animation does not have to be decoded (or held in memory) all at
/// once. <see cref="AnimatedWebpExtractor"/> remains the batch helper for
/// tests and callers that want the complete frame list.
/// </summary>
public sealed unsafe class AnimatedWebpDecoder : IDisposable
{
    private const int MaxEdge = 1920; // long-side cap; matches the viewer's full-image budget
    private const int DefaultDelayMs = 100;
    private const int MinDelayMs = 20;
    private const int MaxDelayMs = 10_000;

    private AVFormatContext* _fmtCtx;
    private AVCodecContext* _codecCtx;
    private AVFrame* _frame;
    private AVFrame* _scaledFrame;
    private AVPacket* _packet;
    private SwsContext* _swsCtx;
    private AVPixelFormat _swsSrcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private AVStream* _stream;
    private int _videoStreamIdx = -1;
    private int _srcW;
    private int _srcH;
    private int _outW;
    private int _outH;
    private bool _nearestNeighbour;
    private int _lastDelayMs = DefaultDelayMs;
    private bool _eof;
    private bool _flushed;
    private bool _failed;
    private bool _disposed;
    private readonly Queue<AnimatedFrame> _pending = new();

    private AnimatedWebpDecoder()
    {
    }

    public int FrameWidth => _outW;

    public int FrameHeight => _outH;

    /// <summary>
    /// Opens an animated WebP for streaming. Returns null for still WebPs,
    /// missing files, or FFmpeg unavailability; never throws.
    /// </summary>
    public static AnimatedWebpDecoder? Open(string path, CancellationToken ct = default)
    {
        FFmpegBootstrap.EnsureInitialized();
        if (!FFmpegBootstrap.IsReady || string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;
        if (!IsAnimatedWebpFile(path)) return null;

        var stream = new AnimatedWebpDecoder();
        try
        {
            if (!stream.Initialize(path, ct))
            {
                stream.Dispose();
                return null;
            }
            return stream;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"AnimatedWebpDecoder.Open: {path}: {ex.Message}");
            stream.Dispose();
            return null;
        }
    }

    private bool Initialize(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AVFormatContext* fmt = null;
        if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0)
        {
            _fmtCtx = fmt;
            return false;
        }
        _fmtCtx = fmt;
        if (ffmpeg.avformat_find_stream_info(_fmtCtx, null) < 0) return false;
        if (ct.IsCancellationRequested) return false;

        for (var i = 0; i < (int)_fmtCtx->nb_streams; i++)
        {
            if (_fmtCtx->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                _videoStreamIdx = i;
                break;
            }
        }
        if (_videoStreamIdx < 0) return false;

        _stream = _fmtCtx->streams[_videoStreamIdx];
        var codecParams = _stream->codecpar;
        var decoder = ffmpeg.avcodec_find_decoder(codecParams->codec_id);
        if (decoder == null) return false;

        _codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
        if (_codecCtx == null) return false;
        ffmpeg.avcodec_parameters_to_context(_codecCtx, codecParams);
        if (ffmpeg.avcodec_open2(_codecCtx, decoder, null) < 0) return false;

        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        if (_frame == null || _packet == null) return false;

        _srcW = _codecCtx->width;
        _srcH = _codecCtx->height;
        if (_srcW <= 0 || _srcH <= 0) return false;

        var srcLongest = Math.Max(_srcW, _srcH);
        if (srcLongest <= RenderPolicy.PixelCrispMaxEdge)
        {
            // Tiny animations (pixel-art WebP) are upscaled here with a
            // fixed integer factor + nearest-neighbour, so the viewer shows
            // crisp blocks instead of interpolated mush.
            var factor = Math.Min(16, Math.Max(2, (int)Math.Ceiling(256.0 / srcLongest)));
            _outW = _srcW * factor;
            _outH = _srcH * factor;
            _nearestNeighbour = true;
        }
        else if (_srcW >= _srcH)
        {
            _outW = Math.Min(MaxEdge, _srcW);
            _outH = Math.Max(1, (int)Math.Round((double)_srcH * _outW / _srcW));
        }
        else
        {
            _outH = Math.Min(MaxEdge, _srcH);
            _outW = Math.Max(1, (int)Math.Round((double)_srcW * _outH / _srcH));
        }

        return true;
    }

    /// <summary>
    /// Decodes the next frame, or returns null at end of stream / error /
    /// cancellation. Must only be called from one thread at a time.
    /// </summary>
    public AnimatedFrame? ReadNextFrame(CancellationToken ct = default)
    {
        if (_disposed || _failed) return null;
        if (_pending.Count > 0) return _pending.Dequeue();

        while (_pending.Count == 0)
        {
            if (ct.IsCancellationRequested) return null;

            if (_eof)
            {
                if (!_flushed)
                {
                    _flushed = true;
                    ffmpeg.avcodec_send_packet(_codecCtx, null);
                    DrainReceive(ct);
                    if (_pending.Count > 0) break;
                }
                return null;
            }

            var readRc = ffmpeg.av_read_frame(_fmtCtx, _packet);
            if (readRc < 0)
            {
                _eof = true;
                continue;
            }
            if (_packet->stream_index != _videoStreamIdx)
            {
                ffmpeg.av_packet_unref(_packet);
                continue;
            }

            var sendRc = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
            ffmpeg.av_packet_unref(_packet);
            if (sendRc < 0) continue; // undecodable frame — skip it
            DrainReceive(ct);
        }

        return _pending.Count > 0 ? _pending.Dequeue() : null;
    }

    private void DrainReceive(CancellationToken ct)
    {
        while (!_failed && !ct.IsCancellationRequested
               && ffmpeg.avcodec_receive_frame(_codecCtx, _frame) == 0)
        {
            if (!TryConvertFrame(_frame, out var anim, out var fatal))
            {
                if (fatal)
                {
                    _failed = true;
                    return;
                }
                continue;
            }
            _pending.Enqueue(anim);
        }
    }

    private bool TryConvertFrame(AVFrame* frame, out AnimatedFrame result, out bool fatal)
    {
        fatal = false;
        result = default;

        var frameFormat = (AVPixelFormat)frame->format;
        if (_swsCtx == null || frameFormat != _swsSrcFormat)
        {
            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
            }
            if (_scaledFrame != null)
            {
                var old = _scaledFrame;
                ffmpeg.av_frame_free(&old);
                _scaledFrame = null;
            }

            // sws_scale_frame (frame-based API) — the pointer-based sws_scale
            // binding crashed against FFmpeg 8+; see VideoFrameExtractor.
            _swsCtx = ffmpeg.sws_getContext(
                _srcW, _srcH, frameFormat,
                _outW, _outH, AVPixelFormat.AV_PIX_FMT_BGRA,
                (int)(_nearestNeighbour ? SwsFlags.SWS_POINT : SwsFlags.SWS_LANCZOS),
                null, null, null);
            if (_swsCtx == null)
            {
                fatal = true;
                return false;
            }

            _scaledFrame = ffmpeg.av_frame_alloc();
            if (_scaledFrame == null)
            {
                fatal = true;
                return false;
            }
            _scaledFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
            _scaledFrame->width = _outW;
            _scaledFrame->height = _outH;
            if (ffmpeg.av_frame_get_buffer(_scaledFrame, 32) < 0)
            {
                fatal = true;
                return false;
            }
            _swsSrcFormat = frameFormat;
        }

        // Per-frame display duration. The WebP demuxer fills AVFrame.duration
        // in stream time_base units (1/1000 for WebP — i.e. milliseconds);
        // fall back to the previous frame's delay, then to the default.
        var delayMs = _lastDelayMs;
        if (frame->duration > 0 && _stream != null)
        {
            delayMs = (int)Math.Round(frame->duration * ffmpeg.av_q2d(_stream->time_base) * 1000.0);
        }
        delayMs = Math.Clamp(delayMs <= 0 ? DefaultDelayMs : delayMs, MinDelayMs, MaxDelayMs);
        _lastDelayMs = delayMs;

        if (ffmpeg.sws_scale_frame(_swsCtx, _scaledFrame, frame) < 0)
        {
            // Skip this frame (matches the old batch helper's tolerance).
            return false;
        }

        // Row-by-row copy honouring linesize (av_frame_get_buffer aligns the
        // pitch past width*4; copying contiguously shears the image).
        var rowBytes = _outW * 4;
        var bgra = new byte[rowBytes * _outH];
        fixed (byte* destination = bgra)
        {
            var source = _scaledFrame->data[0];
            var pitch = _scaledFrame->linesize[0];
            for (var y = 0; y < _outH; y++)
            {
                Buffer.MemoryCopy(
                    source + (long)y * pitch,
                    destination + (long)y * rowBytes,
                    rowBytes,
                    rowBytes);
            }
        }

        result = new AnimatedFrame(bgra, _outW, _outH, delayMs);
        return true;
    }

    /// <summary>
    /// Cheap RIFF chunk walk: true only when the container declares ANIM/ANMF
    /// animation chunks. Still WebPs are the common case and must not pay for
    /// a full FFmpeg open + decode just to discover they have a single frame.
    /// </summary>
    public static bool IsAnimatedWebpFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            Span<byte> header = stackalloc byte[12];
            if (!ReadExactly(fs, header)) return false;
            if (header[0] != (byte)'R' || header[1] != (byte)'I' || header[2] != (byte)'F' || header[3] != (byte)'F'
                || header[8] != (byte)'W' || header[9] != (byte)'E' || header[10] != (byte)'B' || header[11] != (byte)'P')
            {
                return false;
            }

            Span<byte> chunk = stackalloc byte[8];
            var length = fs.Length;
            long pos = 12;
            while (pos + 8 <= length)
            {
                fs.Position = pos;
                if (!ReadExactly(fs, chunk)) return false;

                var c0 = chunk[0];
                var c1 = chunk[1];
                var c2 = chunk[2];
                var c3 = chunk[3];

                if (c0 == (byte)'A' && c1 == (byte)'N' && c2 == (byte)'I' && c3 == (byte)'M') return true;
                if (c0 == (byte)'A' && c1 == (byte)'N' && c2 == (byte)'M' && c3 == (byte)'F') return true;

                // A VP8 / VP8L bitstream chunk means the file carries still
                // image data, i.e. not an animation.
                if (c0 == (byte)'V' && c1 == (byte)'P' && c2 == (byte)'8' && (c3 == (byte)' ' || c3 == (byte)'L'))
                    return false;

                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                pos += 8 + (long)size + (size & 1u);
            }

            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"AnimatedWebpDecoder: header probe failed for {path}: {ex.Message}");
            return false;
        }
    }

    private static bool ReadExactly(FileStream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pending.Clear();

        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }
        if (_scaledFrame != null)
        {
            var local = _scaledFrame;
            ffmpeg.av_frame_free(&local);
            _scaledFrame = null;
        }
        if (_packet != null)
        {
            var local = _packet;
            ffmpeg.av_packet_free(&local);
            _packet = null;
        }
        if (_frame != null)
        {
            var local = _frame;
            ffmpeg.av_frame_free(&local);
            _frame = null;
        }
        if (_codecCtx != null)
        {
            var local = _codecCtx;
            ffmpeg.avcodec_free_context(&local);
            _codecCtx = null;
        }
        if (_fmtCtx != null)
        {
            var local = _fmtCtx;
            ffmpeg.avformat_close_input(&local);
            _fmtCtx = null;
        }
    }
}

/// <summary>
/// Batch helper that decodes every frame of an animated WebP through FFmpeg.
/// The platform imaging stack (WIC + XAML) serves WebP as a still frame —
/// verified 2026-10-14 with a two-phase animation fed through BitmapImage — so
/// the viewer needs its own frame source to play these files.
///
/// <para>
/// Scope: regular files only. Archive entries and still images return null;
/// callers keep the existing still-image path. Guards: more than
/// <see cref="MaxFrames"/> frames or more than <see cref="MaxTotalBytes"/>
/// decoded pixels abort to null (a runaway animation must not balloon
/// memory) — the still first frame remains as the fallback.
/// </para>
/// </summary>
public static class AnimatedWebpExtractor
{
    private const int MaxFrames = 300;
    private const long MaxTotalBytes = 512L * 1024 * 1024;

    /// <summary>
    /// All frames of an animated WebP, or null when the file is a still
    /// image (≤ 1 frame), not a regular file, FFmpeg is unavailable, or a
    /// cap was hit.
    /// </summary>
    public static Task<IReadOnlyList<AnimatedFrame>?> TryExtractAsync(
        MediaRef media, CancellationToken ct = default)
    {
        FFmpegBootstrap.EnsureInitialized();
        if (!FFmpegBootstrap.IsReady || media.IsInArchive || !File.Exists(media.Path))
            return Task.FromResult<IReadOnlyList<AnimatedFrame>?>(null);

        return Task.Run<IReadOnlyList<AnimatedFrame>?>(() =>
        {
            using var stream = AnimatedWebpDecoder.Open(media.Path, ct);
            if (stream is null) return null;

            var frames = new List<AnimatedFrame>();
            var totalBytes = 0L;
            while (true)
            {
                if (ct.IsCancellationRequested) return null;
                var frame = stream.ReadNextFrame(ct);
                if (frame is null) break;
                totalBytes += frame.Value.Bgra.Length;
                if (totalBytes > MaxTotalBytes || frames.Count >= MaxFrames)
                {
                    Trace.TraceInformation($"AnimatedWebpExtractor: caps exceeded for {media.Path} — keeping the still frame");
                    return null;
                }
                frames.Add(frame.Value);
            }

            // A still WebP decodes to one frame — that is the normal static
            // path; only real animations reach the viewer's frame clock.
            return frames.Count >= 2 ? frames : null;
        }, ct);
    }
}
