// Copyright (c) IcedPicViewer. All rights reserved.

using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using IcedPicViewer.Core.Text;
using Microsoft.UI.Xaml;
using WinImageSource = Microsoft.UI.Xaml.Media.ImageSource;

namespace IcedPicViewer.Models;

/// <summary>
/// Base class for everything the gallery can render: an image
/// (<see cref="ImageItem"/>) or a video (<see cref="VideoItem"/>).
///
/// <para>
/// Holds everything that is identical between the two: the media identity
/// (<see cref="Media"/>, <see cref="Id"/>, <see cref="Name"/>), the on-disk
/// metadata (<see cref="FileSize"/>, <see cref="ModifiedTime"/>), the
/// displayable thumbnails (<see cref="Thumbnail"/>, <see cref="FullImage"/>),
/// and the loading state (<see cref="IsThumbnailLoading"/>). Subclasses add
/// the per-kind extras — pixel dimensions for images, duration / audio flag
/// for videos.
/// </para>
///
/// <para>
/// The class is <c>abstract</c> because there is no meaningful "generic
/// media" — every concrete item has either image-specific or video-specific
/// metadata that has to be filled in by the gallery pipeline. Use
/// <see cref="Media"/>.<see cref="MediaRef.Kind"/> to dispatch on the
/// concrete type when needed; for the gallery template, prefer binding to
/// the properties exposed here (and on the concrete type) and using
/// <see cref="IsVideoVisibility"/> to toggle the &gt; overlay.
/// </para>
/// </summary>
public abstract partial class MediaItem : ObservableObject, IMediaEntry
{
    public MediaRef Media { get; protected set; }
    public string Id { get; protected set; }
    public string Name { get; protected set; }
    public long FileSize { get; }
    public DateTime ModifiedTime { get; }

    // Oriented original pixel size. Filled when the thumbnail decodes.
    // 0 / 0 until then / if unknown.
    public int OriginalWidth { get; private set; }
    public int OriginalHeight { get; private set; }

    // True when the current concrete type represents a video. Pure
    // function of Media.Kind (which is immutable after construction),
    // so this is safe to evaluate at any time and to bind with Mode=OneTime.
    public bool IsVideo => Media.Kind == MediaKind.Video;
    public Visibility IsVideoVisibility => IsVideo ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial WinImageSource? Thumbnail { get; set; }

    [ObservableProperty]
    public partial WinImageSource? FullImage { get; set; }

    /// <summary>
    /// True when <see cref="FullImage"/> was decoded at the source's native
    /// pixel size - either an uncapped (1:1) load or a capped load whose
    /// source already fit the cap. Written by the viewer's load paths, read
    /// by the 1:1 cache-reuse check and the preload overwrite guard (WinUI 3
    /// image sources expose no usable pixel size for this).
    /// </summary>
    public bool FullImageIsNative { get; set; }

    /// <summary>
    /// Max-edge cap of the decode that produced <see cref="FullImage"/>
    /// when <see cref="FullImageIsNative"/> is false; null for native or
    /// uncapped decodes. Lets the viewer tell a Fit decode made for a small
    /// window from one large enough for the current viewport.
    /// </summary>
    public int? FullImageDecodedMaxSize { get; set; }

    // True while the thumbnail is being decoded on a worker thread. The
    // gallery template overlays a ProgressRing on top of the empty Image
    // while this is true, replacing what would otherwise be a blank /
    // light-coloured placeholder card. The flag is set on construction
    // (the caller is about to schedule LoadThumbnailAsync) and cleared
    // by GalleryViewModel.LoadThumbnailAsync's outer finally — that way
    // every exit path (cache hit, success, decode failure, cancellation)
    // reliably hides the spinner.
    [ObservableProperty]
    public partial bool IsThumbnailLoading { get; set; }

    public Visibility IsThumbnailLoadingVisibility => IsThumbnailLoading
        ? Visibility.Visible
        : Visibility.Collapsed;

    protected MediaItem(MediaRef media, long fileSize, DateTime modifiedTime, int originalWidth, int originalHeight)
    {
        Media = media;
        Id = media.ToString();
        Name = media.IsInArchive
            ? Path.GetFileName(media.ArchiveEntry!)
            : Path.GetFileName(media.Path);
        FileSize = fileSize;
        ModifiedTime = modifiedTime;
        OriginalWidth = originalWidth;
        OriginalHeight = originalHeight;
        // Construction time = "thumbnail not yet decoded". The gallery
        // template renders a ProgressRing for every item that has this
        // bit set, and GalleryViewModel.LoadThumbnailAsync's finally
        // block clears it. Items that find a valid cached thumbnail in
        // the LRU still go through LoadThumbnailAsync — the finally
        // there clears the bit even on the early-return cache-hit path.
        IsThumbnailLoading = true;
    }

