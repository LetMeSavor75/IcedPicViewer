// Copyright (c) IcedPicViewer. All rights reserved.

using System.Diagnostics;
using FFmpeg.AutoGen;
using IcedPicViewer.Core.Settings;
using IcedPicViewer.Models;
using IcedPicViewer.Services.Implementations;

namespace IcedPicViewer.Core.Media;

/// <summary>
/// One scaled BGRA8 frame plus media metadata from a single FFmpeg open.
/// </summary>
/// <param name="Bgra">
/// Tightly packed top-down BGRA8 pixels: exactly <c>FrameWidth * FrameHeight * 4</c>
/// bytes, no row padding. Consumers may build a bitmap from it without knowing a
/// stride (e.g. <c>SoftwareBitmap.CreateCopyFromBuffer</c>).
/// </param>
public readonly record struct VideoFrameExtract(
    byte[] Bgra,
    int FrameWidth,
    int FrameHeight,
    int SourceWidth,
    int SourceHeight,
    TimeSpan? Duration,
    string VideoCodec = "",
    bool HasAudio = false);

/// <summary>
/// Platform-agnostic first-frame extraction via FFmpeg.AutoGen.
/// Returns top-down BGRA8 pixels suitable for any UI shell.
/// </summary>
public static class VideoFrameExtractor
{
    /// <summary>
    /// Extracts one scaled frame. Returns null when FFmpeg is unavailable
    /// or the file cannot be decoded. Duration is filled when the container
    /// reports a positive <c>fmtCtx-&gt;duration</c> (same open as the frame).
    /// </summary>
    public static Task<VideoFrameExtract?> ExtractAsync(
        MediaRef media, int maxEdge, CancellationToken ct = default)
    {
        FFmpegBootstrap.EnsureInitialized();
        if (!FFmpegBootstrap.IsReady || maxEdge < 1)
            return Task.FromResult<VideoFrameExtract?>(null);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            if (media.IsInArchive)
            {
                var tempDir = AppDataPaths.TempVideoDir;
                Directory.CreateDirectory(tempDir);
                var ext = Path.GetExtension(media.ArchiveEntry ?? ".mp4");
                if (string.IsNullOrEmpty(ext)) ext = ".mp4";
                // "ipv-video-" prefix so VideoMetadataService's startup sweep
                // ("ipv-video-*") also reclaims a thumbnail temp left behind by
                // an unclean shutdown.
                var tempPath = Path.Combine(tempDir, $"ipv-video-thumb-{Guid.NewGuid():N}{ext}");
                try
                {
                    ArchiveHelper.ExtractEntryToFile(media.Path, media.ArchiveEntry!, tempPath);
                    if (!File.Exists(tempPath)) return null;
                    return ExtractAndScaleFrame(tempPath, maxEdge, ct);
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"VideoFrameExtractor archive: {media}: {ex.Message}");
                    return null;
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch (Exception ex) { Trace.TraceError($"VideoFrameExtractor temp cleanup: {ex.Message}"); }
                }
            }

