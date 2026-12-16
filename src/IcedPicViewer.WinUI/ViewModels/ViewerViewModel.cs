// Copyright (c) IcedPicViewer. All rights reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IcedPicViewer.Core.Text;
using IcedPicViewer.Models;
using IcedPicViewer.Services;
using IcedPicViewer.Services.Interfaces;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using WinImageSource = Microsoft.UI.Xaml.Media.ImageSource;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace IcedPicViewer.ViewModels;

public partial class ViewerViewModel : ObservableObject, IDisposable
{
    private readonly GalleryViewModel _galleryViewModel;
    private readonly IMediaLoader _imageLoader;
    private readonly IVideoMetadataService _videoMetadataService;
    private readonly INavigationService _navigationService;
    private readonly IDialogService _dialogService;
    private readonly ISettingsService _settingsService;
    // Fit-mode full-image decode cap. The actual cap is derived from the
    // window's physical size (see ComputeFitDecodeMaxSize) — decoding a
    // 5120-edge bitmap for a 1080p window wastes 5-7x the pixels/memory.
    private const int FitDecodeMinEdge = 2048;
    private const int FitDecodeMaxEdge = 5120;
    private const double FitDecodeMargin = 1.25;
    private const int FitDecodeFallbackEdge = 2560;

    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _preloadCts;
    private CancellationTokenSource? _fullResCts;
    private CancellationTokenSource? _playCts;
    private int _playGeneration;
    private MediaPlayer? _mediaPlayer;
    private string? _currentPlaybackPath;
    private VideoItem? _currentPlaybackVideo;
    private bool _currentPlaybackNeedsRemuxFallback;
    private readonly VlcPlaybackService _vlc = new();

