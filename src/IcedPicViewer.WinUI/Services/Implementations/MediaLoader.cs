// Copyright (c) IcedPicViewer. All rights reserved.

using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using IcedPicViewer.Core.Media;
using IcedPicViewer.Models;
using IcedPicViewer.Services.Interfaces;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinImageSource = Microsoft.UI.Xaml.Media.ImageSource;

namespace IcedPicViewer.Services.Implementations;

public class MediaLoader : IMediaLoader
{
    private readonly IThumbnailCache _thumbnailCache;
    private readonly IThumbnailDiskCache _thumbnailDiskCache;

    /// <summary>
    /// Read buffer for source files. 4 KB was measurably expensive: WIC reads a
    /// large JPEG through the WinRT stream shim in many small requests, and every
    /// one of them went through FileStream's tiny buffer. Measured on a real
    /// 5.7 MB / 4592x3448 photo (mobile HDD, 6 samples × 2 passes, production
    /// decode path): 4 KB = 408/464 ms, 64 KB = 318/311 ms, 256 KB = 314/257 ms,
    /// 1 MB = 351/338 ms. So ~25-35 % of the per-image cost was this buffer.
    /// It does not change what is decoded — only how the bytes get read.
    /// </summary>
    private const int SourceReadBufferSize = 256 * 1024;

    public MediaLoader(IThumbnailCache thumbnailCache, IThumbnailDiskCache thumbnailDiskCache)
    {
        _thumbnailCache = thumbnailCache;
        _thumbnailDiskCache = thumbnailDiskCache;
    }

    public IEnumerable<string> SupportedExtensions => MediaCatalog.ImageExtensions;

    public IEnumerable<string> SupportedVideoExtensions => MediaCatalog.VideoExtensions;

    public IEnumerable<(string Extension, MediaKind Kind)> SupportedMedia => MediaCatalog.SupportedMedia;

    public bool IsSupportedFormat(string path) => MediaCatalog.IsSupported(path);

    public MediaKind GetKindForFile(string path) => MediaCatalog.GetKind(path);

    public async Task<Stream?> LoadImageStreamAsync(MediaRef media, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (media.IsInArchive)
        {
            try
            {
                return ArchiveHelper.OpenEntryStream(media.Path, media.ArchiveEntry!);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"LoadImageStreamAsync archive error for {media}: {ex.Message}");
                return null;
            }
        }

        if (!File.Exists(media.Path)) return null;
        try
        {
            var fileStream = new FileStream(
                media.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: SourceReadBufferSize,
                useAsync: true);
            return await Task.FromResult(fileStream);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadImageStreamAsync error for {media}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// In-memory thumbnail cache key. Embeds the source file's (size, mtime)
    /// just like the disk cache does, so an externally modified file can
    /// never be masked by a stale LRU entry.
    /// </summary>
    internal static string BuildThumbCacheKey(MediaRef media, int maxSize)
    {
        long size = 0;
        long ticks = 0;
        try
        {
            var info = new FileInfo(media.Path);
            if (info.Exists)
            {
                size = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"BuildThumbCacheKey stat failed for {media.Path}: {ex.Message}");
        }
        return $"{media}|{maxSize}|{media.Kind}|{size}|{ticks}";
    }

    public async Task<CachedThumb?> LoadThumbnailAsync(MediaRef media, int maxSize, CancellationToken ct = default)
    {
        var cacheKey = BuildThumbCacheKey(media, maxSize);
        if (_thumbnailCache.TryGet(cacheKey, out var cached) && cached is not null)
            return cached;

        ct.ThrowIfCancellationRequested();

        // Persisted cache first: on a re-open this decodes a small thumbnail
        // instead of the full source, which is the difference between "cards
        // fill in slowly" and "images are already there".
        // ConfigureAwait(false) throughout: the gallery's visible path starts
        // on the UI thread, and neither the archive decompression nor the
        // cache file reads should ever run there.
        var fromDisk = await _thumbnailDiskCache.TryGetAsync(media, maxSize, ct).ConfigureAwait(false);
        if (fromDisk is { } disk)
        {
            _thumbnailCache.Store(cacheKey, disk);
            return disk;
        }

        CachedThumb? thumb;
        if (media.IsInArchive)
        {
            thumb = await LoadThumbnailFromArchiveAsync(media, maxSize, ct).ConfigureAwait(false);
        }
        else
        {
            if (!File.Exists(media.Path)) return null;
            thumb = await LoadThumbnailFromFileAsync(media.Path, maxSize, ct).ConfigureAwait(false);
        }
        if (thumb is { } t)
        {
            _thumbnailCache.Store(cacheKey, t);
            // Persisting returns as soon as the bitmap is cloned: the disk cache
            // owns a bounded encode pool (PNG compression is ~5-10x a JPEG
            // encode), so the gallery is not held back by it, and the clone —
            // not this bitmap — is what the encoder touches.
            await _thumbnailDiskCache.StoreAsync(media, maxSize, t, ct).ConfigureAwait(false);
        }
        return thumb;
    }

    /// <summary>Top-down BGRA8 → SoftwareBitmap (gallery thumbs, no PNG).</summary>
    public static SoftwareBitmap? CreateSoftwareBitmap(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return null;
        return SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Premultiplied);
    }