            if (!File.Exists(media.Path)) return null;
            return ExtractAndScaleFrame(media.Path, maxEdge, ct);
        }, ct);
    }

    /// <summary>
    /// Extracts one scaled first frame from an already-extracted local media
    /// file. Used by shells that extract archive entries into their own temp
    /// cache so the thumbnail and later playback reuse the same file.
    /// </summary>
    public static Task<VideoFrameExtract?> ExtractFromFileAsync(
        string path, int maxEdge, CancellationToken ct = default)
    {
        FFmpegBootstrap.EnsureInitialized();
        if (!FFmpegBootstrap.IsReady || maxEdge < 1 || string.IsNullOrEmpty(path))
            return Task.FromResult<VideoFrameExtract?>(null);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path)) return null;
            return ExtractAndScaleFrame(path, maxEdge, ct);
        }, ct);
    }

    private static unsafe VideoFrameExtract? ExtractAndScaleFrame(
        string path, int maxSize, CancellationToken ct)
    {
        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        AVFrame* frame = null;
        AVFrame* scaledFrame = null;
        AVPacket* packet = null;
        SwsContext* swsCtx = null;

        try
        {
            // "Open" = the part that reads before any frame is decoded (stream
            // info probes the file, the seek reads the index). Measured apart from
            // the decode because on a slow drive this is where the bytes go.
            var openStarted = Stopwatch.GetTimestamp();

            if (ffmpeg.avformat_open_input(&fmtCtx, path, null, null) < 0) return null;
            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0) return null;
            if (ct.IsCancellationRequested) return null;

            TimeSpan? duration = null;
            if (fmtCtx->duration > 0)
            {
                // AV_TIME_BASE ticks (microseconds-scale).
                duration = TimeSpan.FromSeconds(fmtCtx->duration / (double)ffmpeg.AV_TIME_BASE);
            }

            int videoStreamIdx = -1;
            var hasAudio = false;
            for (var i = 0; i < (int)fmtCtx->nb_streams; i++)
            {
                var codecType = fmtCtx->streams[i]->codecpar->codec_type;
                if (codecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    if (videoStreamIdx < 0) videoStreamIdx = i;
                }
                else if (codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    hasAudio = true;
                }
            }
            if (videoStreamIdx < 0) return null;

            var stream = fmtCtx->streams[videoStreamIdx];
            var codecParams = stream->codecpar;
            var videoCodec = ffmpeg.avcodec_get_name(codecParams->codec_id) ?? string.Empty;
            var decoder = ffmpeg.avcodec_find_decoder(codecParams->codec_id);
            if (decoder == null) return null;

            codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
            ffmpeg.avcodec_parameters_to_context(codecCtx, codecParams);
            if (ffmpeg.avcodec_open2(codecCtx, decoder, null) < 0) return null;

            frame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();

            var srcW = codecCtx->width;
            var srcH = codecCtx->height;
            if (srcW <= 0 || srcH <= 0) return null;

            int outW, outH;
            if (srcW >= srcH)
            {
                outW = Math.Min(maxSize, srcW);
                outH = Math.Max(1, (int)Math.Round((double)srcH * outW / srcW));
            }
            else
            {
                outH = Math.Min(maxSize, srcH);
                outW = Math.Max(1, (int)Math.Round((double)srcW * outH / srcH));
            }
            if (outW <= 0 || outH <= 0) return null;

            // Seek ~10% to skip common black leader frames.
            if (fmtCtx->duration > 0)
            {
                long seekTarget = (long)(0.1 * fmtCtx->duration);
                seekTarget = ffmpeg.av_rescale_q(
                    seekTarget,
                    new AVRational { num = 1, den = ffmpeg.AV_TIME_BASE },
                    stream->time_base);
                ffmpeg.av_seek_frame(fmtCtx, videoStreamIdx, seekTarget, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }

            ThumbnailTimings.Add(ThumbnailPhase.SourceOpen, Stopwatch.GetTimestamp() - openStarted);
            var decodeStarted = Stopwatch.GetTimestamp();

            // Non-video packets must not consume the decode budget. MOV files
            // can store a whole ~1-second audio chunk before the video keyframe
            // at the seek point (V.MOV 2026-12: 43 audio packets arrived first,
            // the video packet was #45). The previous 32-packet cap counted
            // those audio packets and gave up before seeing a single video
            // packet, so the thumbnail was always null. Cap total reads (a
            // corrupt file must not spin) and video packets separately; after a
            // BACKWARD seek the first video packet is normally the keyframe.
            const int MaxPacketsRead = 4096;
            const int MaxVideoPackets = 300;
            bool gotFrame = false;
            var videoPackets = 0;
            for (int i = 0; i < MaxPacketsRead && !gotFrame && videoPackets < MaxVideoPackets; i++)
            {
                if (ct.IsCancellationRequested) return null;
                var decodeRc = ffmpeg.av_read_frame(fmtCtx, packet);
                if (decodeRc < 0) break;
                if (packet->stream_index != videoStreamIdx)
                {
                    ffmpeg.av_packet_unref(packet);
                    continue;
                }
                videoPackets++;
                decodeRc = ffmpeg.avcodec_send_packet(codecCtx, packet);
                ffmpeg.av_packet_unref(packet);
                if (decodeRc < 0) break;
                decodeRc = ffmpeg.avcodec_receive_frame(codecCtx, frame);
                if (decodeRc == 0) gotFrame = true;
            }
            if (!gotFrame) return null;

            // Scale through the frame-based API (sws_scale_frame), NOT the legacy
            // pointer-based sws_scale. FFmpeg 8.0 reworked SwsContext's internals,
            // and FFmpeg.AutoGen 8.1.0's `sws_scale(SwsContext*, byte**, int*, ...)`
            // binding is ABI-incompatible with it: every call died with an access
            // violation (0xC0000005) — a process-level crash, not a managed
            // exception, so nothing upstream could catch it and video thumbnails
            // never worked. Verified 2026-09 against FFmpeg n8.1.2 / swscale 9.5.102
            // with both SWS_BILINEAR and SWS_LANCZOS: legacy crashes on both,
            // sws_scale_frame succeeds on both. sws_scale_frame takes AVFrames, so
            // the destination buffer is allocated and aligned by av_frame_get_buffer,
            // which also removes the old av_malloc + MemoryCopy double copy.
            swsCtx = ffmpeg.sws_getContext(
                srcW, srcH, codecCtx->pix_fmt,
                outW, outH, AVPixelFormat.AV_PIX_FMT_BGRA,
                (int)SwsFlags.SWS_LANCZOS, null, null, null);
            if (swsCtx == null) return null;

            scaledFrame = ffmpeg.av_frame_alloc();
            if (scaledFrame == null) return null;
            scaledFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
            scaledFrame->width = outW;
            scaledFrame->height = outH;
            if (ffmpeg.av_frame_get_buffer(scaledFrame, 32) < 0) return null;

            // Returns the number of rows written (== outH) on success, negative on error.
            if (ffmpeg.sws_scale_frame(swsCtx, scaledFrame, frame) < 0) return null;

            // av_frame_get_buffer allocates the destination with the requested
            // alignment (32 here), so scaledFrame->linesize[0] is
            // FFALIGN(outW * 4, 32) — NOT necessarily outW * 4. Copying
            // outW * 4 * outH bytes contiguously from data[0] therefore siphons
            // the row padding into the next row: every row starts (linesize -
            // outW*4) bytes early, which shears the image diagonally ("乱斜纹")
            // for every output width that is not a multiple of 8.
            //
            // Copy row by row, honouring the real pitch, so the returned buffer
            // is the tightly packed BGRA8 the contract promises.
            var bgraLineSize = outW * 4;
            var sourceLineSize = scaledFrame->linesize[0];
            var bgraManaged = new byte[bgraLineSize * outH];
            fixed (byte* destination = bgraManaged)
            {
                var source = scaledFrame->data[0];
                for (var y = 0; y < outH; y++)
                {
                    Buffer.MemoryCopy(
                        source + (long)y * sourceLineSize,
                        destination + (long)y * bgraLineSize,
                        bgraLineSize,
                        bgraLineSize);
                }
            }

            // Decode + scale + copy: everything that produces the bitmap itself.
            ThumbnailTimings.Add(ThumbnailPhase.VideoFrame, Stopwatch.GetTimestamp() - decodeStarted);

            return new VideoFrameExtract(bgraManaged, outW, outH, srcW, srcH, duration, videoCodec, hasAudio);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"VideoFrameExtractor: {path}: {ex.Message}");
            return null;
        }
        finally
        {
            if (swsCtx != null) ffmpeg.sws_freeContext(swsCtx);
            if (scaledFrame != null) ffmpeg.av_frame_free(&scaledFrame);
            if (packet != null) ffmpeg.av_packet_free(&packet);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (codecCtx != null) ffmpeg.avcodec_free_context(&codecCtx);
            if (fmtCtx != null)
            {
                var local = fmtCtx;
                ffmpeg.avformat_close_input(&local);
            }
        }
    }
}
