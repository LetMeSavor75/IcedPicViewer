// Copyright (c) IcedPicViewer. All rights reserved.

using Windows.Graphics.Imaging;

namespace IcedPicViewer.Services.Interfaces;

/// <summary>
/// Oriented original size plus a decoded thumbnail bitmap (no PNG wrap).
/// <see cref="Duration"/>, <see cref="VideoCodec"/> and <see cref="HasAudio"/>
/// are set for videos when known (the persisted disk cache only stores the
/// bitmap + size + duration, so a disk hit leaves the codec fields empty).
/// </summary>
public readonly record struct CachedThumb(
    SoftwareBitmap Bitmap,
    int OriginalWidth,
    int OriginalHeight,
    TimeSpan? Duration = null,
    string? VideoCodec = null,
    bool HasAudio = false);

/// <summary>
/// Bounded LRU cache for decoded thumbnails. Shared between the image
/// and video pipelines. Safe for concurrent workers (gallery semaphore).
/// </summary>
public interface IThumbnailCache
{
    bool TryGet(string key, out CachedThumb? thumb);

    /// <remarks>
    /// Named <c>Store</c> rather than <c>Set</c> because CA1716 flags
    /// <c>Set</c> as a VB.NET reserved keyword.
    /// </remarks>
    void Store(string key, CachedThumb thumb);
}