    public async Task<(int Width, int Height)?> GetImageSizeAsync(MediaRef media, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (media.IsInArchive)
        {
            return await GetSizeFromArchiveAsync(media, ct);
        }

        if (!File.Exists(media.Path)) return null;
        return await GetSizeFromFileAsync(media.Path, ct);
    }

    public async Task<FullImageLoadResult?> LoadFullAsync(MediaRef media, int? targetMaxSize = 5120, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            // Animated-image pipeline: feed the original payload to
            // BitmapImage so the platform animator (WIC + XAML) can drive
            // it. Confirmed for GIF. WebP rides the same path: on Windows 11
            // the inbox WebP codec + XAML stack handles animated WebP where
            // available — and where it doesn't, the still first frame shows,
            // exactly what the WIC decode path below showed anyway.
            // Single-frame images take the same path and simply display.
            if (IsGifOrWebp(media))
            {
                // Direct feed: the original payload decodes at its own
                // native size — nothing is scaled on this path.
                var direct = await LoadDirectImageAsync(media, ct);
                return direct is null ? null : new FullImageLoadResult(direct, IsNativeSize: true);
            }

            // SVG: rendered by the platform vector source (crisp at any
            // scale); never through the WIC decode path, which cannot
            // decode it at all.
            if (IsSvg(media))
            {
                // Vector source: crisp at any display scale — nothing to
                // size-check, so it always counts as native.
                var svg = await TryLoadSvgSourceAsync(media, ct);
                return svg is null ? null : new FullImageLoadResult(svg, IsNativeSize: true);
            }

            // WIC decodes (+ scales to the cap + applies EXIF) straight into
            // a SoftwareBitmap that becomes the display source. The former
            // pipeline encoded those pixels to PNG and let BitmapImage
            // decode the PNG again — a lossless round trip through deflate;
            // measured ~2/3 of the per-image cost on a 48 MP source. Same
            // pixels, only the packaging went away.
            (SoftwareBitmap? Bitmap, bool IsNativeSize) decoded;
            if (media.IsInArchive)
            {
                decoded = await Task.Run(
                    async () =>
                    {
                        using var entryStream = ArchiveHelper.OpenEntryStream(media.Path, media.ArchiveEntry!);
                        return await DecodeFullToSoftwareBitmapAsync(entryStream.AsRandomAccessStream(), targetMaxSize, ct);
                    },
                    ct);
            }
            else
            {
                if (!File.Exists(media.Path)) return null;
                decoded = await Task.Run(
                    async () =>
                    {
                        using var fileStream = new FileStream(
                            media.Path,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            bufferSize: SourceReadBufferSize,
                            FileOptions.Asynchronous);
                        return await DecodeFullToSoftwareBitmapAsync(fileStream.AsRandomAccessStream(), targetMaxSize, ct);
                    },
                    ct);
            }
            if (decoded.Bitmap == null) return null;

            // SoftwareBitmapSource creation is UI-thread bound (same
            // contract as the animated-WebP frame path). The source owns
            // the bitmap's pixels as the display storage, so the bitmap is
            // deliberately not disposed — the gallery's video posters keep
            // the same pattern.
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(decoded.Bitmap);
            return new FullImageLoadResult(source, decoded.IsNativeSize);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadFullAsync error for {media}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Animated WebP frames for the viewer's own frame clock. The platform
    /// imaging stack (WIC + XAML) serves WebP as a still — verified
    /// 2026-10-14 — so animated files are decoded through FFmpeg
    /// (<see cref="AnimatedWebpExtractor"/>) and each frame is wrapped as a
    /// ready-to-display <see cref="SoftwareBitmapSource"/>. Returns null for
    /// still images / unsupported paths; callers keep the static image.
    /// Must be awaited on the UI thread (SoftwareBitmapSource creation).
    /// </summary>
    public async Task<IReadOnlyList<(WinImageSource Frame, int DelayMs)>?> TryLoadAnimatedFramesAsync(
        MediaRef media, CancellationToken ct = default)
    {
        try
        {
            var name = media.ArchiveEntry ?? media.Path;
            if (!name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                return null;

            var frames = await AnimatedWebpExtractor.TryExtractAsync(media, ct);
            if (frames is null || frames.Count < 2) return null;

            var sources = new List<(WinImageSource, int)>(frames.Count);
            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                var bitmap = CreateSoftwareBitmap(frame.Bgra, frame.Width, frame.Height);
                if (bitmap is null) continue;
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                sources.Add((source, frame.DelayMs));
            }
            return sources.Count >= 2 ? sources : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"TryLoadAnimatedFramesAsync error for {media}: {ex.Message}");
            return null;
        }
    }