    // Items currently holding a viewer-decoded FullImage (Fit/1:1/preload).
    // Kept to the current item + its two neighbours so flipping through a
    // folder does not pin one 5120-edge bitmap (tens of MB) per visited item
    // for the lifetime of the gallery session.
    private readonly HashSet<MediaItem> _viewerCachedItems = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActualWidth))]
    [NotifyPropertyChangedFor(nameof(ActualHeight))]
    [NotifyPropertyChangedFor(nameof(ImagePath))]
    [NotifyPropertyChangedFor(nameof(IsVideo))]
    [NotifyPropertyChangedFor(nameof(ImageHostVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerHostVisibility))]
    [NotifyPropertyChangedFor(nameof(IsPlayOverlayVisibility))]
    [NotifyPropertyChangedFor(nameof(PrePlayStripVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerFitContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerActualSizeContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerStretch))]
    [NotifyPropertyChangedFor(nameof(FitModeBtnVisibility))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    public partial MediaItem? SelectedItem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActualWidth))]
    [NotifyPropertyChangedFor(nameof(ActualHeight))]
    public partial WinImageSource? DisplayImage { get; set; }

    public event EventHandler? DisplayImageChanged;

    // The displayed bitmap's pixel dimensions. ActualWidth/Height fall back
    // to SelectedItem.OriginalWidth/Height until the bitmap has loaded.
    [ObservableProperty]
    public partial int DisplayActualWidth { get; set; }

    [ObservableProperty]
    public partial int DisplayActualHeight { get; set; }

    public int ActualWidth => DisplayActualWidth > 0 ? DisplayActualWidth : SelectedItem?.OriginalWidth ?? 0;

    public int ActualHeight => DisplayActualHeight > 0 ? DisplayActualHeight : SelectedItem?.OriginalHeight ?? 0;

    public string ImagePath => SelectedItem?.Media.ToString() ?? string.Empty;

    /// <summary>
    /// True when the currently-displayed item is a video. Forwarded from
    /// <see cref="MediaItem.IsVideo"/>; bound by the viewer's overlay
    /// chrome (FitMode button visibility, the play overlay, and the
    /// ImageHost/PlayerHost swap).
    /// </summary>
    public bool IsVideo => SelectedItem?.IsVideo ?? false;

    // ----------------------------------------------------------------
    // Slideshow: auto-advance to the next image every interval. The
    // timer fires on the dispatcher, ticks call NavigateNextAsync.
    // Stops on end-of-images (no more items) or when the user closes
    // the viewer / starts a non-slideshow navigation.
    //
    // Two surfaces trigger this: the gallery's "Slideshow" button
    // (opens the viewer at the current item and calls StartSlideshow
    // — see GalleryView.SlideshowBtn_Click) and the viewer's own
    // Slideshow button (toggle). Both go through the same Start /
    // Stop methods so the state is consistent.
    // ----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideshowGlyph))]
    [NotifyPropertyChangedFor(nameof(SlideshowLabel))]
    [NotifyPropertyChangedFor(nameof(SlideshowTooltip))]
    [NotifyCanExecuteChangedFor(nameof(SlideshowCommand))]
    public partial bool IsSlideshowActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideshowLoopGlyph))]
    [NotifyPropertyChangedFor(nameof(SlideshowLoopLabel))]
    [NotifyPropertyChangedFor(nameof(SlideshowLoopTooltip))]
    public partial bool IsSlideshowLooping { get; set; }

    partial void OnIsSlideshowLoopingChanged(bool value)
    {
        // Persist. Same write-back happens for every other preference
        // property in this VM — see OnIsSlideshowShufflingChanged,
        // OnSlideshowIntervalChanged, OnVolumeChanged. The constructor
        // sets the property from the persisted value first, which fires
        // this same partial method and writes the same value back; the
        // duplicate is harmless (ScheduleSave coalesces and the JSON
        // round-trip is idempotent).
        _settingsService.Current.SlideshowLoop = value;
        _settingsService.ScheduleSave();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideshowShuffleGlyph))]
    [NotifyPropertyChangedFor(nameof(SlideshowShuffleLabel))]
    [NotifyPropertyChangedFor(nameof(SlideshowShuffleTooltip))]
    public partial bool IsSlideshowShuffling { get; set; }

    // Flipping shuffle on clears the queue + the last-shown tracker
    // so the very next tick (which might fire 1s away) starts a
    // fresh cycle. Toggling shuffle off doesn't clear — the queue
    // is unused in sequential mode and the next on-toggle will
    // overwrite it anyway.
    partial void OnIsSlideshowShufflingChanged(bool value)
    {
        if (value)
        {
            _shuffleQueue.Clear();
            _lastShuffleIndex = -1;
        }
        // Persist (same write-back pattern as OnIsSlideshowLoopingChanged).
        _settingsService.Current.SlideshowShuffle = value;
        _settingsService.ScheduleSave();
    }

    public string SlideshowGlyph => IsSlideshowActive ? "\uE71A" /* Stop */ : "\uE768" /* Play */;
    public string SlideshowLabel => IsSlideshowActive ? UiCopy.StopSlideshow : UiCopy.Slideshow;
    public string SlideshowTooltip => IsSlideshowActive
        ? UiCopy.StopSlideshow
        : $"开始幻灯片（每 {SlideshowInterval:0.#} 秒）";

    // Loop button — same glyph in both states, but a different
    // background tint would normally distinguish the active one.
    // Tooltip + label flip on/off so the user still gets a visible
    // hint. The "loop" semantic means "wrap to first when the
    // slideshow reaches the end" — without it, the slideshow stops
    // at the last image. Note: ignored in shuffle mode (a random
    // pick at the end can land on any item, so the "end" is never
    // reached in the conventional sense).
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "x:Bind target — the property's value is read by XAML through an instance member access; the static-friendly body is intentional.")]
    public string SlideshowLoopGlyph => "\uE8ED"; // RepeatAll
    public string SlideshowLoopLabel => IsSlideshowLooping ? "循环开" : "循环关";
    public string SlideshowLoopTooltip => IsSlideshowLooping
        ? "循环：到末尾后回到第一张"
        : "不循环：到末尾后停止";

    // Shuffle button — pick a random next index on each tick instead
    // of incrementing CurrentIndex. Single Random instance per VM
    // is sufficient (the slideshow is a singleton; new Random is
    // only needed when many threads contend, which the dispatcher
    // timer pattern doesn't).
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "x:Bind target — the property's value is read by XAML through an instance member access; the static-friendly body is intentional.")]
    public string SlideshowShuffleGlyph => "\uE8B1"; // Shuffle
    public string SlideshowShuffleLabel => IsSlideshowShuffling ? "随机开" : "随机关";
    public string SlideshowShuffleTooltip => IsSlideshowShuffling
        ? "随机：每次随机下一张"
        : "顺序：按列表依次播放";

    /// <summary>
    /// Auto-advance interval in seconds. Stored as <c>double</c> (not
    /// <see cref="TimeSpan"/>) so a WinUI <c>Slider</c> can bind TwoWay
    /// without a converter. The setter also re-arms the running timer
    /// so the user sees the new interval take effect immediately on
    /// the next tick — no need to stop+start the slideshow after
    /// dragging the slider.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideshowIntervalText))]
    [NotifyPropertyChangedFor(nameof(SlideshowTooltip))]
    public partial double SlideshowInterval { get; set; } = 5.0;

    partial void OnSlideshowIntervalChanged(double value)
    {
        // Same live-rearm behaviour as the previous TimeSpan-based
        // setter: a running slideshow picks up the new cadence
        // immediately. We don't clamp here — the Slider's Minimum
        // / Maximum on the XAML side enforces the [1, 30] range
        // and the input contract; the VM trusts the binding.
        if (IsSlideshowActive && _slideshowTimer is not null)
        {
            _slideshowTimer.Interval = TimeSpan.FromSeconds(value);
        }
        // Persist. Same write-back pattern as the other preference
        // properties — see OnIsSlideshowLoopingChanged.
        _settingsService.Current.SlideshowInterval = value;
        _settingsService.ScheduleSave();
    }

    /// <summary>
    /// Human-readable "5" / "7.5" text for display next to the
    /// slider. Re-raises on <see cref="SlideshowInterval"/>
    /// changes via the <c>[NotifyPropertyChangedFor]</c> attribute
    /// above, so the label tracks the slider value live.
    /// </summary>
    public string SlideshowIntervalText => SlideshowInterval.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private DispatcherQueueTimer? _slideshowTimer;

    // ----------------------------------------------------------------
    // Pinned error hint (viewer InfoBar).
    //
    // The user wants playback-failure hints to STICK — no auto-dismiss
    // timer, no close button. The hint clears only when the user moves
    // on (back to gallery, Next, Prev, Delete, open a different item)
    // because <see cref="OnSelectedItemChanged"/> sets
    // <see cref="ErrorMessage"/> back to null on every SelectedItem
    // swap. The view renders the message in a read-only TextBox so the
    // user can select and Ctrl+C the codec name / HRESULT / system
    // message for troubleshooting or web search — important for
    // diagnoses like "ProRes needs LAV Filters" where the user wants
    // the exact codec string to copy into a search box.
    // ----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsErrorBarOpen))]
    [NotifyPropertyChangedFor(nameof(IsErrorBarVisibility))]
    public partial string? ErrorMessage { get; set; }

    /// <summary>
    /// True when <see cref="ErrorMessage"/> holds a non-empty hint to
    /// show. Drives the error panel's visibility (via the
    /// <see cref="IsErrorBarVisibility"/> sibling for XAML binding).
    /// Computed (not a separate field) so any path that clears
    /// <c>ErrorMessage</c> automatically collapses the bar — there's
    /// no separate flag that could go out of sync.
    /// </summary>
    public bool IsErrorBarOpen => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>
    /// Visibility projection of <see cref="IsErrorBarOpen"/> for XAML
    /// binding. The viewer page's pinned error panel binds its
    /// Visibility to this — no converter needed.
    /// </summary>
    public Visibility IsErrorBarVisibility => IsErrorBarOpen
        ? Visibility.Visible
        : Visibility.Collapsed;

    /// <summary>
    /// Start the slideshow using the current
    /// <see cref="SlideshowInterval"/>. Parameterless because the
    /// interval is now a bindable property — the gallery's Slideshow
    /// button no longer needs to pass it explicitly (it reads
    /// <c>ViewModel.SlideshowInterval</c> via x:Bind), and the
    /// viewer's own SlideshowCommand has direct access.
    /// </summary>
    public void StartSlideshow()
    {
        IsSlideshowActive = true;
        _slideshowTimer ??= CreateSlideshowTimer();
        _slideshowTimer.Interval = TimeSpan.FromSeconds(SlideshowInterval);
        _slideshowTimer.Start();
    }

    public void StopSlideshow()
    {
        if (!IsSlideshowActive) return;
        _slideshowTimer?.Stop();
        IsSlideshowActive = false;
    }

    /// <summary>
    /// RelayCommand entry point for the viewer's Slideshow button.
    /// Toggles start / stop with the same default interval as the
    /// last start. The gallery's Slideshow button goes through
    /// <see cref="StartSlideshow"/> directly with the gallery's
    /// <see cref="GalleryViewModel.SlideshowInterval"/> — the two
    /// surfaces converge on the same timer.
    /// </summary>
    [RelayCommand]
    private void Slideshow()
    {
        if (IsSlideshowActive)
        {
            StopSlideshow();
        }
        else
        {
            StartSlideshow();
        }
    }

    private DispatcherQueueTimer CreateSlideshowTimer()
    {
        var timer = _dispatcher.CreateTimer();
        timer.IsRepeating = true;
        timer.Tick += OnSlideshowTick;
        return timer;
    }

    private async void OnSlideshowTick(DispatcherQueueTimer sender, object args)
    {
        if (Items.Count == 0) return;

        // End-of-set policy. Skipped in shuffle mode: a shuffle pick
        // can land on any image (including past the current), so the
        // conventional "reached the last image" check doesn't apply
        // and would just falsely stop the slideshow. Sequential mode
        // still respects the loop / no-loop choice.
        if (!IsSlideshowShuffling && CurrentIndex >= Items.Count - 1 && !IsSlideshowLooping)
        {
            StopSlideshow();
            return;
        }

        if (IsSlideshowShuffling && Items.Count > 1)
        {
            // Smart shuffle: a queue of all-but-shuffled indices.
            // Each tick dequeue's the next index, so within one cycle
            // (queue length) the same image is never picked twice
            // (no consecutive repeat — the goal of "smart shuffle").
            // When the queue drains, RefillShuffleQueue builds a new
            // full shuffle of [0, Count) so the next cycle is also
            // repeat-free internally. The boundary case (last image
            // of the previous cycle = first image of the new cycle)
            // is handled inside RefillShuffleQueue by swapping the
            // first element out if it would repeat the just-shown
            // index, so the slideshow never shows the same image
            // back-to-back across a cycle boundary either.
            if (_shuffleQueue.Count == 0)
            {
                RefillShuffleQueue();
            }
            var nextIdx = _shuffleQueue.Dequeue();
            _lastShuffleIndex = nextIdx;
            CurrentIndex = nextIdx;
            // Direct CurrentIndex set bypasses NavigateNextCommand,
            // which is the path that calls ShowSelectedItemAsync and
            // populates DisplayImage for the view. Without this
            // explicit call, the index updates in the UI (DisplayIndex)
            // but the bitmap doesn't refresh —
            // the viewer keeps showing the previous image.
            await ShowSelectedItemAsync();
        }
        else if (IsSlideshowLooping && CurrentIndex >= Items.Count - 1)
        {
            // Loop semantics: wrap to the first image rather than
            // calling NavigateNext (which would short-circuit at
            // the end via CanNavigateNext). Same caveat as the shuffle
            // branch: direct CurrentIndex set means we have to drive
            // ShowSelectedItemAsync ourselves.
            CurrentIndex = 0;
            await ShowSelectedItemAsync();
        }
        else
        {
            _ = NavigateNextCommand.ExecuteAsync(null);
        }
    }

    /// <summary>
    /// Build a new shuffled permutation of <c>[0, Items.Count)</c>
    /// and enqueue it. Fisher-Yates so the distribution is uniform.
    /// If the first element of the new queue would equal
    /// <c>_lastShuffleIndex</c> (the image shown at the end of the
    /// previous cycle), swap it with a random later position so the
    /// boundary doesn't show the same image twice in a row.
    /// </summary>
    private void RefillShuffleQueue()
    {
        var n = Items.Count;
        _shuffleQueue.Clear();
        var indices = new int[n];
        for (int i = 0; i < n; i++) indices[i] = i;
        for (int i = n - 1; i > 0; i--)
        {
            int j = _slideshowRandom.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }
        if (n > 1 && indices[0] == _lastShuffleIndex)
        {
            // Swap with a position in [1, n) so the boundary image
            // doesn't repeat. Pick from later in the array to keep
            // the first-cycle image being a "fresh" pick after the
            // gap.
            int swapWith = _slideshowRandom.Next(1, n);
            (indices[0], indices[swapWith]) = (indices[swapWith], indices[0]);
        }
        foreach (var idx in indices) _shuffleQueue.Enqueue(idx);
    }

    private readonly System.Random _slideshowRandom = new();

    // Smart-shuffle state. The queue is the "no consecutive repeat"
    // buffer: enqueue a Fisher-Yates permutation of [0, Count),
    // dequeue one per tick, refill when empty. _lastShuffleIndex is
    // remembered across cycle boundaries so RefillShuffleQueue can
    // avoid putting the just-shown image first in the new cycle.
    // The queue is intentionally NOT cleared on manual nav
    // (Next/Prev clicks) — per the user spec "不做 smart history
    // (只防连续重复)", manual navigation doesn't perturb the cycle.
    private readonly System.Collections.Generic.Queue<int> _shuffleQueue = new();
    private int _lastShuffleIndex = -1;

    // ----------------------------------------------------------------
    // Animated WebP frame clock.
    //
    // The platform imaging stack serves WebP as a still (verified
    // 2026-10-14), so the viewer plays animated WebP itself through a lazy
    // streaming FFmpeg player (AnimatedWebpPlayer): a small prefetch window
    // (~4 frames) instead of decoding every frame up front, looping by
    // reopening the stream ahead of the consumer. Navigating to another item
    // disposes the player and drops its prefetched frames.
    // ----------------------------------------------------------------
    private DispatcherQueueTimer? _webpAnimTimer;
    private CancellationTokenSource? _webpAnimCts;
    private AnimatedWebpPlayer? _webpPlayer;
    private int _webpAnimGeneration;

    private DispatcherQueueTimer CreateWebpTimer()
    {
        var timer = _dispatcher.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += OnWebpAnimTick;
        return timer;
    }

    private void OnWebpAnimTick(DispatcherQueueTimer sender, object args)
    {
        _ = ShowNextWebpFrameAsync();
    }

    /// <summary>
    /// Starts the streaming frame clock for <paramref name="item"/> when it
    /// is an animated WebP. All other items clear any previous animation.
    /// </summary>
    private async Task StartWebpAnimationAsync(MediaItem item, CancellationToken ct)
    {
        ClearWebpAnimation();

        var name = item.Media.ArchiveEntry ?? item.Media.Path;
        if (!name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return;

        AnimatedWebpPlayer? player;
        try
        {
            player = _imageLoader.TryOpenAnimatedPlayer(item.Media);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"StartWebpAnimationAsync open error: {ex.Message}");
            return;
        }
        if (player is null) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var generation = ++_webpAnimGeneration;
        _webpAnimCts = cts;
        try
        {
            var first = await player.NextAsync(cts.Token);
            if (first is null || cts.IsCancellationRequested || generation != _webpAnimGeneration
                || !ReferenceEquals(SelectedItem, item))
            {
                player.Dispose();
                if (ReferenceEquals(_webpAnimCts, cts))
                {
                    _webpAnimCts = null;
                    cts.Dispose();
                }
                return;
            }

            _webpPlayer = player;
            DisplayImage = first.Value.Frame;
            _webpAnimTimer ??= CreateWebpTimer();
            _webpAnimTimer.Interval = TimeSpan.FromMilliseconds(first.Value.DelayMs);
            _webpAnimTimer.Start();
        }
        catch (OperationCanceledException)
        {
            player.Dispose();
            if (ReferenceEquals(_webpAnimCts, cts))
            {
                _webpAnimCts = null;
                cts.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"StartWebpAnimationAsync error: {ex.Message}");
            player.Dispose();
            if (ReferenceEquals(_webpAnimCts, cts))
            {
                _webpAnimCts = null;
                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Fetches the next prefetched frame and re-arms the clock with that
    /// frame's delay (per-frame delays vary; a one-shot timer mirrors them
    /// exactly instead of quantising to a fixed tick).
    /// </summary>
    private async Task ShowNextWebpFrameAsync()
    {
        var player = _webpPlayer;
        var cts = _webpAnimCts;
        if (player is null || cts is null) return;
        var generation = _webpAnimGeneration;

        try
        {
            var next = await player.NextAsync(cts.Token);
            if (next is null)
            {
                _webpAnimTimer?.Stop();
                return;
            }
            if (cts.IsCancellationRequested || generation != _webpAnimGeneration
                || !ReferenceEquals(_webpPlayer, player))
            {
                return;
            }

            DisplayImage = next.Value.Frame;
            _webpAnimTimer ??= CreateWebpTimer();
            _webpAnimTimer.Interval = TimeSpan.FromMilliseconds(next.Value.DelayMs);
            _webpAnimTimer.Start();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"ShowNextWebpFrameAsync error: {ex.Message}");
        }
    }

    /// <summary>Stops the frame clock (the stream stays alive for resume/reload).</summary>
    private void StopWebpAnimation()
    {
        _webpAnimTimer?.Stop();
    }

    private void ClearWebpAnimation()
    {
        _webpAnimGeneration++;
        _webpAnimTimer?.Stop();
        var cts = _webpAnimCts;
        _webpAnimCts = null;
        cts?.Cancel();
        cts?.Dispose();
        var player = _webpPlayer;
        _webpPlayer = null;
        player?.Dispose();
    }

    // ----------------------------------------------------------------
    // Video playback state.
    //
    // The viewer has two distinct surface modes: image (existing static
    // Image + Fit/1:1 toggle + minimap) and video (static first frame
    // overlaid with a centered play button that, on click, swaps the
    // surface to a MediaPlayerElement driven by a lazily-created
    // MediaPlayer). Both surfaces share the same Grid.Row so they
    // occupy the same screen real estate; visibility on their parent
    // Grids (ImageHost / PlayerHost) determines which one is on screen.
    //
    // The MediaPlayer is created on the first Play() call and torn
    // down by StopAndDisposePlayer() whenever the viewer navigates
    // away (next / prev / close / dispose). This matches the user
    // spec "点/Space 才创建 MediaPlayerElement 并 dispose" — we don't
    // pay the native player cost until the user actually wants
    // playback, and we never leak a player across navigations.
    // ----------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerHostVisibility))]
    [NotifyPropertyChangedFor(nameof(IsPlayOverlayVisibility))]
    [NotifyPropertyChangedFor(nameof(PrePlayStripVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerFitContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerActualSizeContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(VlcSurfaceVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerStretch))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    public partial bool IsVideoPlaying { get; set; }

    /// <summary>
    /// True when playback uses LibVLC soft-render (MF cannot decode the codec).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerFitContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerActualSizeContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(VlcSurfaceVisibility))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    public partial bool IsUsingVlc { get; set; }

    /// <summary>LibVLC player for <see cref="Controls.VlcImageSurface"/> binding.</summary>
    [ObservableProperty]
    public partial VlcMediaPlayer? VlcPlayer { get; set; }

    public Visibility VlcSurfaceVisibility =>
        IsVideo && IsVideoPlaying && IsUsingVlc ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// True while PlayAsync is running its preparation phase (remux /
    /// extract / MediaPlayer init), before the first frame renders.
    /// Used to show a ProgressRing so the user knows the app hasn't
    /// frozen during the potentially slow remux step.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlayOverlayVisibility))]
    [NotifyPropertyChangedFor(nameof(PrePlayStripVisibility))]
    [NotifyPropertyChangedFor(nameof(IsVideoPreparingVisibility))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    public partial bool IsVideoPreparing { get; set; }

    /// <summary>
    /// Fit-mode toggle, shared between the image and video surfaces. The
    /// view binds each surface to its own visibility / Stretch / ScrollMode
    /// based on this flag plus <see cref="IsVideo"/>. True = fit-to-view
    /// (current default), false = 1:1 native resolution. For images
    /// this swaps between the existing Viewbox and the ScrollViewer-with-
    /// minimap; for videos it swaps between a Grid host (Fit) and a
    /// ScrollViewer host (1:1) — the MediaPlayerElement itself is
    /// reparented between the two via code-behind.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayerFitContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerActualSizeContainerVisibility))]
    [NotifyPropertyChangedFor(nameof(PlayerStretch))]
    [NotifyPropertyChangedFor(nameof(PlayerUseBuiltInControls))]
    public partial bool IsFitMode { get; set; } = true;

    partial void OnIsFitModeChanged(bool value)
    {
        if (!value && SelectedItem != null)
        {
            // Entering 1:1: abort any in-flight capped load and force a full-res decode for current item.
            _loadCts?.Cancel();
            _fullResCts?.Cancel();
            _fullResCts?.Dispose();
            _fullResCts = new CancellationTokenSource();
            _ = LoadFullResFor1To1Async(SelectedItem, _fullResCts.Token);
        }
        else if (value)
        {
            // Entering Fit: abort any pending full-res upgrade. A native-size
            // bitmap cached by 1:1 is much larger than the Viewbox needs, so
            // reload a Fit-capped decode for still images; if the window grew
            // while the cache was capped, refresh that instead.
            _fullResCts?.Cancel();
            _fullResCts?.Dispose();
            _fullResCts = null;

            if (SelectedItem is { } fitItem &&
                IsResizableStillImage(fitItem.Media))
            {
                var fitTarget = ComputeFitDecodeMaxSize();
                var oversized = IsImageCacheOversizedForFit(fitItem, fitTarget);
                var undersized = fitItem.FullImage != null &&
                                 !ShouldReuseFullImageCache(fitItem, fitTarget);
                if (oversized || undersized)
                {
                    ResetLoadCts();
                    _ = LoadFullAsync(fitItem, fitTarget, _loadCts!.Token, forceReload: oversized);
                }
            }
        }

        // Persist (same write-back pattern as the slideshow preferences).
        _settingsService.Current.ViewerFitMode = value;
        _settingsService.ScheduleSave();
    }

    private async Task LoadFullResFor1To1Async(MediaItem item, CancellationToken ct)
    {
        try
        {
            var result = await _imageLoader.LoadFullAsync(item.Media, targetMaxSize: null, ct);
            if (ct.IsCancellationRequested) return;

            if (result is { } loaded)
            {
                SetViewerCachedImage(item, loaded, targetMaxSize: null);
                if (ReferenceEquals(SelectedItem, item))
                {
                    DisplayImage = loaded.Source;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadFullResFor1To1Async error: {ex.Message}");
        }
    }

    /// <summary>
    /// The active <see cref="MediaPlayer"/> for video playback, or null
    /// when the viewer is showing the static first frame (or an image).
    /// The view's <c>MediaPlayerElement.MediaPlayer</c> binds OneWay to
    /// this property — setting it to null detaches the player from the
    /// surface so the view can safely fall back to the static frame.
    /// </summary>
    public MediaPlayer? MediaPlayer
    {
        get => _mediaPlayer;
        private set => SetProperty(ref _mediaPlayer, value);
    }

    // Visibility helpers — bound by the view to swap the image / player
    // surfaces and to hide image-only chrome (Fit/1:1 button) when
    // the current item is a video. All three (plus the helpers below)
    // are computed from IsVideo + IsVideoPlaying; the [Notify...]
    // attributes on SelectedItem and IsVideoPlaying above take care of
    // re-firing PropertyChanged when either input changes.

    public Visibility ImageHostVisibility => !IsVideo ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PlayerHostVisibility => IsVideo ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsPlayOverlayVisibility => IsVideo && !IsVideoPlaying && !IsVideoPreparing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Visibility for the bottom pre-playback control strip (▶ + filename
    /// + duration + volume slider). Visible only when the current item
    /// is a video AND playback hasn't started yet — once playback starts
    /// the MediaPlayerElement's own built-in transport controls take over
    /// (in Fit mode) or the 1:1 mode custom strip takes over (when the
    /// user has toggled to native resolution). Showing both at once would
    /// duplicate the chrome and look messy.
    ///
    /// The center Play button (IsPlayOverlayVisibility) is shown in
    /// parallel with this strip — different elements, same gating intent
    /// ("we have a video ready to play, no player yet"). The center
    /// button is the primary entry point; the strip is a secondary
    /// surface for adjusting volume / seeing filename + duration before
    /// committing to playback.
    /// </summary>
    public Visibility PrePlayStripVisibility => IsVideo && !IsVideoPlaying && !IsVideoPreparing ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsVideoPreparingVisibility => IsVideo && IsVideoPreparing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// The current MediaPlayer volume, on the [0.0, 1.0] scale that
    /// <see cref="MediaPlayer.Volume"/> uses internally. Bound by the
    /// pre-playback strip's volume Slider and pushed into
    /// <see cref="MediaPlayer.Volume"/> at construction time in
    /// <see cref="PlayAsync"/>.
    ///
    /// <para>
    /// Why this lives on the VM rather than directly on the player:
    /// <see cref="MediaPlayer"/> only exists between Play() and
    /// StopAndDisposePlayer(), but the user expects to see and adjust
    /// volume before pressing play. Persisting this value across
    /// sessions (see ISettingsService) means the user picks 50% once,
    /// closes the app, reopens the same .mov — volume stays at 50%.
    /// </para>
    ///
    /// <para>
    /// The set range mirrors MediaPlayer.Volume's contract: values
    /// outside [0.0, 1.0] are clamped to that range so a stuck-key
    /// slider never produces a silent video (< 0) or a "loud enough
    /// to clip the DAC" overdrive (> 1).
    /// </para>
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumePercent))]
    public partial double Volume { get; set; } = 1.0;

    /// <summary>
    /// Volume rendered as an integer percentage (e.g. "0" / "50" /
    /// "100") with a "%" suffix. The underlying Volume stays on the
    /// [0.0, 1.0] scale because that's what <see cref="MediaPlayer.Volume"/>
    /// wants; this view is purely for the human-readable label next to
    /// the slider. Binding it with <c>Mode=OneWay</c> (vs. TwoWay on
    /// the underlying Volume) means a stray binding-source edit can't
    /// accidentally re-write through the percentage and lose precision.
    /// </summary>
    public string VolumePercent => $"{(int)Math.Round(Volume * 100.0)}%";

    /// <summary>
    /// True while playback is muted. Mute is deliberately NOT persisted: what the
    /// user expects to survive a restart is the level they chose, not a session
    /// state that would greet them with silence. Muting leaves
    /// <see cref="Volume"/> untouched, so unmuting — or playing next launch —
    /// returns the remembered level.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteGlyph))]
    [NotifyPropertyChangedFor(nameof(MuteTooltip))]
    public partial bool IsMuted { get; set; }

    /// <summary>Speaker / muted-speaker glyph (Segoe MDL2) for the mute toggle.</summary>
    public string MuteGlyph => IsMuted ? "\uE74F" : "\uE767";

    public string MuteTooltip => IsMuted ? UiCopy.Unmute : UiCopy.Mute;

    /// <summary>
    /// The volume actually pushed into a player: 0 while muted, otherwise
    /// <see cref="Volume"/>. Single definition so MediaPlayer, LibVLC and the
    /// start-playback path can never disagree about what "muted" means.
    /// </summary>
    public double EffectiveVolume => IsMuted ? 0.0 : Math.Clamp(Volume, 0.0, 1.0);

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    partial void OnIsMutedChanged(bool value) => ApplyVolumeToPlayers();

    partial void OnVolumeChanged(double value)
    {
        // Dragging the slider up is an explicit "make it audible" — clear mute so
        // the value shown is the value heard. Muting again is one click.
        if (value > 0.0 && IsMuted) IsMuted = false; // applies via OnIsMutedChanged

        ApplyVolumeToPlayers();

        // Persist the level, never the mute flag. Fires from our slider, from the
        // settings load in the constructor (same value — harmless), and from the
        // built-in transport controls via SyncVolumeFromPlayer.
        _settingsService.Current.VideoVolume = Math.Clamp(value, 0.0, 1.0);
        _settingsService.ScheduleSave();
    }

    /// <summary>
    /// Pushes <see cref="EffectiveVolume"/> + <see cref="IsMuted"/> into whichever
    /// player is live (none, MediaPlayer, or LibVLC). Must never throw: a player
    /// disposed mid-flight must not break the mute button or the slider.
    ///
    /// <para>
    /// MediaPlayer.IsMuted is set as well, not just Volume = 0: the built-in
    /// transport controls own their own mute flag, and leaving it true after the
    /// user raised the volume here would look exactly like "volume is broken".
    /// </para>
    /// </summary>
    private void ApplyVolumeToPlayers()
    {
        var volume = EffectiveVolume;

        if (_mediaPlayer is not null)
        {
            _syncingVolumeState = true;
            try
            {
                _mediaPlayer.IsMuted = IsMuted;
                _mediaPlayer.Volume = volume;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"ViewerViewModel.ApplyVolumeToPlayers: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _syncingVolumeState = false;
            }
        }

        if (IsUsingVlc)
        {
            try { _vlc.Volume = volume; }
            catch (Exception ex)
            {
                Trace.TraceWarning($"ViewerViewModel.ApplyVolumeToPlayers VLC: {ex.Message}");
            }
        }
    }

    // Re-entrancy guard for both directions of the volume/mute sync: a push into
    // the player re-raises its change events, which would otherwise bounce
    // straight back in here.
    private bool _syncingVolumeState;

    /// <summary>
    /// MediaPlayerElement's built-in transport controls (Fit mode, during
    /// playback) change <see cref="MediaPlayer.Volume"/> directly — its speaker
    /// flyout works on the player, not on this VM. Without this handler those
    /// changes were invisible to the VM and therefore never persisted: the exact
    /// "volume is not remembered" path. Fires on a background thread, so the
    /// state update is marshalled.
    /// </summary>
    private void OnMediaPlayerVolumeChanged(MediaPlayer sender, object args)
    {
        var player = sender;
        if (!_dispatcher.TryEnqueue(() => SyncVolumeFromPlayer(player)))
        {
            Trace.TraceWarning("ViewerViewModel: VolumeChanged dropped (dispatcher unavailable)");
        }
    }

    /// <summary>Same as <see cref="OnMediaPlayerVolumeChanged"/>, for the player's own mute flag.</summary>
    private void OnMediaPlayerIsMutedChanged(MediaPlayer sender, object args)
    {
        var player = sender;
        if (!_dispatcher.TryEnqueue(() => SyncMuteFromPlayer(player)))
        {
            Trace.TraceWarning("ViewerViewModel: IsMutedChanged dropped (dispatcher unavailable)");
        }
    }

    private void SyncVolumeFromPlayer(MediaPlayer player)
    {
        if (!ReferenceEquals(player, _mediaPlayer) || _syncingVolumeState) return;

        double value;
        try { value = Math.Clamp(player.Volume, 0.0, 1.0); }
        catch (Exception ex)
        {
            Trace.TraceWarning($"ViewerViewModel.SyncVolumeFromPlayer: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        _syncingVolumeState = true;
        try
        {
            if (value <= 0.0 && Volume > 0.0)
            {
                // "0" is ambiguous coming from the transport controls: dragged to
                // zero or muted. Treat it as mute so the remembered level survives
                // (a restart stays audible) — the mute button restores it in one
                // click, and an explicit 0 via our own slider still persists 0.
                IsMuted = true;
            }
            else
            {
                if (IsMuted) IsMuted = false;
                Volume = value;
            }
        }
        finally
        {
            _syncingVolumeState = false;
        }
    }

    private void SyncMuteFromPlayer(MediaPlayer player)
    {
        if (!ReferenceEquals(player, _mediaPlayer) || _syncingVolumeState) return;

        bool muted;
        try { muted = player.IsMuted; }
        catch (Exception ex)
        {
            Trace.TraceWarning($"ViewerViewModel.SyncMuteFromPlayer: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (muted == IsMuted) return;

        _syncingVolumeState = true;
        try { IsMuted = muted; } // Volume (the remembered level) is untouched
        finally { _syncingVolumeState = false; }
    }

    /// <summary>
    /// "0:42" / "1:23:45" formatted duration for the pre-playback strip.
    /// Empty when the current item isn't a video, so binding it directly
    /// to a TextBlock produces "—" naturally for images.
    /// </summary>
    public string PrePlayDurationText =>
        SelectedItem is VideoItem v && v.Duration > TimeSpan.Zero
            ? FormatDuration(v.Duration)
            : string.Empty;

    /// <summary>
    /// Fractional transcode progress in [0, 1]. Updated via IProgress
    /// callbacks from the FFmpeg.AutoGen DoTranscode loop. Bound to
    /// a ProgressBar in the pre-play strip's transcode state.
    /// </summary>
    private static string FormatDuration(TimeSpan d)
    {
        // hh:mm:ss only when ≥ 1 hour; mm:ss otherwise. Matches the
        // format the existing PlayerControlsStrip uses (it has the same
        // helper inline) — duplicated here rather than shared because
        // the PlayerControlsStrip version is private to its file.
        if (d.TotalHours >= 1.0)
        {
            return $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}";
        }
        return $"{(int)d.TotalMinutes}:{d.Seconds:00}";
    }

    /// <summary>
    /// Visibility for the Grid that hosts the MediaPlayerElement in
    /// Fit mode. Collapsed when not a video, in 1:1 mode (the
    /// ScrollViewer host takes over), or not yet playing (the
    /// "no media" state would otherwise lay out an opaque dead
    /// surface on top of the PlayOverlay button and intercept
    /// clicks). Gating the container (rather than just the
    /// MediaPlayerElement) means even the host's hit-test area
    /// goes away, so the PlayOverlay button sees real pointer
    /// events on the first interaction.
    /// </summary>
    public Visibility PlayerFitContainerVisibility =>
        IsVideo && IsFitMode && IsVideoPlaying && !IsUsingVlc ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Visibility for the ScrollViewer that hosts the MediaPlayerElement
    /// in 1:1 mode. Collapsed in Fit mode and when not yet playing
    /// (so the PlayOverlay button can be clicked).
    /// </summary>
    public Visibility PlayerActualSizeContainerVisibility =>
        IsVideo && !IsFitMode && IsVideoPlaying && !IsUsingVlc ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FitModeBtnVisibility => !IsVideo ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// <see cref="MediaPlayerElement.Stretch"/> binding. Fit mode =
    /// Uniform (scale to fit the viewport); 1:1 mode = None (native
    /// resolution, scrollable). Toggles when the user clicks the
    /// Fit/1:1 button; the view's OnViewModelPropertyChanged
    /// handler also reparents the element between the two
    /// containers so the layout (Grid vs ScrollViewer) is correct
    /// for the chosen stretch.
    /// </summary>
    public Microsoft.UI.Xaml.Media.Stretch PlayerStretch =>
        IsFitMode ? Microsoft.UI.Xaml.Media.Stretch.Uniform : Microsoft.UI.Xaml.Media.Stretch.None;

    /// <summary>
    /// True when the MediaPlayerElement should use its built-in WinUI
    /// transport controls (Fit mode); false when the view's custom
    /// controls strip should take over (1:1 mode, where the built-in
    /// controls would scroll with the content). The custom strip is
    /// pinned at the bottom of the 1:1 container so the user always
    /// has a way to pause without having to scroll down to the
    /// element's bottom edge.
    /// </summary>
    public bool PlayerUseBuiltInControls => IsFitMode;

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private async Task PlayAsync()
    {
        if (SelectedItem is not VideoItem video) return;
        if (_mediaPlayer != null || IsUsingVlc) return;

        // Every play attempt owns a fresh generation + CTS. Navigation /
        // closing bumps the generation and cancels the CTS (StopAndDisposePlayer),
        // so an in-flight remux / metadata open / VLC extraction aborts and its
        // continuation cannot start playback for an item the user left.
        var generation = ++_playGeneration;
        var oldPlayCts = _playCts;
        _playCts = null;
        oldPlayCts?.Cancel();
        oldPlayCts?.Dispose();
        var playCts = new CancellationTokenSource();
        _playCts = playCts;
        var ct = playCts.Token;
        var isStale = () => generation != _playGeneration
                            || ct.IsCancellationRequested
                            || !ReferenceEquals(SelectedItem, video);

        string? playbackPath = null;
        IsVideoPreparing = true;
        ErrorMessage = null;
        try
        {
            if (string.IsNullOrEmpty(video.Codec))
            {
                var meta = await _videoMetadataService.GetVideoMetadataAsync(video.Media, ct);
                if (isStale()) return;
                if (meta is { } m)
                    video.ApplyCodec(m.VideoCodec, m.HasAudio);
            }

            // Prefer LibVLC for codecs MF cannot remux/decode (VP8/WebM, …).
            if (PreferLibVlcPlayback(video))
            {
                await PlayWithVlcAsync(video, generation, ct).ConfigureAwait(true);
                return;
            }

            // Non-MP4 containers (MKV / MOV / AVI) attempt direct Media
            // Foundation playback first so a machine that supports them pays
            // zero temp-file writes; if MF rejects the file asynchronously,
            // HandleMediaFailedOnUiThread falls back to remux. A previously
            // remuxed loose file hits the session cache first.
            bool directFallback = false;
            var cachedRemux = _videoMetadataService.TryGetCachedRemuxedPath(video.Media);
            if (cachedRemux is not null)
            {
                playbackPath = cachedRemux;
            }
            else if (IsDirectMfPlaybackCandidate(video.Media))
            {
                directFallback = true;
                playbackPath = await _videoMetadataService
                    .GetPlaybackFilePathAsync(video.Media, remuxIfNeeded: false, ct: ct)
                    .ConfigureAwait(true);
            }
            else
            {
                // Get a file path Media Foundation can read (may remux to MP4).
                playbackPath = await _videoMetadataService
                    .GetPlaybackFilePathAsync(video.Media, ct: ct)
                    .ConfigureAwait(true);
            }
            if (isStale())
            {
                ReleasePlaybackPath(ref playbackPath);
                return;
            }

            if (await TryStartMediaPlayerAsync(video, playbackPath, generation, directFallback, ct).ConfigureAwait(true))
            {
                playbackPath = null; // now owned by _currentPlaybackPath
            }
            else
            {
                ReleasePlaybackPath(ref playbackPath);
            }
        }
        catch (Exception ex) when (isStale())
        {
            // Navigating away / closing while preparing is not an error. The
            // current player state belongs to StopAndDisposePlayer or a newer
            // PlayAsync, so only release the temp path this attempt obtained.
            if (ex is not OperationCanceledException)
            {
                Trace.TraceWarning($"ViewerViewModel.PlayAsync aborted for stale {video.Id}: {ex.GetType().Name}: {ex.Message}");
            }
            ReleasePlaybackPath(ref playbackPath);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"ViewerViewModel.PlayAsync error for {video.Id}: {ex.GetType().Name}: {ex.Message}");

            // Remux/MF prep failed — try LibVLC on original container before giving up.
            if (ex is not OperationCanceledException && SelectedItem is VideoItem vRetry)
            {
                try
                {
                    if (playbackPath != null)
                    {
                        _videoMetadataService.ReleasePlaybackFilePath(playbackPath);
                        playbackPath = null;
                        _currentPlaybackPath = null;
                    }
                    _currentPlaybackVideo = null;
                    _currentPlaybackNeedsRemuxFallback = false;
                    MediaPlayer = null;
                    await PlayWithVlcAsync(vRetry, generation, ct).ConfigureAwait(true);
                    return;
                }
                catch (Exception vlcEx)
                {
                    Trace.TraceError($"ViewerViewModel.PlayAsync VLC fallback: {vlcEx.Message}");
                }
            }

            if (isStale()) return;

            MediaPlayer = null;
            IsUsingVlc = false;
            VlcPlayer = null;
            IsVideoPlaying = false;
            _currentPlaybackVideo = null;
            _currentPlaybackNeedsRemuxFallback = false;
            if (playbackPath != null)
            {
                _videoMetadataService.ReleasePlaybackFilePath(playbackPath);
                playbackPath = null;
                _currentPlaybackPath = null;
            }

            if (ex is not OperationCanceledException)
            {
                var codec = SelectedItem is VideoItem v ? v.Codec : string.Empty;
                ErrorMessage = BuildPrePlayErrorMessage(ex, codec);
            }
        }
        finally
        {
            if (generation == _playGeneration)
            {
                IsVideoPreparing = false;
            }
        }
    }

    private static bool IsDirectMfPlaybackCandidate(MediaRef media)
    {
        var sourceName = media.IsInArchive ? media.ArchiveEntry ?? string.Empty : media.Path;
        var ext = Path.GetExtension(sourceName);
        return ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avi", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Opens and starts a Media Player for <paramref name="playbackPath"/>.
    /// Returns false when the attempt became stale before the player started
    /// (caller still owns <paramref name="playbackPath"/>); on success the
    /// path ownership moves to <see cref="_currentPlaybackPath"/>.
    /// </summary>
    private async Task<bool> TryStartMediaPlayerAsync(
        VideoItem video,
        string playbackPath,
        int generation,
        bool directRemuxFallback,
        CancellationToken ct)
    {
        var file = await StorageFile.GetFileFromPathAsync(playbackPath);
        if (generation != _playGeneration || ct.IsCancellationRequested ||
            !ReferenceEquals(SelectedItem, video))
        {
            return false;
        }

        var source = MediaSource.CreateFromStorageFile(file);
        var player = new MediaPlayer
        {
            Volume = EffectiveVolume,
            IsMuted = IsMuted,
        };
        player.VolumeChanged += OnMediaPlayerVolumeChanged;
        player.IsMutedChanged += OnMediaPlayerIsMutedChanged;
        player.MediaOpened += OnMediaPlayerOpened;
        player.MediaFailed += OnMediaPlayerFailed;

        _currentPlaybackPath = playbackPath;
        _currentPlaybackVideo = video;
        _currentPlaybackNeedsRemuxFallback = directRemuxFallback;
        MediaPlayer = player;
        IsUsingVlc = false;
        IsVideoPlaying = true;
        try
        {
            player.Source = source;
            player.Play();
            return true;
        }
        catch
        {
            MediaPlayer = null;
            _currentPlaybackPath = null;
            _currentPlaybackVideo = null;
            _currentPlaybackNeedsRemuxFallback = false;
            IsVideoPlaying = false;
            _ = DisposeMediaPlayerOffThreadAsync(player);
            try { source.Dispose(); }
            catch (Exception ex) { Trace.TraceWarning($"ViewerViewModel: source dispose threw: {ex.GetType().Name}: {ex.Message}"); }
            throw;
        }
    }

    private Task DisposeMediaPlayerOffThreadAsync(MediaPlayer player, string? releasePath = null)
    {
        return Task.Run(() =>
        {
            try
            {
                player.MediaOpened -= OnMediaPlayerOpened;
                player.MediaFailed -= OnMediaPlayerFailed;
                player.VolumeChanged -= OnMediaPlayerVolumeChanged;
                player.IsMutedChanged -= OnMediaPlayerIsMutedChanged;
                player.Pause();
                player.Source = null;
                player.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceWarning($"ViewerViewModel: failed player dispose threw: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (releasePath is not null)
                {
                    try { _videoMetadataService.ReleasePlaybackFilePath(releasePath); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Trace.TraceWarning($"ViewerViewModel: failed release threw: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        });
    }

    /// <summary>
    /// Runs after a direct MKV MediaPlayer attempt fails asynchronously:
    /// disposes the failed player, remuxes the already-prepared source to MP4
    /// and starts a fresh player. If remux fails, tries LibVLC on the
    /// original container before surfacing the preparation error.
    /// </summary>
    private async Task FallbackDirectPlaybackToRemuxAsync(
        VideoItem video,
        string? directPath,
        Task disposeTask)
    {
        var generation = ++_playGeneration;
        var oldPlayCts = _playCts;
        _playCts = null;
        oldPlayCts?.Cancel();
        oldPlayCts?.Dispose();
        var playCts = new CancellationTokenSource();
        _playCts = playCts;
        var ct = playCts.Token;
        var isStale = () => generation != _playGeneration
                            || ct.IsCancellationRequested
                            || !ReferenceEquals(SelectedItem, video);

        IsVideoPreparing = true;
        ErrorMessage = null;
        string? sourcePath = directPath;
        string? remuxedPath = null;
        try
        {
            await disposeTask.ConfigureAwait(true);
            if (string.IsNullOrEmpty(sourcePath))
                throw new InvalidOperationException("Direct playback failed without a playback path.");
            if (isStale()) return;

            remuxedPath = await _videoMetadataService
                .RemuxPlaybackFileAsync(video.Media, sourcePath, ct)
                .ConfigureAwait(true);
            // The direct source (archive extract temp) is no longer needed.
            _videoMetadataService.ReleasePlaybackFilePath(sourcePath);
            sourcePath = null;

            if (isStale())
            {
                ReleasePlaybackPath(ref remuxedPath);
                return;
            }
            if (await TryStartMediaPlayerAsync(video, remuxedPath, generation, directRemuxFallback: false, ct).ConfigureAwait(true))
            {
                remuxedPath = null; // now owned by _currentPlaybackPath
            }
            else
            {
                ReleasePlaybackPath(ref remuxedPath);
            }
        }
        catch (Exception ex) when (isStale())
        {
            if (ex is not OperationCanceledException)
            {
                Trace.TraceWarning($"ViewerViewModel direct-fallback aborted for stale {video.Id}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"ViewerViewModel direct-fallback remux failed for {video.Id}: {ex.GetType().Name}: {ex.Message}");
            if (sourcePath is not null)
            {
                var path = sourcePath;
                ReleasePlaybackPath(ref path);
                sourcePath = null;
            }
            ReleasePlaybackPath(ref remuxedPath);

            // Remux failed — try LibVLC on the original container before giving up.
            if (ex is not OperationCanceledException && ReferenceEquals(SelectedItem, video))
            {
                try
                {
                    _currentPlaybackVideo = null;
                    _currentPlaybackNeedsRemuxFallback = false;
                    MediaPlayer = null;
                    await PlayWithVlcAsync(video, generation, ct).ConfigureAwait(true);
                    return;
                }
                catch (Exception vlcEx)
                {
                    Trace.TraceError($"ViewerViewModel direct-fallback VLC: {vlcEx.Message}");
                }
            }
            if (isStale()) return;

            MediaPlayer = null;
            IsUsingVlc = false;
            VlcPlayer = null;
            IsVideoPlaying = false;
            _currentPlaybackVideo = null;
            _currentPlaybackNeedsRemuxFallback = false;
            ErrorMessage = BuildPrePlayErrorMessage(ex, video.Codec);
        }
        finally
        {
            if (sourcePath is not null)
            {
                var path = sourcePath;
                ReleasePlaybackPath(ref path);
            }
            if (remuxedPath is not null)
            {
                var path = remuxedPath;
                ReleasePlaybackPath(ref path);
            }
            if (generation == _playGeneration)
            {
                IsVideoPreparing = false;
            }
        }
    }

    private void ReleasePlaybackPath(ref string? path)
    {
        if (path is null) return;
        try
        {
            _videoMetadataService.ReleasePlaybackFilePath(path);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"ViewerViewModel.ReleasePlaybackPath: {ex.Message}");
        }
        path = null;
    }

    private bool CanPlay() =>
        IsVideo && !IsVideoPlaying && !IsVideoPreparing && _mediaPlayer == null && !IsUsingVlc;

    /// <summary>
    /// Codecs / containers that Windows Media Foundation cannot remux into MP4
    /// or decode natively — use LibVLC.
    /// </summary>
    internal static bool PreferLibVlcPlayback(VideoItem video)
    {
        var c = (video.Codec ?? string.Empty).Trim().ToLowerInvariant();
        if (c is "vp8" or "vp9" or "av1" or "theora" ||
            c.StartsWith("vp8", StringComparison.Ordinal) ||
            c.StartsWith("vp9", StringComparison.Ordinal) ||
            c.StartsWith("av1", StringComparison.Ordinal) ||
            c.StartsWith("prores", StringComparison.Ordinal))
        {
            return true;
        }

        var path = video.Media.IsInArchive
            ? (video.Media.ArchiveEntry ?? string.Empty)
            : video.Media.Path;
        var ext = Path.GetExtension(path);
        // WebM is almost always VP8/VP9/AV1 — remux-to-MP4 fails; MF demux is weak.
        if (ext.Equals(".webm", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private async Task PlayWithVlcAsync(VideoItem video, int generation, CancellationToken ct)
    {
        // Warm-up may still be loading LibVLC native code on its worker;
        // wait asynchronously so the UI stays responsive (progress ring shown).
        try
        {
            await Task.Run(() => _vlc.EnsureInitialized(), ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (generation != _playGeneration || ct.IsCancellationRequested || !ReferenceEquals(SelectedItem, video))
        {
            return;
        }
        if (!_vlc.IsAvailable)
        {
            throw new InvalidOperationException(UiCopy.LibVlcUnavailable);
        }

        // Original container — no MP4 remux (VP8 cannot live in MP4).
        var path = await _videoMetadataService
            .GetPlaybackFilePathAsync(video.Media, remuxIfNeeded: false, ct: ct)
            .ConfigureAwait(true);

        if (generation != _playGeneration || ct.IsCancellationRequested || !ReferenceEquals(SelectedItem, video))
        {
            _videoMetadataService.ReleasePlaybackFilePath(path);
            return;
        }

        if (!await _vlc.LoadPathAsync(path, ct).ConfigureAwait(true))
        {
            if (ct.IsCancellationRequested || generation != _playGeneration || !ReferenceEquals(SelectedItem, video))
            {
                _videoMetadataService.ReleasePlaybackFilePath(path);
                return;
            }
            _videoMetadataService.ReleasePlaybackFilePath(path);
            throw new InvalidOperationException(UiCopy.LibVlcOpenFailed(path));
        }

        if (generation != _playGeneration || ct.IsCancellationRequested || !ReferenceEquals(SelectedItem, video))
        {
            _vlc.Stop();
            _videoMetadataService.ReleasePlaybackFilePath(path);
            return;
        }

        _vlc.Volume = EffectiveVolume;
        VlcPlayer = _vlc.Player;
        _currentPlaybackPath = path;
        _currentPlaybackVideo = video;
        _currentPlaybackNeedsRemuxFallback = false;
        IsUsingVlc = true;
        IsVideoPlaying = true;
        _vlc.Play();
    }

    /// <summary>0–100 seek for WH_KEYBOARD digit keys (MF + VLC).</summary>
    public void SeekPlaybackToPercent(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (IsUsingVlc)
        {
            _vlc.SeekFraction(percent / 100.0);
            return;
        }

        var player = _mediaPlayer;
        if (player is null) return;
        var duration = player.PlaybackSession.NaturalDuration;
        if (duration == TimeSpan.Zero) return;
        var wasPlaying = player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (wasPlaying) player.Pause();
        player.PlaybackSession.Position = TimeSpan.FromSeconds(duration.TotalSeconds * percent / 100.0);
        if (wasPlaying) player.Play();
    }

    public void ToggleVlcPlayPause()
    {
        if (IsUsingVlc) _vlc.TogglePlayPause();
    }

    // ----------------------------------------------------------------
    // MediaPlayer event handlers.
    //
    // MediaOpened is informational — fired after the source's first
    // frame is decoded and ready to render. Useful for "loading" state
    // in the future; right now we only log it so a misbehaving file
    // leaves a breadcrumb in Trace output.
    //
    // MediaFailed is the critical one. Without it, MediaPlayer silently
    // sits there doing nothing when MF rejects the source — this is the
    // bug behind "the .mov remuxes but won't actually play": the remux
    // produces a valid MP4 file, MediaPlayer.Source accepts it, but MF
    // then can't decode the codec inside (typical: HEVC/H.265 on Win10,
    // or any codec the OS doesn't ship a decoder for). The user
    // previously saw "no error + no playback" — we'd swallow the only
    // signal that something went wrong. We now marshal the error to
    // the UI thread, log it via Trace, and surface a user-visible hint.
    // ----------------------------------------------------------------

    private void OnMediaPlayerOpened(MediaPlayer sender, object args)
    {
        Trace.TraceInformation($"ViewerViewModel: MediaPlayer opened for {SelectedItem?.Id}");

        // Once the direct attempt has actually opened, a later failure is a
        // playback/decode error, not a container rejection — do not treat it
        // as a reason to remux the whole file.
        var openedPlayer = sender;
        _dispatcher.TryEnqueue(() =>
        {
            if (ReferenceEquals(openedPlayer, _mediaPlayer))
            {
                _currentPlaybackNeedsRemuxFallback = false;
            }
        });
    }

    private void OnMediaPlayerFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        // MediaFailed fires on a non-UI thread. Capture the failed
        // player and its path right here so the dispatched handler
        // operates on the correct instance even if the user has
        // already navigated away and started a new playback.
        var failedPlayer = sender;
        var failedPath = _currentPlaybackPath;
        if (!_dispatcher.TryEnqueue(() => HandleMediaFailedOnUiThread(failedPlayer, failedPath, args)))
        {
            Trace.TraceWarning($"ViewerViewModel: MediaFailed dropped (dispatcher unavailable): code=0x{args.ExtendedErrorCode:X8}, msg={args.ErrorMessage}");
        }
    }

    private void HandleMediaFailedOnUiThread(MediaPlayer failedPlayer, string? failedPath, MediaPlayerFailedEventArgs args)
    {
        // Only reset VM state if this failed player is still the active
        // one. If the user already navigated away, StopAndDisposePlayer
        // already cleaned up the old player and its temp file - we must
        // NOT kill the new player that replaced it.
        bool isCurrent = ReferenceEquals(failedPlayer, _mediaPlayer);
        if (isCurrent)
        {
            // Detach only for the still-current player. Order: null
            // MediaPlayer first so the XAML code-behind detaches the
            // MediaPlayerElement before IsVideoPlaying flips and changes
            // surface visibility.
            var pathToRelease = _currentPlaybackPath ?? failedPath;
            var video = _currentPlaybackVideo;
            bool canTryRemuxFallback = _currentPlaybackNeedsRemuxFallback &&
                video is not null && ReferenceEquals(SelectedItem, video);

            MediaPlayer = null;
            _currentPlaybackPath = null;
            _currentPlaybackVideo = null;
            _currentPlaybackNeedsRemuxFallback = false;
            IsVideoPlaying = false;

            if (canTryRemuxFallback)
            {
                Trace.TraceWarning(
                    $"ViewerViewModel: direct MF playback failed for {video!.Id} " +
                    $"({args.Error}, hr=0x{args.ExtendedErrorCode:X8}); falling back to remux");
                var disposeTask = DisposeMediaPlayerOffThreadAsync(failedPlayer);
                _ = FallbackDirectPlaybackToRemuxAsync(video, pathToRelease, disposeTask);
                return;
            }

            // MediaPlayer.Dispose can join native threads; keep it (and the
            // temp-file release) off the UI thread. Pinned hint: no
            // auto-dismiss timer, no close button; cleared on navigation.
            _ = DisposeMediaPlayerOffThreadAsync(failedPlayer, pathToRelease);
            Trace.TraceError($"ViewerViewModel.MediaFailed for {SelectedItem?.Id}: error={args.Error}, hr=0x{args.ExtendedErrorCode:X8}, msg={args.ErrorMessage}");
            var codec = SelectedItem is VideoItem v ? v.Codec : string.Empty;
            ErrorMessage = BuildPlaybackErrorMessage(args, codec);
        }
        else
        {
            // Not the active player - StopAndDisposePlayer already
            // disposed it and released its temp file. Skip cleanup
            // (avoid double-release) and skip error hint (the hint
            // belongs to the old video, not the current one).
            Trace.TraceWarning($"ViewerViewModel.MediaFailed for stale player (already navigated away): error={args.Error}, hr=0x{args.ExtendedErrorCode:X8}, msg={args.ErrorMessage}");
        }
    }

    /// <summary>
    /// Turns a MediaPlayer error into a user-friendly explanation. The
    /// raw HRESULT + ErrorMessage is technically accurate but unhelpful
    /// for someone who just wants to know "why doesn't this play?". We
    /// map the most common MF / WinRT error codes to a short explanation
    /// AND, when the codec is known, prepend a codec-specific recovery
    /// hint (e.g. "ProRes needs LAV Filters" or "HEVC needs the Windows
    /// HEVC extension"). Without the codec-aware hint the user gets a
    /// generic "codec not supported" message and has no idea which
    /// specific codec they're dealing with or what to install.
    /// </summary>
    private static string BuildPlaybackErrorMessage(MediaPlayerFailedEventArgs args, string codec)
    {
        var codecHint = VideoPlaybackCopy.GetCodecSpecificHint(codec);
        var categoryHint = args.Error switch
        {
            MediaPlayerError.SourceNotSupported => VideoPlaybackCopy.CategorySourceNotSupported(),
            MediaPlayerError.DecodingError => VideoPlaybackCopy.CategoryDecodingError(),
            MediaPlayerError.NetworkError => VideoPlaybackCopy.CategoryNetworkError(),
            MediaPlayerError.Aborted => VideoPlaybackCopy.CategoryAborted(),
            _ => VideoPlaybackCopy.CategoryUnknown(),
        };

        var codecLine = string.IsNullOrEmpty(codec)
            ? VideoPlaybackCopy.CodecUnknownLine()
            : codec;

        var details = VideoPlaybackCopy.FormatPlaybackDetails(
            $"0x{args.ExtendedErrorCode:X8}",
            args.Error.ToString(),
            codecLine,
            args.ErrorMessage ?? "");

        return VideoPlaybackCopy.ComposeErrorMessage(codecHint, categoryHint, details);
    }

    private static string BuildPrePlayErrorMessage(Exception ex, string codec)
    {
        var codecHint = VideoPlaybackCopy.GetCodecSpecificHint(codec);
        var reason = VideoPlaybackCopy.ClassifyPrePlayException(ex);
        var codecLine = string.IsNullOrEmpty(codec)
            ? VideoPlaybackCopy.CodecUnknownLine()
            : codec;
        var details = VideoPlaybackCopy.FormatPrePlayDetails(ex.GetType().Name, codecLine, ex.Message);
        return VideoPlaybackCopy.ComposeErrorMessage(codecHint, reason, details);
    }

    /// <summary>
    /// Pauses + closes the active MediaPlayer and clears the field so the
    /// view's MediaPlayerElement detaches. Idempotent (no-op when the
    /// player is already null). Called on every navigation boundary
    /// (Next, Previous, Close, Dispose) so we never leak a native
    /// player across item switches.
    /// </summary>
    private void StopAndDisposePlayer()
    {
        // Invalidate any in-flight PlayAsync preparation (metadata open /
        // remux / VLC extraction) before tearing down the current player.
        _playGeneration++;
        var playCts = _playCts;
        _playCts = null;
        playCts?.Cancel();
        playCts?.Dispose();

        var oldPlayer = MediaPlayer;
        var oldPath = _currentPlaybackPath;
        var wasVlc = IsUsingVlc;
        MediaPlayer = null;
        VlcPlayer = null;
        IsUsingVlc = false;
        _currentPlaybackPath = null;
        _currentPlaybackVideo = null;
        _currentPlaybackNeedsRemuxFallback = false;
        IsVideoPlaying = false;
        IsVideoPreparing = false;

        if (wasVlc)
        {
            try { _vlc.Stop(); } // non-blocking: native stop/join runs on a worker
            catch (Exception ex)
            {
                Trace.TraceError($"ViewerViewModel.StopAndDisposePlayer VLC: {ex.Message}");
            }
        }

        if (oldPlayer is null && oldPath is null && !wasVlc) return;

        if (oldPlayer is not null)
        {
            // MediaPlayer tears down decoder/audio threads; Dispose can block
            // for a noticeable time, so detach it (above, MediaPlayer = null
            // lets the view call SetMediaPlayer(null) on the UI thread) and do
            // the native teardown + temp-path release on a worker.
            _ = Task.Run(() =>
            {
                try
                {
                    oldPlayer.MediaOpened -= OnMediaPlayerOpened;
                    oldPlayer.MediaFailed -= OnMediaPlayerFailed;
                    oldPlayer.VolumeChanged -= OnMediaPlayerVolumeChanged;
                    oldPlayer.IsMutedChanged -= OnMediaPlayerIsMutedChanged;
                    oldPlayer.Pause();
                    oldPlayer.Source = null;
                    oldPlayer.Dispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"ViewerViewModel.StopAndDisposePlayer error: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    if (oldPath is not null)
                    {
                        try
                        {
                            _videoMetadataService.ReleasePlaybackFilePath(oldPath);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            Trace.TraceError($"ViewerViewModel.StopAndDisposePlayer: release playback path error: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
            });
            return;
        }

        if (oldPath is not null)
        {
            try
            {
                _videoMetadataService.ReleasePlaybackFilePath(oldPath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceError($"ViewerViewModel.StopAndDisposePlayer: release playback path error: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    partial void OnIsVideoPlayingChanged(bool value)
    {
        // Playback owns the drive while it runs, so the gallery's background
        // thumbnail pass (which reads other files) is held. Hanging this off the
        // flag — rather than the play/stop call sites — means every exit path
        // (stop, navigation, decode failure, app close) releases it.
        _galleryViewModel.HoldBackfillForPlayback(value);
    }

    /// <summary>
    /// The open viewer page holds the gallery's thumbnail backfill too — while
    /// the user flips images, the viewer's own decode work should own the drive
    /// instead of sharing it with background thumbnails. Called from the
    /// ViewerView's Loaded / Unloaded. The two holds (playback / viewer) are
    /// independent, so switching image <-> video keeps both correct.
    /// </summary>
    public void SetViewerBackfillHold(bool held) => _galleryViewModel.HoldBackfillForViewer(held);

    partial void OnDisplayImageChanged(WinImageSource? value)
    {
        DisplayImageChanged?.Invoke(this, EventArgs.Empty);
        if (value is BitmapImage bmp)
        {
            DisplayActualWidth = bmp.PixelWidth;
            DisplayActualHeight = bmp.PixelHeight;
        }
        else
        {
            // Other sources — SoftwareBitmapSource stills (WinUI 3 exposes
            // no PixelWidth there) and animated-WebP frames — fall back to
            // the item's oriented original size, which is exact for the
            // native 1:1 decodes the minimap runs against.
            DisplayActualWidth = SelectedItem?.OriginalWidth ?? 0;
            DisplayActualHeight = SelectedItem?.OriginalHeight ?? 0;
        }
    }

    partial void OnSelectedItemChanged(MediaItem? value)
    {
        DisplayActualWidth = 0;
        DisplayActualHeight = 0;
        // Pinned hint cleanup: a new item means the old error (codec
        // mismatch / decode failure / file error) is no longer
        // relevant. Clearing here covers every navigation path
        // (Next / Prev / Delete / OpenItem / Close — Close sets
        // SelectedItem = null before navigating back to gallery)
        // without sprinkling the same line through each navigation
        // method. Subsequent failures on the new item set
        // ErrorMessage fresh.
        ErrorMessage = null;
    }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial int CurrentIndex { get; set; }

    [ObservableProperty]
    public partial int ItemCount { get; set; }

    private int _displayIndex = 1;
    public int DisplayIndex
    {
        get => _displayIndex;
        private set => SetProperty(ref _displayIndex, value);
    }

    public ObservableCollection<MediaItem> Items => _galleryViewModel.Items;

    public bool CanLoadMore => _galleryViewModel.CanLoadMore && !_galleryViewModel.IsLoadingMore;
    public bool IsLoadingMore => _galleryViewModel.IsLoadingMore;
    public Visibility LoadMoreVisibility => _galleryViewModel.CanLoadMore ? Visibility.Visible : Visibility.Collapsed;

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync()
    {
        if (_galleryViewModel.CanLoadMore && !_galleryViewModel.IsLoadingMore)
        {
            await _galleryViewModel.LoadMoreAsync();
        }
    }

    public ViewerViewModel(GalleryViewModel galleryViewModel, IMediaLoader imageLoader, IVideoMetadataService videoMetadataService, INavigationService navigationService, IDialogService dialogService, ISettingsService settingsService)
    {
        _galleryViewModel = galleryViewModel;
        _imageLoader = imageLoader;
        _videoMetadataService = videoMetadataService;
        _navigationService = navigationService;
        _dialogService = dialogService;
        _settingsService = settingsService;

        // Hydrate persisted preferences. Setting the property here runs
        // the OnXxxChanged partial method (because [ObservableProperty]
        // generates a real setter), which writes the same value back to
        // settings — redundant but harmless. The OnXxxChanged methods
        // null-check _settingsService so the partial-method calls during
        // field initialisation (which run before this constructor body)
        // don't NRE.
        IsSlideshowLooping = _settingsService.Current.SlideshowLoop;
        IsSlideshowShuffling = _settingsService.Current.SlideshowShuffle;
        SlideshowInterval = _settingsService.Current.SlideshowInterval;
        Volume = _settingsService.Current.VideoVolume;
        IsFitMode = _settingsService.Current.ViewerFitMode;

        // Named handlers (not lambdas) so Dispose can unsubscribe — avoids lambda
        // captures keeping this singleton alive past the App's lifetime.
        Items.CollectionChanged += OnItemsCollectionChanged;
        _galleryViewModel.PropertyChanged += OnGalleryPropertyChanged;
    }

    private void OnItemsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        ItemCount = Items.Count;
        NavigatePreviousCommand.NotifyCanExecuteChanged();
        NavigateNextCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasPrevious));
        OnPropertyChanged(nameof(HasNext));
    }

    // 监听 Gallery 的增量加载状态变化，以便单图模式下的 Next 按钮和 Load More 按钮能正确启用/显示
    private void OnGalleryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GalleryViewModel.CanLoadMore) ||
            e.PropertyName == nameof(GalleryViewModel.IsLoadingMore))
        {
            LoadMoreCommand.NotifyCanExecuteChanged();
            NavigateNextCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanLoadMore));
            OnPropertyChanged(nameof(IsLoadingMore));
            OnPropertyChanged(nameof(LoadMoreVisibility));
            OnPropertyChanged(nameof(HasNext));
        }
    }

    partial void OnCurrentIndexChanged(int value)
    {
        DisplayIndex = value + 1;
        _galleryViewModel.LastViewedIndex = value;
        NavigatePreviousCommand.NotifyCanExecuteChanged();
        NavigateNextCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasPrevious));
        OnPropertyChanged(nameof(HasNext));
    }

    private bool CanNavigatePrevious() => Items.Count > 0 && CurrentIndex > 0;

    /// <summary>
    /// 在单图模式下支持“到底自动加载更多”：
    /// 当到达当前已加载图片的末尾，但 Gallery 还有更多图片时，Next 按钮仍然可用。
    /// </summary>
    private bool CanNavigateNext() => Items.Count > 0 && (CurrentIndex < Items.Count - 1 || _galleryViewModel.CanLoadMore);

    /// <summary>
    /// Boundary state for the viewer's edge arrows: a neighbor to go to
    /// exists. Deliberately the boundary half of the commands' CanExecute
    /// ONLY — an async navigation in flight reports CanExecute=false for
    /// its whole duration, and gating the arrows on that collapsed the
    /// arrow the user just clicked for the entire load of a big image.
    /// Same predicate as the commands, so the two can never diverge.
    /// </summary>
    public bool HasPrevious => CanNavigatePrevious();

    /// <inheritdoc cref="HasPrevious"/>
    public bool HasNext => CanNavigateNext();

    [RelayCommand(CanExecute = nameof(CanNavigatePrevious))]
    private async Task NavigatePreviousAsync()
    {
        if (CanNavigatePrevious())
        {
            // Stop any active video playback before switching items — the
            // new image's FullImage is the only thing we want decoded next.
            StopAndDisposePlayer();
            CurrentIndex--;
            await ShowSelectedItemAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanNavigateNext))]
    private async Task NavigateNextAsync()
    {
        // Same navigation-boundary cleanup as NavigatePreviousAsync.
        StopAndDisposePlayer();
        if (CurrentIndex < Items.Count - 1)
        {
            // 正常前进
            CurrentIndex++;
            await ShowSelectedItemAsync();
        }
        else if (_galleryViewModel.CanLoadMore && !_galleryViewModel.IsLoadingMore)
        {
            // 到达当前批次末尾（“到底”）→ 自动触发加载更多（单图模式下的 Load More）
            await _galleryViewModel.LoadMoreAsync();

            // 加载完成后，如果有新图片，则自动前进到下一张
            if (CurrentIndex < Items.Count - 1)
            {
                CurrentIndex++;
                await ShowSelectedItemAsync();
            }
        }
    }

    /// <summary>
    /// Home: jump to the first item of the loaded range (index 0 is always
    /// materialised — page one is what auto-fill fills first).
    /// </summary>
    [RelayCommand]
    private async Task NavigateFirstAsync()
    {
        if (Items.Count == 0 || CurrentIndex <= 0) return;
        StopAndDisposePlayer();
        CurrentIndex = 0;
        await ShowSelectedItemAsync();
    }

    /// <summary>
    /// End: jump to the last item of the loaded range. When the view is
    /// already at the loaded end but more pages exist, one load-more round
    /// runs first — repeated presses therefore walk the batches to the true
    /// end without materialising the whole folder at once (the same bounded
    /// behaviour as Next at a page boundary).
    /// </summary>
    [RelayCommand]
    private async Task NavigateLastAsync()
    {
        if (Items.Count == 0) return;
        if (CurrentIndex >= Items.Count - 1)
        {
            if (!_galleryViewModel.CanLoadMore || _galleryViewModel.IsLoadingMore) return;
            await _galleryViewModel.LoadMoreAsync();
            if (CurrentIndex >= Items.Count - 1) return;
        }
        StopAndDisposePlayer();
        CurrentIndex = Items.Count - 1;
        await ShowSelectedItemAsync();
    }

    [RelayCommand]
    private void Close()
    {
        // Tear down the video player before the navigation pops the page,
        // otherwise the MediaPlayerElement is unloaded by the frame before
        // we get a chance to release the native handle.
        StopAndDisposePlayer();

        // Stop the slideshow timer so the dispatcher doesn't try to
        // call NavigateNextCommand after the page is gone.
        StopSlideshow();

        // Drop the WebP frame cache with the viewer (the frames are only
        // meaningful while this viewer session is alive).
        ClearWebpAnimation();

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = null;

        _fullResCts?.Cancel();
        _fullResCts?.Dispose();
        _fullResCts = null;

        // Drop viewer-decoded full images with the viewer session so memory
        // is returned to the gallery (items remain in Items, thumbnails stay).
        ClearViewerCachedImages();

        SelectedItem = null;
        DisplayImage = null;

        _navigationService.GoBack();
    }

    [RelayCommand]
    private async Task SaveAsAsync()
    {
        if (SelectedItem == null) return;
        await _galleryViewModel.SaveItemAsAsync(SelectedItem);
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedItem == null) return;

        var itemToDelete = SelectedItem;
        var indexToDelete = CurrentIndex;
        var wasLastItem = CurrentIndex >= Items.Count - 1;

        await _galleryViewModel.DeleteItemAsync(itemToDelete);

        if (Items.Count == 0)
        {
            Close();
            return;
        }

        var newIndex = wasLastItem ? Math.Max(0, indexToDelete - 1) : indexToDelete;
        newIndex = Math.Min(newIndex, Items.Count - 1);
        CurrentIndex = newIndex;
        if (Items.Count > 0 && newIndex >= 0 && newIndex < Items.Count)
        {
            SelectedItem = Items[newIndex];
        }
        else
        {
            Close();
            return;
        }
        ItemCount = Items.Count;
        DisplayImage = null;
        // After a delete the navigation target is fresh, so the previous
        // item's player (if any) was already torn down by the gallery
        // deleting the source MediaItem. Re-call for safety in case the
        // VM somehow outlived the index change.
        StopAndDisposePlayer();
        ResetLoadCts();
        var fitTargetSize = IsFitMode ? (int?)ComputeFitDecodeMaxSize() : null;
        await LoadFullAsync(SelectedItem, fitTargetSize, _loadCts!.Token);
        SchedulePreload();
    }

    public async Task OpenItem(MediaItem item)
    {
        // Navigation boundary: tear down any active player from the
        // previous (gallery) item before binding the new one.
        StopAndDisposePlayer();
        ResetLoadCts();

        // Clear the previous image immediately so the user doesn't see a stale
        // bitmap while the new one is decoding. The ProgressRing overlay in
        // the view covers the brief blank state.
        DisplayImage = null;

        SelectedItem = item;
        CurrentIndex = Items.IndexOf(item);
        _galleryViewModel.LastViewedIndex = CurrentIndex;
        ItemCount = Items.Count;

        var fitTargetSize = IsFitMode ? (int?)ComputeFitDecodeMaxSize() : null;
        await LoadFullAsync(item, fitTargetSize, _loadCts!.Token);
        SchedulePreload();
    }

    private async Task LoadFullAsync(
        MediaItem item, int? targetMaxSize, CancellationToken ct, bool forceReload = false)
    {
        if (ct.IsCancellationRequested) return;

        // Any load for the currently selected item takes over the display —
        // stop the WebP frame clock first (it is restarted below when the
        // item turns out to be an animated WebP).
        StopWebpAnimation();

        if (!forceReload && item.FullImage != null && ShouldReuseFullImageCache(item, targetMaxSize))
        {
            DisplayImage = item.FullImage;
            TrimViewerCachedImages();
            await StartWebpAnimationAsync(item, ct);
            return;
        }

        IsLoading = true;
        try
        {
            var result = await _imageLoader.LoadFullAsync(item.Media, targetMaxSize, ct);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (result is { } loaded)
            {
                SetViewerCachedImage(item, loaded, targetMaxSize);
                if (ReferenceEquals(SelectedItem, item))
                {
                    DisplayImage = loaded.Source;
                    if (forceReload)
                    {
                        // A Fit downgrade just replaced a multi-megapixel
                        // native SoftwareBitmapSource. Its native pixels are
                        // released when the completed 1:1 load's state
                        // machine is collected; a non-compacting collection on
                        // the next dispatcher turn makes that prompt (the
                        // toggle is a rare, user-initiated action).
                        _dispatcher.TryEnqueue(() =>
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false));
                    }
                    await StartWebpAnimationAsync(item, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadFullAsync error for {item?.Id}: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Fit-mode decode cap derived from the current window's physical size
    /// (longest edge × 1.25 margin, clamped to [2048, 5120]). 1:1 mode asks
    /// for the native size (null) instead.
    /// </summary>
    private static int ComputeFitDecodeMaxSize()
    {
        try
        {
            if (App.MainWindow is { } window)
            {
                var size = window.AppWindow.Size;
                var longest = Math.Max(size.Width, size.Height);
                if (longest > 0)
                {
                    return Math.Clamp(
                        (int)Math.Ceiling(longest * FitDecodeMargin),
                        FitDecodeMinEdge,
                        FitDecodeMaxEdge);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"ViewerViewModel: window size probe failed: {ex.Message}");
        }

        return FitDecodeFallbackEdge;
    }

    private void SetViewerCachedImage(MediaItem item, FullImageLoadResult loaded, int? targetMaxSize)
    {
        item.FullImage = loaded.Source;
        item.FullImageIsNative = loaded.IsNativeSize;
        item.FullImageDecodedMaxSize = loaded.IsNativeSize ? null : targetMaxSize;
        if (!item.IsVideo)
        {
            _viewerCachedItems.Add(item);
            TrimViewerCachedImages();
        }
    }

    private static bool IsResizableStillImage(MediaRef media)
    {
        var name = media.IsInArchive ? media.ArchiveEntry ?? string.Empty : media.Path;
        var ext = Path.GetExtension(name);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heic", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImageCacheOversizedForFit(MediaItem item, int fitTarget)
    {
        if (item.FullImage is null) return false;
        var sourceLongest = Math.Max(item.OriginalWidth, item.OriginalHeight);
        if (sourceLongest > 0 && sourceLongest <= fitTarget) return false;
        if (item.FullImageIsNative) return sourceLongest > fitTarget;
        return item.FullImageDecodedMaxSize is { } decoded && decoded > fitTarget;
    }

    /// <summary>
    /// Called (debounced) when the viewer page changes size. In Fit mode a
    /// larger viewport can need a higher-resolution decode than the one
    /// already cached; smaller viewports keep the existing bitmap (it only
    /// downscales in the Viewbox and stays sharp if the user grows it again).
    /// </summary>
    public void RefreshFitDecodeForViewport()
    {
        if (_disposed || !IsFitMode || IsLoading || _loadCts is null) return;
        if (SelectedItem is not { } item || item.IsVideo) return;
        if (!IsResizableStillImage(item.Media) || item.FullImage is null) return;

        var target = ComputeFitDecodeMaxSize();
        if (ShouldReuseFullImageCache(item, target)) return;
        _ = LoadFullAsync(item, target, _loadCts.Token);
    }

    /// <summary>
    /// Keeps viewer-decoded full images only for the current item and its
    /// immediate neighbors (the preload window). Everything else is dropped
    /// so memory stays bounded while flipping through a folder.
    /// </summary>
    private void TrimViewerCachedImages()
    {
        if (_viewerCachedItems.Count == 0) return;

        var keep = new HashSet<MediaItem>();
        if (SelectedItem is { } current) keep.Add(current);
        var idx = CurrentIndex;
        if (idx >= 0 && idx < Items.Count)
        {
            keep.Add(Items[idx]);
            if (idx > 0) keep.Add(Items[idx - 1]);
            if (idx + 1 < Items.Count) keep.Add(Items[idx + 1]);
        }

        List<MediaItem>? drop = null;
        foreach (var item in _viewerCachedItems)
        {
            if (!keep.Contains(item)) (drop ??= new()).Add(item);
        }
        if (drop is null) return;

        foreach (var item in drop)
        {
            _viewerCachedItems.Remove(item);
            item.FullImage = null;
            item.FullImageIsNative = false;
            item.FullImageDecodedMaxSize = null;
        }
    }

    private void ClearViewerCachedImages()
    {
        foreach (var item in _viewerCachedItems)
        {
            item.FullImage = null;
            item.FullImageIsNative = false;
            item.FullImageDecodedMaxSize = null;
        }
        _viewerCachedItems.Clear();
    }

    private static bool ShouldReuseFullImageCache(MediaItem item, int? targetMaxSize)
    {
        if (item.Media.Kind == MediaKind.Video) return true; // Videos reuse the FFmpeg-extracted poster frame (set in gallery); BitmapDecoder path does not work on video files.
        // For Fit (capped request) reuse a native decode or any capped decode
        // that is at least as large as the new cap. A smaller cached cap is
        // re-decoded so growing the window / entering fullscreen stays sharp.
        if (targetMaxSize.HasValue)
        {
            if (item.FullImageIsNative) return true;
            return item.FullImageDecodedMaxSize is { } decoded &&
                   decoded >= targetMaxSize.Value;
        }
        // For 1:1 (native request) only reuse a decode that already ran at
        // the source's native size (uncapped load, or a capped load whose
        // source fit the cap — the loader reports which).
        return item.FullImageIsNative;
    }

    private async Task ShowSelectedItemAsync()
    {
        if (CurrentIndex >= 0 && CurrentIndex < Items.Count)
        {
            // Navigation boundary: stop any active video playback (this also
            // covers the slideshow's direct CurrentIndex writes, which do not
            // pass through NavigatePrevious/Next).
            StopAndDisposePlayer();
            SelectedItem = Items[CurrentIndex];
            ResetLoadCts();
            var fitTargetSize = IsFitMode ? (int?)ComputeFitDecodeMaxSize() : null;
            await LoadFullAsync(SelectedItem, fitTargetSize, _loadCts!.Token);
            SchedulePreload();
        }
    }

    private void SchedulePreload()
    {
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = new CancellationTokenSource();
        var preloadToken = _preloadCts.Token;
        _ = PreloadAdjacentAsync(preloadToken);
    }

    private async Task PreloadAdjacentAsync(CancellationToken ct)
    {
        var nextIdx = CurrentIndex + 1;
        var prevIdx = CurrentIndex - 1;

        var preloadTasks = new List<Task>(2);
        if (nextIdx < Items.Count)
        {
            preloadTasks.Add(PreloadItemAsync(Items[nextIdx], ct));
        }
        if (prevIdx >= 0)
        {
            preloadTasks.Add(PreloadItemAsync(Items[prevIdx], ct));
        }
        if (preloadTasks.Count == 0) return;

        try
        {
            await Task.WhenAll(preloadTasks);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"PreloadAdjacentAsync error: {ex.Message}");
        }
    }

    private async Task PreloadItemAsync(MediaItem item, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || item.FullImage != null) return;
        try
        {
            var preloadTarget = ComputeFitDecodeMaxSize();
            var result = await _imageLoader.LoadFullAsync(item.Media, preloadTarget, ct);
            if (!ct.IsCancellationRequested && result is { } loaded)
            {
                // Do not overwrite a native-size decode that landed while
                // this preload was running (entering 1:1 loads full res);
                // a capped preload result may replace another capped one.
                if (item.FullImageIsNative)
                {
                    return;
                }
                SetViewerCachedImage(item, loaded, preloadTarget);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceError($"PreloadItemAsync error for {item?.Id}: {ex.Message}");
        }
    }

    /// <summary>
    /// Cancels any in-flight full-image load and swaps in a fresh cts. Callers
    /// must read <c>_loadCts.Token</c> immediately after (use null-forgiving),
    /// then pass it to <see cref="LoadFullAsync"/>. <see cref="Close"/>
    /// uses a different destroy-then-null pattern because it tears the VM
    /// down entirely.
    /// </summary>
    private void ResetLoadCts()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();

        _fullResCts?.Cancel();
        _fullResCts?.Dispose();
        _fullResCts = null;
    }

    private bool _disposed;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            // Last-chance native handle release. The MediaPlayer holds
            // an OS-level render pipeline; if the user closes the app
            // while a video is playing, this is what stops audio output
            // and releases the surface.
            StopAndDisposePlayer();
            try { _vlc.Dispose(); }
            catch (Exception ex) { Trace.TraceError($"ViewerViewModel.Dispose VLC: {ex.Message}"); }
            StopSlideshow();
            ClearWebpAnimation();
            ClearViewerCachedImages();
            // Clear the pinned error hint so the singleton doesn't
            // outlive its window with a stale message. The InfoBar
            // binding collapses as a side effect of ErrorMessage
            // becoming null.
            ErrorMessage = null;

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;

            _preloadCts?.Cancel();
            _preloadCts?.Dispose();
            _preloadCts = null;

            _fullResCts?.Cancel();
            _fullResCts?.Dispose();
            _fullResCts = null;

            // Unsubscribe event handlers to break the reference cycle and let
            // the singleton be collected if the DI container is ever disposed.
            Items.CollectionChanged -= OnItemsCollectionChanged;
            _galleryViewModel.PropertyChanged -= OnGalleryPropertyChanged;
        }
        _disposed = true;
    }
}