    /// <summary>Set oriented original pixels after thumbnail decode. Notifies InfoLine.</summary>
    public void ApplyOriginalSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (width == OriginalWidth && height == OriginalHeight) return;
        OriginalWidth = width;
        OriginalHeight = height;
        OnPropertyChanged(nameof(OriginalWidth));
        OnPropertyChanged(nameof(OriginalHeight));
        OnPropertyChanged(nameof(InfoLine));
        OnPropertyChanged(nameof(OriginalSizeText));
    }

    public string FileSizeText => MediaDisplay.FormatFileSize(FileSize);

    /// <summary>
    /// Gallery hover / viewer chrome: "W×H · m:ss · 2.1 MB".
    /// Pixel size is the oriented original, never the decoded thumbnail.
    /// </summary>
    public string InfoLine => MediaDisplay.FormatInfoLine(
        MediaDisplay.FormatPixelSize(OriginalWidth, OriginalHeight),
        InfoDurationText,
        FileSizeText);

    /// <summary>Video duration fragment for <see cref="InfoLine"/>; empty on images.</summary>
    protected virtual string InfoDurationText => "";

    /// <summary>
    /// Subtitle text shown on the gallery card — for images this is
    /// "WIDTH×HEIGHT" (or "Unknown" when the size could not be determined
    /// from a corrupt file), for videos it adds the duration so the user
    /// sees at a glance which videos are short clips vs feature-length
    /// recordings. Kept as a single bound string (not two TextBlocks with
    /// Visibility bindings) so x:Bind on a base <c>MediaItem</c> data
    /// context stays type-safe.
    /// </summary>
    public abstract string OriginalSizeText { get; }

    /// <summary>
    /// Where this item physically lives, formatted for the masonry overlay:
    ///   - loose file: parent directory (e.g. <c>C:\Users\foo\photos\sub</c>)
    ///   - archive entry: the archive's own filename (e.g. <c>photos.zip</c>),
    ///     since the entry path inside the archive is not a real on-disk path
    ///     and showing the archive's full path makes the overlay too long
    ///     to be useful in a small tile.
    ///
    /// <see cref="ImageItem"/> and <see cref="VideoItem"/> both want the
    /// same "where does this live" answer, so the implementation lives on
    /// the base class — subclasses only override the parts that differ.
    /// </summary>
    public string DisplayLocation
    {
        get
        {
            if (Media.IsInArchive)
            {
                return Path.GetFileName(Media.Path);
            }
            var dir = Path.GetDirectoryName(Media.Path);
            return string.IsNullOrEmpty(dir) ? "" : dir;
        }
    }

    /// <summary>
    /// Short "where is this" label for the window title: the archive's file
    /// name for an archive entry, otherwise the containing directory's name
    /// (not its full path). Empty when the directory cannot be resolved.
    /// </summary>
    public string LocationName
    {
        get
        {
            if (Media.IsInArchive)
            {
                return Path.GetFileName(Media.Path);
            }

            var dir = Path.GetDirectoryName(Media.Path);
            if (string.IsNullOrEmpty(dir)) return "";

            try
            {
                return new DirectoryInfo(dir).Name;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Badly formed path from a scanner edge case: fall back to
                // the raw directory string rather than hiding the location.
                Trace.TraceWarning($"MediaItem.LocationName failed for {dir}: {ex.Message}");
                return dir;
            }
        }
    }

    /// <summary>
    /// Rebind this item to a new on-disk path. Used when the FileSystemWatcher
    /// reports a rename — keeps the same MediaItem instance but updates its
    /// identity, name, and media. Callers are responsible for re-inserting
    /// the item into any collection so indexes refresh.
    /// </summary>
    public virtual void UpdateMedia(MediaRef media)
    {
        var kindChanged = Media.Kind != media.Kind;
        Media = media;
        Id = media.ToString();
        Name = media.IsInArchive
            ? Path.GetFileName(media.ArchiveEntry!)
            : Path.GetFileName(media.Path);
        if (kindChanged)
        {
            OnPropertyChanged(nameof(IsVideo));
            OnPropertyChanged(nameof(IsVideoVisibility));
        }
    }
}