    private static bool IsGifOrWebp(MediaRef media)
    {
        var name = media.ArchiveEntry ?? media.Path;
        return name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Loads a GIF / WebP without re-encoding. <see cref="BitmapImage"/>
    /// plays animated GIFs natively once its source stream holds the
    /// original payload (and on Windows 11 the same route serves animated
    /// WebP; a still frame is the worst case). The bytes are copied into an
    /// in-memory stream: the animator keeps reading frames for as long as
    /// the image is displayed, which rules out borrowing the file/entry
    /// stream (that would also keep the file locked on disk).
    /// </summary>
    public bool IsSvg(MediaRef media)
    {
        var name = media.ArchiveEntry ?? media.Path;
        return name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<WinImageSource?> TryLoadSvgSourceAsync(MediaRef media, CancellationToken ct = default)
    {
        if (!IsSvg(media)) return null;
        try
        {
            var bytes = await ReadMediaBytesAsync(media, ct);
            if (bytes is null) return null;
            ct.ThrowIfCancellationRequested();

            var stream = await CreateMemoryStreamAsync(bytes);
            var source = new SvgImageSource();
            await source.SetSourceAsync(stream);
            return source;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"TryLoadSvgSourceAsync error for {media}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Reads the media's raw bytes (file or archive entry) into memory.
    /// Shared by the direct-feed image path (GIF / WebP) and the SVG source.
    /// </summary>
    private static async Task<byte[]?> ReadMediaBytesAsync(MediaRef media, CancellationToken ct)
    {
        return await Task.Run(
            async () =>
            {
                if (media.IsInArchive)
                {
                    using var entryStream = ArchiveHelper.OpenEntryStream(media.Path, media.ArchiveEntry!);
                    using var buffer = new MemoryStream();
                    await entryStream.CopyToAsync(buffer, ct);
                    return buffer.ToArray();
                }
                if (!File.Exists(media.Path)) return null;
                return await File.ReadAllBytesAsync(media.Path, ct);
            },
            ct);
    }

    private static async Task<InMemoryRandomAccessStream> CreateMemoryStreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        // Write the buffer straight into the stream (bytes.AsBuffer() wraps
        // the managed array without copying) instead of staging through a
        // DataWriter, which copied the payload into its own buffer first.
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        return stream;
    }

    private static async Task<WinImageSource?> LoadDirectImageAsync(MediaRef media, CancellationToken ct)
    {
        var bytes = await ReadMediaBytesAsync(media, ct);
        if (bytes is null) return null;
        ct.ThrowIfCancellationRequested();

        var stream = await CreateMemoryStreamAsync(bytes);
        var bitmapImage = new BitmapImage();
        await bitmapImage.SetSourceAsync(stream);
        return bitmapImage;
    }

    /// <summary>
    /// Full-image decode: WIC decodes, scales to the cap and applies EXIF
    /// orientation in a single pass, straight into a SoftwareBitmap (the
    /// caller wraps it in a SoftwareBitmapSource). The flag reports whether
    /// no scaling was applied (uncapped request, or source already within
    /// the cap) — WinUI 3's SoftwareBitmapSource exposes no PixelWidth, so
    /// the size fact has to travel with the result.
    /// </summary>
    private static async Task<(SoftwareBitmap? Bitmap, bool IsNativeSize)> DecodeFullToSoftwareBitmapAsync(
        IRandomAccessStream stream,
        int? targetMaxSize,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return (null, false);
            ct.ThrowIfCancellationRequested();

            var (scaledWidth, scaledHeight) = ComputeScaledDimensions(decoder, targetMaxSize);
            var isNativeSize = scaledWidth == decoder.PixelWidth && scaledHeight == decoder.PixelHeight;

            var transform = new BitmapTransform
            {
                InterpolationMode = InterpolationFor((int)Math.Max(decoder.PixelWidth, decoder.PixelHeight)),
                ScaledWidth = scaledWidth,
                ScaledHeight = scaledHeight
            };

            // GetSoftwareBitmapAsync applies scaling and EXIF orientation in
            // a single WIC pass and hands back a bitmap whose
            // PixelWidth/Height already reflect the final (oriented) size.
            // The older GetPixelDataAsync + DetachPixelData route could not
            // expose the post-rotation size (PixelDataProvider has no
            // Width/Height), so a 90°-rotated photo came out sheared /
            // garbled — this method keeps the GetSoftwareBitmapAsync route
            // for exactly that reason.
            var sb = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            ct.ThrowIfCancellationRequested();
            return (sb, isNativeSize);
        }
        catch (OperationCanceledException)
        {
            return (null, false);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"DecodeFullToSoftwareBitmapAsync error: {ex.GetType().Name}: {ex.Message}");
            return (null, false);
        }
    }

    private static async Task<CachedThumb?> LoadThumbnailFromFileAsync(string path, int maxSize, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: SourceReadBufferSize,
                FileOptions.Asynchronous);
            return await DecodeToSoftwareBitmapAsync(fileStream.AsRandomAccessStream(), maxSize, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadThumbnailAsync error for {path}: {ex.Message}");
            return null;
        }
    }

    private static async Task<CachedThumb?> LoadThumbnailFromArchiveAsync(MediaRef media, int maxSize, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            // ArchiveHelper.OpenEntryStream decompresses the whole entry
            // synchronously; keep it off the UI thread (the visible gallery
            // path invokes LoadThumbnailAsync from the dispatcher).
            return await Task.Run(async () =>
            {
                using var entryStream = ArchiveHelper.OpenEntryStream(media.Path, media.ArchiveEntry!);
                return await DecodeToSoftwareBitmapAsync(entryStream.AsRandomAccessStream(), maxSize, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadThumbnailAsync archive error for {media}: {ex.Message}");
            return null;
        }
    }

    private static async Task<(int Width, int Height)?> GetSizeFromFileAsync(string path, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: SourceReadBufferSize,
                FileOptions.Asynchronous);
            var decoder = await BitmapDecoder.CreateAsync(fileStream.AsRandomAccessStream());
            return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"GetImageSizeAsync error for {path}: {ex.Message}");
            return null;
        }
    }

    private static async Task<(int Width, int Height)?> GetSizeFromArchiveAsync(MediaRef media, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var entryStream = ArchiveHelper.OpenEntryStream(media.Path, media.ArchiveEntry!);
            var decoder = await BitmapDecoder.CreateAsync(entryStream.AsRandomAccessStream());
            return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"GetImageSizeAsync archive error for {media}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Tiny sources upscale with nearest-neighbour so pixel art / icons stay
    /// crisp instead of turning into blur (<see cref="RenderPolicy.PixelCrispMaxEdge"/>
    /// is the shared threshold — the FFmpeg frame path applies the same
    /// rule). Everything else keeps Fant for photo quality.
    /// </summary>
    private static BitmapInterpolationMode InterpolationFor(int longestEdge)
        => longestEdge <= RenderPolicy.PixelCrispMaxEdge
            ? BitmapInterpolationMode.NearestNeighbor
            : BitmapInterpolationMode.Fant;

    /// <summary>
    /// Dimensions to hand to <see cref="BitmapTransform.ScaledWidth"/>/<c>ScaledHeight</c>
    /// for the requested longest edge.
    ///
    /// <para>
    /// MUST be computed from the <b>source</b> pixel size (<see cref="BitmapFrame.PixelWidth"/>/
    /// <c>PixelHeight</c>), never the EXIF-oriented size: <see cref="BitmapTransform"/> applies
    /// scale <i>before</i> flip/rotate, so ScaledWidth/ScaledHeight live in the source image's
    /// coordinate space (see the BitmapTransform docs). Using
    /// <see cref="BitmapFrame.OrientedPixelWidth"/>/<c>OrientedPixelHeight</c> here swaps the
    /// axes for EXIF-rotated (portrait phone) photos: the configured scale then squashes the
    /// unrotated image and the post-rotation result has the wrong aspect ratio, and a full-size
    /// encode gets its declared size out of sync with the pixel buffer.
    /// </para>
    /// </summary>
    private static (uint ScaledWidth, uint ScaledHeight) ComputeScaledDimensions(
        BitmapDecoder decoder, int? targetMaxSize)
    {
        var sourceWidth = (int)decoder.PixelWidth;
        var sourceHeight = (int)decoder.PixelHeight;

        if (!targetMaxSize.HasValue)
            return ((uint)sourceWidth, (uint)sourceHeight);

        var longest = Math.Max(sourceWidth, sourceHeight);
        if (longest <= targetMaxSize.Value)
            return ((uint)sourceWidth, (uint)sourceHeight);

        if (sourceWidth >= sourceHeight)
        {
            var w = (uint)targetMaxSize.Value;
            var h = (uint)Math.Max(1, (long)Math.Round((double)sourceHeight * targetMaxSize.Value / sourceWidth));
            return (w, h);
        }
        else
        {
            var h = (uint)targetMaxSize.Value;
            var w = (uint)Math.Max(1, (long)Math.Round((double)sourceWidth * targetMaxSize.Value / sourceHeight));
            return (w, h);
        }
    }

    private static async Task<CachedThumb?> DecodeToSoftwareBitmapAsync(
        IRandomAccessStream stream,
        int? targetMaxSize,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        ct.ThrowIfCancellationRequested();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            ct.ThrowIfCancellationRequested();

            var originalWidth = (int)decoder.OrientedPixelWidth;
            var originalHeight = (int)decoder.OrientedPixelHeight;
            var (scaledWidth, scaledHeight) = ComputeScaledDimensions(decoder, targetMaxSize);

            var transform = new BitmapTransform
            {
                InterpolationMode = InterpolationFor((int)Math.Max(decoder.PixelWidth, decoder.PixelHeight)),
                ScaledWidth = scaledWidth,
                ScaledHeight = scaledHeight
            };

            // GetSoftwareBitmapAsync takes the same transform / EXIF / color arguments
            // as GetPixelDataAsync but hands back a SoftwareBitmap directly. The old
            // GetPixelDataAsync + DetachPixelData() path allocated a managed byte[]
            // (≈1.5 MB for a 768-edge thumb, far more for a large source that had to
            // be scaled) and then CreateCopyFromBuffer copied it a second time. WIC
            // decodes, scales and applies EXIF straight into the SoftwareBitmap's
            // buffer instead, so the intermediate array is gone entirely.
            //
            // scaledWidth/Height are source-space (see ComputeScaledDimensions);
            // the returned bitmap is already EXIF-oriented, so its PixelWidth/Height
            // are the correct display dimensions. originalWidth/Height stay oriented
            // as well and are only used for metadata / clarity decisions.
            var sb = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            ct.ThrowIfCancellationRequested();
            if (sb is null) return null;
            return new CachedThumb(sb, originalWidth, originalHeight);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"DecodeToSoftwareBitmapAsync error: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            ThumbnailTimings.Add(ThumbnailPhase.ImageDecode, Stopwatch.GetTimestamp() - started);
        }
    }
}
