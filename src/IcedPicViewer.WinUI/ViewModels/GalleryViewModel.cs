// Copyright (c) IcedPicViewer. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IcedPicViewer.Core.Layout;
using IcedPicViewer.Core.Media;
using IcedPicViewer.Core.Text;
using IcedPicViewer.Models;
using IcedPicViewer.Services.Implementations;
using IcedPicViewer.Services.Interfaces;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace IcedPicViewer.ViewModels;

public partial class GalleryViewModel : ObservableObject, IDisposable
{
    private readonly IDirectoryScanner _scanner;
    private readonly IMediaLoader _imageLoader;
    private readonly IVideoMetadataService _videoMetadataService;
    private readonly IFolderPickerService _folderPicker;
    private readonly IFilePickerService _filePicker;
    private readonly IFileSavePickerService _savePicker;
    private readonly IDialogService _dialogService;
    private readonly ISettingsService _settingsService;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    // P1: one Trace line per completed scan so scan cost can be attributed
    // without a profiler (see ScanStats). Progress<T> marshals back to the
    // captured (UI) context; the report fires once at scan end.
    private static readonly IProgress<ScanStats> ScanStatsReporter = new Progress<ScanStats>(stats =>
        Trace.TraceInformation(
            $"scan stats: dirs={stats.DirectoryCount} files={stats.FileCount} " +
            $"archives={stats.ArchiveCount} media={stats.MediaCount} " +
            $"total={stats.ElapsedMs}ms enum={stats.EnumerateMs}ms archive={stats.ArchiveMs}ms"));

    private CancellationTokenSource? _loadCts;
    private IDisposable? _fileWatcher;
    private bool _disposed;

    // Master list of every source discovered for the current folder, in scan
    // order. The visible gallery is a filtered / searched / sorted VIEW derived
    // from this (see RebuildViewAsync). Guarded by _remainingLock because the
    // scanner's worker and the UI thread both touch it.
    private readonly List<MediaRef> _allSources = new();

    // O(1) id set mirroring _allSources (dedupe on watcher adds).
    private readonly HashSet<string> _allSourceIds = new(StringComparer.Ordinal);

    // (size, mtime) per media id, so sorting by Date/Size over the whole set
    // does not re-stat every file on every rebuild. Populated at page load and
    // by EnsureMetadataAsync; cleared when the folder changes.
    private readonly ConcurrentDictionary<string, (long Size, DateTime Mtime)> _metadataCache =
        new(StringComparer.Ordinal);

    // Bumped on every view rebuild. In-flight page loads capture it and discard
    // their batch if it changed, so items from a superseded filter/sort can't
    // leak into the new collection.
    private int _viewGeneration;

    // Debounces query changes (typing in the search box fires per keystroke).
    private CancellationTokenSource? _queryDebounceCts;

    // Set while OpenFileAsync mutates Filter/SearchText before it explicitly
    // reloads, so those setters don't schedule their own rebuilds.
    private bool _suppressRebuild;

    // Re-entry guard for the scan-time, fire-and-forget page fill. The
    // IngestScanBatch callback fires roughly every 50 ms during a scan and
    // each call would otherwise start a new LoadNextPageAsync — that path
    // never sets IsLoadingMore (that flag is owned by LoadMoreAsync), so
    // without this guard a whole-drive scan would end up with N concurrent
    // LoadNextPageAsync tasks, each creating items and kicking off thumbnail
    // handoffs / WinRT STA marshals back to the UI thread, which would freeze
    // the dispatcher. The result is a "window stops updating" symptom even
    // though the process is still alive.
    //
    // We deliberately use a private flag instead of IsLoadingMore because
    // the latter is what the "Load More" button observes — the button must
    // stay enabled when the scan is auto-filling pages in the background.
    // The flag is only ever mutated on the UI thread (IngestScanBatch runs
    // there; DrainPageFillAsync's finally runs there too), so a plain bool
    // is sufficient — no Interlocked needed.
    private bool _pageFillInFlight;

    // Limit concurrent thumbnail loads
    private const int ThumbConcurrency = 6;

    private readonly SemaphoreSlim _thumbnailLoadSemaphore = new(initialCount: ThumbConcurrency, maxCount: ThumbConcurrency);

    // ── 后台缩略图生成（backfill）─────────────────────────────────────────
    // Once the scan has settled, thumbnails for the items the user has NOT
    // reached yet are generated in the background, so scrolling / Load More /
    // viewer navigation later are served from the disk cache instead of
    // decoding (and, for videos, FFmpeg-opening) on the spot.
    //
    // It shares _thumbnailLoadSemaphore but takes at most BackfillConcurrency
    // slots, so a live thumbnail request always finds at least
    // ThumbConcurrency - BackfillConcurrency free: the user is never queued
    // behind the backfill. It is also deliberately gentle — this runs while the
    // user browses a possibly slow drive.
    /// <summary>
    /// How many thumbnails the backfill generates at once. Low on purpose: it
    /// shares the 6-way thumbnail semaphore with the visible pipeline, so the user
    /// always keeps at least 4 slots, and a slow drive is not asked for more
    /// parallel reads than it can serve.
    /// </summary>
    private const int BackfillConcurrency = 2;

    /// <summary>Minimum gap between status-bar progress updates.</summary>
    private const int BackfillReportIntervalMs = 150;

    private CancellationTokenSource? _backfillCts;

    // Two independent holders pause the backfill; the pass waits rather than
    // being cancelled, so progress survives either hold:
    //  - playback: the backfill walks other files, and on a spinning disk that
    //    competes with the player's own reads;
    //  - the viewer page being open: its own decode work owns the drive while
    //    the user flips images, and the backfill would otherwise compete for
    //    CPU and disk exactly when the user is watching a load.
    private volatile bool _backfillPausedByPlayback;
    private volatile bool _backfillPausedByViewer;

    private bool IsBackfillPaused => _backfillPausedByPlayback || _backfillPausedByViewer;

    /// <summary>Generation of the running backfill; stale workers must not touch the progress properties.</summary>
    private int _backfillRunId;

    /// <summary>
    /// True once the scanner for the current folder has finished. The backfill is
    /// held until then (the scan gets the drive), but does NOT wait for the first
    /// page to settle — generation runs alongside the visible fill.
    /// </summary>
    private bool _scanFinished;

    private long _backfillLastReportTick;

    /// <summary>Thumbnails generated by the backfill so far. 0 with a 0 total = not running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackfilling))]
    [NotifyPropertyChangedFor(nameof(BackfillVisibility))]
    [NotifyPropertyChangedFor(nameof(BackfillPercent))]
    public partial int BackfillDone { get; set; }

    /// <summary>How many thumbnails the current backfill pass will generate (0 = not running).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackfilling))]
    [NotifyPropertyChangedFor(nameof(BackfillVisibility))]
    [NotifyPropertyChangedFor(nameof(BackfillPercent))]
    public partial int BackfillTotal { get; set; }

    public bool IsBackfilling => BackfillTotal > 0;

    public Visibility BackfillVisibility => IsBackfilling ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Progress bar value for the backfill (0-100).</summary>
    public double BackfillPercent => BackfillTotal <= 0
        ? 0
        : Math.Clamp(BackfillDone * 100.0 / BackfillTotal, 0, 100);

    // For incremental loading while keeping masonry visual.
    // Both LoadNextPageAsync (worker thread) and OnFileChanged (dispatcher thread) read/write
    // this list, so guard it with _remainingLock to avoid race conditions.
    private readonly object _remainingLock = new();
    private List<MediaRef> _remainingSources = new();
    // Page size for user-triggered Load More (button click OR auto-load
    // when scrolling near the bottom). Each media is added to Items
    // individually, so PageSize items ≈ PageSize MasonryPanel layout
    // passes — at 200 that's ~75 ms on a typical machine, well under
    // the user's "feels sluggish" threshold. Going to 300 would push
    // that toward 150 ms and make aggressive scrolling visibly stutter;
    // 200 is the sweet spot for "fewer Load More clicks" without
    // paying a perceptible per-click cost. ScanPageSize stays at 30
    // because the scan-time drain is the steady-state path that
    // happens automatically while the scanner is running — see
    // DrainPageFillAsync.
    private const int PageSize = 200;

    // The scanner yields sources one at a time on a worker thread. We
    // batch up to ScanBatchSize items before dispatching to the UI thread
    // (size cap) OR flush every ~50 ms (time cap) — see RunScanAndBatchAsync
    // for why both triggers are needed.
    private const int ScanBatchSize = 100;

    /// <summary>Time-based batch flush (ms) from first media in the batch.</summary>
    private const int ScanBatchMs = 50;

    // Page size used while the scan-time page fill is feeding the gallery.
    // Deliberately small so a single LoadNextPageAsync only adds 30 items
    // to the ItemsControl (≈30 layout passes on the non-virtualising
    // MasonryPanel) instead of the full 150 that a manual "Load More"
    // uses — the trade-off is "feel responsive" vs "load big chunks on
    // demand". The page fill is driven directly by IngestScanBatch (no
    // timer), so a steady stream of small pages appears as continuous
    // growth instead of a multi-second freeze.
    private const int ScanPageSize = 30;

    // O(1) media-id → item lookup. Mirrors the Items collection; maintained
    // via the CollectionChanged handler in the constructor. Keys are
    // MediaRef.ToString(), which is case-sensitive for archive entries
    // (archive keys preserve the original case) and case-insensitive-friendly
    // for loose files (Windows paths are case-insensitive, but the conflict
    // would only occur if two files differ only in case, which FileSystem
    // itself disallows on Windows). Value is MediaItem (base) because the
    // collection also holds VideoItem — a single media id maps to one
    // concrete subtype, but the lookup is per-id, not per-type.
    private readonly Dictionary<string, MediaItem> _imageIndex = new(StringComparer.Ordinal);

    // Media ids currently materialised in Items. Read by the backfill worker
    // (thread-safe) so it skips any item the visible pipeline already owns —
    // no duplicate decode of the same source in both pipelines.
    private readonly ConcurrentDictionary<string, byte> _loadedItemIds = new(StringComparer.Ordinal);

    // Visible thumbnail demand: >0 while any visible/loaded item is waiting
    // for or using the thumbnail semaphore. Backfill yields while this is
    // non-zero so the user's visible cards never queue behind background work.
    private int _visibleThumbnailDemand;

    // FileSystemWatcher batching. Watcher callbacks run on a pool thread and
    // only append to _pendingFileChanges; a single debounced dispatcher timer
    // drains the burst on the UI thread, collapsing duplicate Modified events
    // and batching deletions instead of one dispatcher work item per event.
    private const int FileChangeDebounceMs = 150;
    private const int ModifiedSettleMs = 350;
    private readonly object _fileChangeLock = new();
    private readonly List<FileChangeInfo> _pendingFileChanges = new();
    private bool _fileChangeDrainScheduled;
    private DispatcherQueueTimer? _fileChangeTimer;
    private DispatcherQueueTimer? _modifiedDebounceTimer;
    private readonly HashSet<string> _pendingModifiedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _fileChangeGate = new(1, 1);
    private bool _watcherRescanScheduled;

    // Files that the scanner encountered but could not read (e.g. a corrupt
    // .zip with a valid extension). The scanner is fire-and-forget for
    // these — we surface the count + first-failure in the status bar so the
    // user can identify which file is the problem.
    private readonly List<ScanError> _scanErrors = new();
    private readonly IProgress<ScanError> _scanErrorProgress;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial LoadingState LoadingState { get; set; }

    // UI-friendly derivatives of LoadingState. We expose these as plain
    // computed properties (not separate [ObservableProperty] fields) so the
    // media of truth is the enum and we never have to keep two booleans in
    // sync. IsScanning powers the scan progress ring in the status bar; it
    // is true while LoadDirectoryAsync is enumerating the filesystem and
    // false once the first page starts loading. The IsScanning change
    // notification is raised from OnLoadingStateChanged below.
    public bool IsScanning => LoadingState == LoadingState.Scanning;
    public Visibility IsScanningVisibility => IsScanning ? Visibility.Visible : Visibility.Collapsed;

    // Total media sources discovered for this folder session (absolute).
    // Single writer during scan: IngestScanBatch sets DiscoveredCount = discovered.
    // Watcher add/remove adjusts after scan. Do not also
    // assign from scanner Progress — that double-counted with ingest.
    [ObservableProperty]
    public partial int DiscoveredCount { get; set; }

    // Path the scanner is currently working on. Reported by the scanner
    // before entering each directory (or before enumerating each archive),
    // throttled in the VM to ~10 Hz so the status bar text does not flicker
    // wildly on a whole-drive scan where the queue churns through hundreds
    // of folders per second.
    [ObservableProperty]
    public partial string CurrentScanningPath { get; set; } = "";

    partial void OnLoadingStateChanged(LoadingState value)
    {
        OnPropertyChanged(nameof(IsScanning));
        OnPropertyChanged(nameof(IsScanningVisibility));
        NotifyEmptyState();
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = GalleryStatusFormatter.IdleDefault;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial string? FolderPath { get; set; }

    // ── 筛选 / 排序 / 查找 ──────────────────────────────────────────────
    // Applied over the WHOLE discovered set (not just the loaded page); a
    // change rebuilds the view and refills from the first page.

    [ObservableProperty]
    public partial MediaFilter Filter { get; set; } = MediaFilter.All;

    [ObservableProperty]
    public partial MediaSortKey SortKey { get; set; } = MediaSortKey.Name;

    [ObservableProperty]
    public partial bool SortDescending { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    partial void OnFilterChanged(MediaFilter value)
    {
        OnPropertyChanged(nameof(FilterIndex));
        OnPropertyChanged(nameof(IsQueryActive));
        NotifyEmptyState();
        PersistGalleryQuerySettings();
        ScheduleViewRebuild();
    }

    partial void OnSortKeyChanged(MediaSortKey value)
    {
        OnPropertyChanged(nameof(SortIndex));
        PersistGalleryQuerySettings();
        ScheduleViewRebuild();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionLabel));
        PersistGalleryQuerySettings();
        ScheduleViewRebuild();
    }

    /// <summary>Writes the gallery filter/sort toggles through to settings.json.</summary>
    private void PersistGalleryQuerySettings()
    {
        var settings = _settingsService.Current;
        settings.GalleryFilter = (int)Filter;
        settings.GallerySortKey = (int)SortKey;
        settings.GallerySortDescending = SortDescending;
        _settingsService.ScheduleSave();
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsQueryActive));
        NotifyEmptyState();
        ScheduleViewRebuild();
    }

    // WinUI selector/combo controls have no enum-friendly binding, so the
    // view bridges through these int index properties (the filter
    // SelectorBar via code-behind, the sort ComboBox via x:Bind). Setting
    // them routes back through the enum properties.
    public int FilterIndex
    {
        get => (int)Filter;
        set { if (value >= 0) Filter = (MediaFilter)value; }
    }

    public int SortIndex
    {
        get => (int)SortKey;
        set { if (value >= 0) SortKey = (MediaSortKey)value; }
    }

    public bool IsQueryActive => Filter != MediaFilter.All || !string.IsNullOrWhiteSpace(SearchText);

    public string SortDirectionLabel => SortDescending ? UiCopy.SortDescending : UiCopy.SortAscending;

    // ── Empty state (gallery center panel) ─────────────────────────────
    // Buttons only (no title / hint text — the button labels explain
    // themselves). Shown while the grid has nothing to display: no folder
    // yet, an empty folder, or a filter / search that matches nothing.

    public Visibility EmptyStateVisibility =>
        Items.Count == 0 && !IsScanning ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyStateOpenFolderVisibility =>
        IsQueryActive ? Visibility.Collapsed : Visibility.Visible;

    public Visibility EmptyStateClearVisibility =>
        IsQueryActive ? Visibility.Visible : Visibility.Collapsed;

    [RelayCommand]
    private void ClearFilters()
    {
        Filter = MediaFilter.All;
        SearchText = "";
    }

    private void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(EmptyStateOpenFolderVisibility));
        OnPropertyChanged(nameof(EmptyStateClearVisibility));
    }


    [ObservableProperty]
    public partial int LastViewedIndex { get; set; } = -1;

    [ObservableProperty]
    public partial double LastViewedYOffset { get; set; } = 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackfilling))]
    public partial bool CanLoadMore { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    /// <summary>
    /// Interval the viewer's slideshow waits between auto-advances,
    /// in seconds. Stored as <c>double</c> so the gallery's
    /// (future) slider and the viewer's slider share the same
    /// type. Mirrored to <c>ViewerViewModel.SlideshowInterval</c> at
    /// gallery's Slideshow-button click time — the viewer's own
    /// slider writes directly to the ViewerViewModel.
    ///
    /// <para>
    /// Persisted: the setter writes through to
    /// <see cref="ISettingsService"/> so the next launch starts at
    /// the same cadence. The user controls the value via the
    /// viewer's slider (which writes to <c>ViewerViewModel.SlideshowInterval</c>,
    /// a different property that mirrors back here through the
    /// gallery's Slideshow-button click handler).
    /// </para>
    /// </summary>
    public double SlideshowInterval
    {
        get => _slideshowInterval;
        set
        {
            if (_slideshowInterval == value) return;
            _slideshowInterval = value;
            // Persist. Same write-back pattern as ViewerViewModel's
            // preference setters — see OnIsSlideshowLoopingChanged there.
            _settingsService.Current.SlideshowInterval = value;
            _settingsService.ScheduleSave();
        }
    }
    private double _slideshowInterval = 5.0;

    public ObservableCollection<MediaItem> Items { get; } = new();

    public GalleryViewModel(
        IDirectoryScanner scanner,
        IMediaLoader imageLoader,
        IVideoMetadataService videoMetadataService,
        IFolderPickerService folderPicker,
        IFilePickerService filePicker,
        IFileSavePickerService savePicker,
        IDialogService dialogService,
        ISettingsService settingsService)
    {
        _scanner = scanner;
        _imageLoader = imageLoader;
        _videoMetadataService = videoMetadataService;
        _folderPicker = folderPicker;
        _filePicker = filePicker;
        _savePicker = savePicker;
        _dialogService = dialogService;
        _settingsService = settingsService;

        // Hydrate the persisted slideshow interval. The setter is
        // not used here because the backing field is private and the
        // setter would re-trigger ScheduleSave for the value we just
        // read — assignment to the field is enough.
        _slideshowInterval = _settingsService.Current.SlideshowInterval;

        // Hydrate persisted gallery toggles. Validate the enum-backed ints so a
        // hand-edited settings.json cannot select an invalid combo index.
        _suppressRebuild = true;
        var savedFilter = _settingsService.Current.GalleryFilter;
        if (savedFilter is >= 0 and <= 2) Filter = (MediaFilter)savedFilter;
        var savedSort = _settingsService.Current.GallerySortKey;
        if (savedSort is >= 0 and <= 3) SortKey = (MediaSortKey)savedSort;
        SortDescending = _settingsService.Current.GallerySortDescending;
        _suppressRebuild = false;

        // Progress<T> captures the sync context of the thread that created
        // it (the UI thread here), so the callback is auto-dispatched back
        // to the UI thread — safe to mutate StatusText / _scanErrors
        // without explicit marshalling.
        _scanErrorProgress = new Progress<ScanError>(err => _scanErrors.Add(err));

        // Keep the media-id → item index in sync with the observable collection.
        // Avoids O(n) FirstOrDefault scans in OnFileChanged when collections grow.
        Items.CollectionChanged += OnItemsCollectionChanged;
    }

    private void OnItemsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            _imageIndex.Clear();
            _loadedItemIds.Clear();
        }

        if (e.OldItems != null)
        {
            foreach (MediaItem item in e.OldItems)
            {
                _imageIndex.Remove(item.Id);
                _loadedItemIds.TryRemove(item.Id, out _);
            }
        }

        if (e.NewItems != null)
        {
            foreach (MediaItem item in e.NewItems)
            {
                _imageIndex[item.Id] = item;
                _loadedItemIds[item.Id] = 0;
            }
        }

        NotifyEmptyState();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _fileWatcher?.Dispose();
                ResetFileChangeState();
                _loadCts?.Cancel();
                _loadCts?.Dispose();
                StopBackfill();
                _queryDebounceCts?.Cancel();
                _queryDebounceCts?.Dispose();
                _thumbnailLoadSemaphore.Dispose();
                _fileChangeGate.Dispose();
                Items.CollectionChanged -= OnItemsCollectionChanged;
            }
            _disposed = true;
        }
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        var folderPath = await _folderPicker.PickFolderAsync("Select Image Folder");
        if (!string.IsNullOrEmpty(folderPath))
        {
            await LoadDirectoryAsync(folderPath);
            RecordRecentFolder(folderPath);
        }
    }

    /// <summary>
    /// Opens a folder without going through the picker. Used by the shell
    /// jump list: clicking a recent-folder item launches the app with the
    /// folder path as its activation argument. Non-existent paths are
    /// ignored (the stale item simply does nothing).
    /// </summary>
    public async Task OpenFolderByPathAsync(string folderPath)
    {
        if (!Directory.Exists(folderPath)) return;
        await LoadDirectoryAsync(folderPath);
        RecordRecentFolder(folderPath);
    }

    private const int MaxRecentFolders = 5;

    /// <summary>
    /// Prepend the folder to the persisted recents (dedup, cap) and mirror
    /// the list into the shell jump list. Failures are non-fatal — the
    /// jump list must never affect folder opening.
    /// </summary>
    private void RecordRecentFolder(string folderPath)
    {
        try
        {
            var recents = _settingsService.Current.RecentFolders;
            recents.RemoveAll(p => string.Equals(p, folderPath, StringComparison.OrdinalIgnoreCase));
            recents.Insert(0, folderPath);
            if (recents.Count > MaxRecentFolders)
            {
                recents.RemoveRange(MaxRecentFolders, recents.Count - MaxRecentFolders);
            }
            _settingsService.ScheduleSave();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"RecordRecentFolder error: {ex.Message}");
        }
    }

    /// <summary>Clears the current folder (items, watcher, cts) and returns to idle.</summary>
    [RelayCommand]
    private void CloseFolder()
    {
        var old = Interlocked.Exchange(ref _loadCts, null);
        old?.Cancel();
        old?.Dispose();

        _fileWatcher?.Dispose();
        _fileWatcher = null;
        ResetFileChangeState();

        StopBackfill();

        _queryDebounceCts?.Cancel();

        FolderPath = null;
        Items.Clear();
        lock (_remainingLock)
        {
            _allSources.Clear();
            _allSourceIds.Clear();
            _remainingSources.Clear();
            CanLoadMore = false;
        }
        _metadataCache.Clear();
        Interlocked.Increment(ref _viewGeneration);
        DiscoveredCount = 0;
        IsLoadingMore = false;
        _scanErrors.Clear();
        CurrentScanningPath = "";
        LastViewedIndex = -1;
        LastViewedYOffset = 0;
        LoadingState = LoadingState.Idle;
        StatusText = GalleryStatusFormatter.IdleDefault;
        _scanFinished = false;
        ThumbnailTimings.LogSummaryAndReset();
    }

    /// <summary>
    /// Picks a single file, opens its containing folder, and returns the item
    /// so the view can jump straight into the viewer. Null on cancel.
    /// </summary>
    public async Task<MediaItem?> OpenFileAsync()
    {
        var extensions = _imageLoader.SupportedMedia
            .Select(m => m.Extension)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var path = await _filePicker.PickFileAsync(UiCopy.OpenFile, extensions);
        if (string.IsNullOrEmpty(path)) return null;
        return await OpenFileByPathAsync(path);
    }

    /// <summary>
    /// Opens one file without the picker: loads its containing folder and
    /// returns the item so the view can enter the viewer. Shared by the
    /// picker flow and window drag-and-drop.
    /// </summary>
    public async Task<MediaItem?> OpenFileByPathAsync(string path)
    {
        if (!File.Exists(path)) return null;

        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return null;

        // Make sure the target is visible regardless of the active query.
        _suppressRebuild = true;
        Filter = MediaFilter.All;
        SearchText = "";
        _suppressRebuild = false;

        await LoadDirectoryAsync(dir);
        RecordRecentFolder(dir);
        return await LocateAndMaterializeAsync(path);
    }

    /// <summary>True when the path carries a supported image / video extension (drag-and-drop filter).</summary>
    public bool IsSupportedFile(string path) => _imageLoader.IsSupportedFormat(path);

    private async Task<MediaItem?> LocateAndMaterializeAsync(string path)
    {
        var token = _loadCts?.Token ?? CancellationToken.None;
        var id = MediaRef.FromFile(path, _imageLoader.GetKindForFile(path)).ToString();
        if (_imageIndex.TryGetValue(id, out var alreadyLoaded)) return alreadyLoaded;

        // The target can sit far down the sorted view. Materialising every
        // preceding page would decode the whole folder's thumbnails and hang
        // the UI, so SEEK: recompute the view, jump the pending queue to the
        // page that contains the target, and materialise only that page.
        var view = await BuildViewAsync(token);
        if (token.IsCancellationRequested) return null;

        var index = view.FindIndex(m => string.Equals(m.ToString(), id, StringComparison.Ordinal));
        if (index < 0) return null; // not in the current view at all

        var pageStart = index / PageSize * PageSize;
        await RunOnUiAsync(() =>
        {
            lock (_remainingLock)
            {
                _remainingSources = view.Skip(pageStart).ToList();
                CanLoadMore = _remainingSources.Count > 0;
            }
            Items.Clear();
        });

        if (token.IsCancellationRequested) return null;
        await LoadNextPageAsync(token);
        return _imageIndex.TryGetValue(id, out var item) ? item : null;
    }

    public bool RemoveItem(MediaItem item)
    {
        var wasLoaded = false;
        var index = Items.IndexOf(item);
        if (index >= 0)
        {
            Items.RemoveAt(index);
            wasLoaded = true;
        }

        lock (_remainingLock)
        {
            _allSourceIds.Remove(item.Id);
            _allSources.RemoveAll(s => s.ToString() == item.Id);
            _remainingSources.RemoveAll(s => s.ToString() == item.Id);
            DiscoveredCount = _allSources.Count;
            CanLoadMore = _remainingSources.Count > 0;
        }
        _metadataCache.TryRemove(item.Id, out _);

        if (wasLoaded)
        {
            UpdateStatus();
        }
        return wasLoaded;
    }

    public async Task DeleteItemAsync(MediaItem item)
    {
        // Refuse to delete entries that live inside an archive: doing so would
        // require rewriting the entire archive, and we do not implement that.
        // Surface a real dialog rather than a silent status-bar message so the
        // user understands why the click had no effect.
        if (item.Media.IsInArchive)
        {
            await _dialogService.ShowInfoAsync(
                UiCopy.CannotDeleteTitle,
                UiCopy.ArchiveDeleteMessage(item.Name, Path.GetFileName(item.Media.Path)),
                closeButtonText: UiCopy.Ok);
            return;
        }

        var filePath = item.Media.Path;
        if (!File.Exists(filePath)) return;

        bool useRecycleBin;
        try
        {
            useRecycleBin = DriveInfo.GetDrives()
                .FirstOrDefault(d => d.Name == Path.GetPathRoot(filePath))?.DriveType != DriveType.Network;
        }
        catch
        {
            useRecycleBin = true;
        }

        if (!useRecycleBin)
        {
            var confirmed = await _dialogService.ShowConfirmAsync(
                UiCopy.ConfirmDeleteTitle,
                UiCopy.PermanentDeleteConfirm(item.Name),
                primaryButtonText: UiCopy.Delete,
                closeButtonText: UiCopy.Cancel,
                defaultIsPrimary: false);
            if (!confirmed) return;
        }

        try
        {
            if (useRecycleBin)
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    filePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            else
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"DeleteItemAsync error: {ex}");
            StatusText = GalleryStatusFormatter.FormatDeleteFailed(ex.Message);
            return;
        }

        RemoveItem(item);
    }

    /// <summary>
    /// "另存为…": asks for a destination with the system save picker, then
    /// copies the original bytes there. Works for loose files and archive
    /// entries alike (the entry is extracted; the archive is never rewritten).
    /// </summary>
    public async Task SaveItemAsAsync(MediaItem item)
    {
        if (item is null) return;

        var media = item.Media;
        var destinationPath = await _savePicker.PickSavePathAsync(
            UiCopy.SaveAsTitle,
            item.Name,
            Path.GetDirectoryName(media.Path),
            Path.GetExtension(item.Name),
            UiCopy.Save);

        if (string.IsNullOrEmpty(destinationPath)) return;

        StatusText = GalleryStatusFormatter.FormatSaving(item.Name);
        try
        {
            await MediaSaver.SaveAsAsync(media, destinationPath);
            StatusText = GalleryStatusFormatter.FormatSaved(destinationPath);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"SaveItemAsAsync error: {ex}");
            StatusText = GalleryStatusFormatter.FormatSaveFailed(ex.Message);
            await _dialogService.ShowInfoAsync(
                UiCopy.SaveAsFailedTitle,
                UiCopy.SaveAsFailedMessage(item.Name, ex.Message),
                closeButtonText: UiCopy.Ok);
        }
    }

    public async Task LoadDirectoryAsync(string path, CancellationToken ct = default)
    {
        // Atomically swap in a fresh cts; cancel + dispose the previous one so
        // any in-flight LoadNextPageAsync / OnFileChanged lambdas will see the
        // cancellation and early-exit.
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _loadCts, newCts);
        oldCts?.Cancel();
        oldCts?.Dispose();

        FolderPath = path;

        // Drop the previous folder's watcher and any pending batched events
        // right away — otherwise old-watcher events could leak into the new
        // folder's session while the new scan is running.
        _fileWatcher?.Dispose();
        _fileWatcher = null;
        ResetFileChangeState();

        // Report the previous folder's thumbnail phase timings (if any) and start
        // a fresh window, so each folder's numbers are readable on their own.
        ThumbnailTimings.LogSummaryAndReset();

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, newCts.Token);
            var token = linkedCts.Token;

            LoadingState = LoadingState.Scanning;
            StatusText = GalleryStatusFormatter.FormatScanningStarted();
            // Any previous folder's backfill must stop now: the scanner wants the
            // drive, and its pending list belongs to the old folder.
            StopBackfill();
            _scanFinished = false;
            Items.Clear();
            lock (_remainingLock)
            {
                _allSources.Clear();
                _allSourceIds.Clear();
                _remainingSources.Clear();
            }
            DiscoveredCount = 0;
            CanLoadMore = false;
            _scanErrors.Clear();
            CurrentScanningPath = "";
            _metadataCache.Clear();
            Interlocked.Increment(ref _viewGeneration);

            // Throttled progress sinks for the scan. A whole-drive scan can
            // yield tens of thousands of sources in a few seconds and churn
            // through hundreds of folders per second; reporting every single
            // one of either would cause a property change (and a status bar
            // redraw) per file. Each lambda therefore coalesces by both
            // count/identity delta and wall clock — whichever trips first
            // wins. Closure variables are safe: Progress<T> dispatches to
            // the captured sync context (UI thread here), so the throttlers
            // always run single-threaded. Both call into the same
            // UpdateScanningStatusText() so the displayed text is always
            // self-consistent regardless of which progress media fired last.
            // DiscoveredCount is owned by IngestScanBatch (absolute assign), not
            // scanner Progress — Progress used to set DiscoveredCount = count while
            // ingest did += batch.Count and double-counted.

            long lastPathTick = 0;
            var throttledPathProgress = new Progress<string>(currentPath =>
            {
                var now = Environment.TickCount64;
                // Path changes can fire hundreds of times per second on a
                // whole-drive scan. ~10 Hz is enough to feel live without
                // the status bar text flickering on each directory.
                if (now - lastPathTick < 100)
                {
                    return;
                }
                lastPathTick = now;
                CurrentScanningPath = currentPath;
                UpdateScanningStatusText();
            });

            // The scan below runs on a worker thread and the page fill is
            // driven directly by IngestScanBatch — no timer is needed.
            // First image appears in the gallery within ~50 ms of being
            // discovered (the time-based flush in RunScanAndBatchAsync).

            // Run the scan on a worker thread so the UI thread can render
            // the first page as soon as the scanner yields PageSize sources.
            // The scanner runs to completion; while it runs, the page-fill
            // IngestScanBatch is feeding _remainingSources into the gallery.
            //
            // Implemented as a named async method rather than a Task.Run
            // lambda because C# does not allow `yield return` / `yield break`
            // inside an anonymous method (CS1621). The actual `break` out
            // of the await foreach is plain; only the original `yield break`
            // would need replacing.
            var scanTask = Task.Run(
                () => RunScanAndBatchAsync(
                    path,
                    _scanErrorProgress,
                    currentPathReporter: throttledPathProgress,
                    token: token),
                token);

            await scanTask;
            // From here on the scanner is done, so the background thumbnail pass
            // may start even though the first page is still settling: it uses at
            // most 2 of the 6 thumbnail slots, so the visible fill keeps 4.
            _scanFinished = true;

            if (token.IsCancellationRequested)
            {
                return;
            }

            // Scan is done. Wait for scan-time drain and any in-flight
            // Load More to settle before declaring Completed. We do NOT
            // require _remainingSources to be empty — hybrid mode
            // (边扫边灌到 200 张停) leaves the rest for the user to pull.
            // Poll 50 ms: snappy on small folders, cheap on large ones.
            while (_pageFillInFlight || IsLoadingMore)
            {
                if (token.IsCancellationRequested) break;
                await Task.Delay(50, token);
            }

            if (token.IsCancellationRequested) return;

            // The scan streamed items in discovery order. Re-apply the current
            // filter / search / sort over the now-complete set so the first
            // page reflects it (thumbnails reload from cache, so this is cheap).
            await RebuildViewAsync();
            // Let the post-rebuild first page settle so the gallery isn't
            // momentarily empty while the "completed" status is shown.
            while (_pageFillInFlight)
            {
                if (token.IsCancellationRequested) break;
                await Task.Delay(20, token);
            }
            if (token.IsCancellationRequested) return;

            StartWatching(path);
            LoadingState = LoadingState.Completed;
            UpdateStatus();
            // The rebuild above already started the background pass (it no longer
            // waits for the scan to settle); only start one if it did not, so the
            // progress does not restart from zero a second later.
            if (!IsBackfilling)
            {
                StartBackfill(token);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"LoadDirectoryAsync error: {ex}");
            LoadingState = LoadingState.Error;
            StatusText = GalleryStatusFormatter.FormatError(ex.Message);
        }
    }

    /// <summary>
    /// Background scan runner. Enumerates the scanner, buffering sources
    /// into batches of up to <see cref="ScanBatchSize"/> and dispatching
    /// each batch to the UI thread for ingestion. Two flush triggers keep
    /// latency low even on slow scans:
    ///   - size: <see cref="ScanBatchSize"/> sources accumulated (caps the
    ///     dispatcher queue depth on a whole-drive scan);
    ///   - time: 50 ms since the last flush (guarantees the very first
    ///     media is on screen within ~50 ms even if the scanner is slow).
    /// Without the time-based flush the user would only see the first
    /// image once the scanner had already discovered ~100 sources, which
    /// is fine on a fast SSD but unacceptable on a slow network share.
    /// </summary>
    private async Task RunScanAndBatchAsync(
        string path,
        IProgress<ScanError> errorReporter,
        IProgress<string>? currentPathReporter,
        CancellationToken token)
    {
        var batch = new List<MediaRef>(ScanBatchSize);
        // Anchor of "the first media in the current batch was just added
        // at this tick". We reset it to 0 (== "no batch") when the batch
        // is empty so the next media starts a fresh 50 ms window. The
        // size cap is unchanged — 100 sources in a single dispatcher
        // post — but the time cap is measured from the *first* media in
        // the batch, not from scan start, so a slow scanner that yields
        // one media per 5 s still flushes within 50 ms of each yield.
        long batchStartTick = 0;
        var discovered = 0;
        await foreach (var media in _scanner.ScanAsync(
            path,
            recursive: true,
            extensions: _imageLoader.SupportedMedia,
            errorReporter: errorReporter,
            discoveredReporter: null,
            currentPathReporter: currentPathReporter,
            ct: token,
            statsReporter: ScanStatsReporter))
        {
            if (token.IsCancellationRequested) break;
            if (batch.Count == 0) batchStartTick = Environment.TickCount64;
            batch.Add(media);
            discovered++;
            var now = Environment.TickCount64;
            if (batch.Count >= ScanBatchSize || now - batchStartTick >= ScanBatchMs)
            {
                FlushScanBatch(batch, discovered, token);
                batch = new List<MediaRef>(ScanBatchSize);
                batchStartTick = 0;
            }
        }
        if (batch.Count > 0)
        {
            FlushScanBatch(batch, discovered, token);
        }
    }

    /// <summary>
    /// Hands a batch of newly-discovered image sources to the UI thread for
    /// ingestion. Called from the background scan task — never on the UI
    /// thread directly — so the work item is marshalled through the
    /// captured DispatcherQueue. The batch is captured by value into the
    /// lambda, so the caller's local list can be reused for the next batch
    /// immediately after this call returns.
    /// </summary>
    private void FlushScanBatch(List<MediaRef> batch, int discovered, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || batch.Count == 0) return;
        var snapshot = batch.ToList();
        _dispatcher.TryEnqueue(() => IngestScanBatch(snapshot, discovered, ct));
    }

    /// <summary>
    /// UI thread: enqueue sources and set <see cref="DiscoveredCount"/> to the
    /// absolute scan total. Starts
    /// <see cref="DrainPageFillAsync"/> when under <see cref="PageSize"/>.
    /// </summary>
    private void IngestScanBatch(List<MediaRef> batch, int discovered, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        var filter = Filter;
        var search = SearchText;
        var matches = new List<MediaRef>(batch.Count);
        lock (_remainingLock)
        {
            foreach (var media in batch)
            {
                if (_allSourceIds.Add(media.ToString()))
                {
                    _allSources.Add(media);
                    if (MatchesQuery(media, filter, search)) matches.Add(media);
                }
            }
            DiscoveredCount = _allSources.Count;
            // Stream matching items in discovery order; the final ordering is
            // applied by RebuildViewAsync once the scan completes.
            _remainingSources.AddRange(matches);
        }

        UpdateScanningStatusText();
        StartPageFill(ct);
    }

    private static bool MatchesQuery(MediaRef media, MediaFilter filter, string? search)
        => MediaQuery.MatchesFilter(filter, media.Kind)
           && MediaQuery.MatchesSearch(MediaQuery.GetDisplayName(media), search);

    /// <summary>
    /// Starts the single-consumer page fill if the first page is not full and
    /// there is pending work. Safe to call repeatedly; the
    /// <see cref="_pageFillInFlight"/> guard makes it a no-op while a fill runs.
    /// </summary>
    private void StartPageFill(CancellationToken ct)
    {
        if (_pageFillInFlight || Items.Count >= PageSize) return;

        int remaining;
        lock (_remainingLock) remaining = _remainingSources.Count;
        if (remaining == 0) return;

        _pageFillInFlight = true;
        _ = DrainPageFillAsync(ct);
    }

    // ── 视图重建（筛选 / 排序 / 查找）────────────────────────────────────

    private void ScheduleViewRebuild()
    {
        if (_disposed || _suppressRebuild) return;

        _queryDebounceCts?.Cancel();
        _queryDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _queryDebounceCts = cts;
        _ = DebounceRebuildAsync(cts.Token);
    }

    private async Task DebounceRebuildAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (ct.IsCancellationRequested || _disposed) return;
        await RebuildViewAsync();
    }

    /// <summary>
    /// Rebuilds <see cref="Items"/> from the filtered / searched / sorted view
    /// of the whole discovered set and refills the first page. Thumbnails are
    /// served from cache, so the reload is cheap.
    /// </summary>
    private async Task RebuildViewAsync()
    {
        var token = _loadCts?.Token ?? CancellationToken.None;
        var generation = Interlocked.Increment(ref _viewGeneration);

        List<MediaRef> view;
        try
        {
            view = await BuildViewAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested || generation != Volatile.Read(ref _viewGeneration)) return;

        await RunOnUiAsync(() =>
        {
            if (generation != Volatile.Read(ref _viewGeneration)) return;
            lock (_remainingLock)
            {
                _remainingSources = view;
                CanLoadMore = view.Count > 0;
            }
            Items.Clear();
        });

        if (token.IsCancellationRequested) return;
        UpdateStatus();
        StartPageFill(token);
        // The view changed (filter/sort/search): recompute what is still pending
        // and backfill that instead.
        StartBackfill(token);
    }

    private async Task<List<MediaRef>> BuildViewAsync(CancellationToken ct)
    {
        List<MediaRef> all;
        lock (_remainingLock) all = _allSources.ToList();

        IEnumerable<MediaRef> query = all;
        var filter = Filter;
        if (filter != MediaFilter.All)
            query = query.Where(m => MediaQuery.MatchesFilter(filter, m.Kind));
        var search = SearchText;
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(m => MediaQuery.MatchesSearch(MediaQuery.GetDisplayName(m), search));

        var view = query.ToList();
        if (view.Count == 0) return view;

        var sortKey = SortKey;
        var descending = SortDescending;

        if (sortKey is MediaSortKey.Date or MediaSortKey.Size)
        {
            await EnsureMetadataAsync(view, ct);
            ct.ThrowIfCancellationRequested();
        }

        // Precompute the per-item sort keys once. The old comparators called
        // Path.GetFileName / Path.GetExtension / MediaRef.ToString() (and, for
        // Date/Size, a ConcurrentDictionary lookup) on every comparison — for
        // a 10k-item folder that is ~130k comparisons' worth of allocations and
        // hash lookups. One pass of metadata extraction keeps the sort itself
        // allocation-free.
        var entries = new SortEntry[view.Count];
        var cache = _metadataCache;
        var needMetadata = sortKey is MediaSortKey.Date or MediaSortKey.Size;
        for (var i = 0; i < view.Count; i++)
        {
            var media = view[i];
            var name = MediaQuery.GetDisplayName(media);
            var id = media.ToString();
            var size = 0L;
            var dateTicks = 0L;
            if (needMetadata && cache.TryGetValue(id, out var meta))
            {
                size = meta.Size;
                dateTicks = meta.Mtime.Ticks;
            }
            entries[i] = new SortEntry(media, name, Path.GetExtension(name), id, size, dateTicks);
        }

        Array.Sort(entries, (x, y) =>
        {
            int result;
            switch (sortKey)
            {
                case MediaSortKey.Extension:
                    result = NaturalStringComparer.OrdinalIgnoreCase.Compare(x.Extension, y.Extension);
                    if (result == 0)
                        result = CompareByName(x.Name, x.Id, y.Name, y.Id);
                    break;

                case MediaSortKey.Date:
                    result = x.DateTicks.CompareTo(y.DateTicks);
                    if (result == 0)
                        result = CompareByName(x.Name, x.Id, y.Name, y.Id);
                    break;

                case MediaSortKey.Size:
                    result = x.Size.CompareTo(y.Size);
                    if (result == 0)
                        result = CompareByName(x.Name, x.Id, y.Name, y.Id);
                    break;

                default:
                    result = CompareByName(x.Name, x.Id, y.Name, y.Id);
                    break;
            }
            return descending ? -result : result;
        });

        view.Clear();
        foreach (var entry in entries) view.Add(entry.Media);
        return view;

        static int CompareByName(string aName, string aId, string bName, string bId)
        {
            var byName = NaturalStringComparer.OrdinalIgnoreCase.Compare(aName, bName);
            return byName != 0 ? byName : string.CompareOrdinal(aId, bId);
        }
    }

    private readonly record struct SortEntry(
        MediaRef Media,
        string Name,
        string Extension,
        string Id,
        long Size,
        long DateTicks);

    /// <summary>Fills (size, mtime) for every media in the list into the cache.</summary>
    private async Task EnsureMetadataAsync(List<MediaRef> list, CancellationToken ct)
    {
        var missing = list.Where(m => !_metadataCache.ContainsKey(m.ToString())).ToList();
        if (missing.Count == 0) return;

        await Task.Run(() =>
        {
            Parallel.ForEach(
                missing,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                media =>
                {
                    var (size, mtime) = GetSourceMetadata(media);
                    _metadataCache[media.ToString()] = (size, mtime);
                });
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Single-consumer page-fill loop. Started by the first IngestScanBatch
    /// after a quiescent period; runs until the first page
    /// (<see cref="PageSize"/> items) is in the gallery, the queue is
    /// drained, or the load cts is cancelled. Each iteration awaits one
    /// <c>LoadNextPageAsync</c> — yielding up to <see cref="ScanPageSize"/>
    /// items into the gallery — then loops. The loop body is a single
    /// async sequence, so there is never more than one LoadNextPageAsync
    /// in flight even when IngestScanBatch fires every 50 ms.
    ///
    /// The page size is clamped to <c>PageSize - Items.Count</c> on each
    /// iteration so the loop never overshoots the first page: if the
    /// previous iteration left 120 items visible, the next take is at most
    /// 30 — exactly enough to hit 150. Without this clamp the gallery
    /// could land on 160 or 180 items on a fast scan.
    /// </summary>
    private async Task DrainPageFillAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int remaining;
                lock (_remainingLock)
                {
                    remaining = _remainingSources.Count;
                }
                if (remaining == 0) break;
                int target = PageSize - Items.Count;
                if (target <= 0) break;
                int pageSize = Math.Min(ScanPageSize, target);
                await LoadNextPageAsync(ct, pageSize);
            }
        }
        finally
        {
            // Always release the re-entry guard, even on cancellation or
            // exception. If the load cts was cancelled the next
            // LoadDirectoryAsync will replace it and set up a fresh drain
            // loop; if it was a transient fault, leaving the flag set would
            // permanently disable the auto-fill.
            _pageFillInFlight = false;
            // LoadNextPageAsync leaves the transient "加载中 n / m…" text
            // behind; restore the settled status once the fill loop ends.
            if (!ct.IsCancellationRequested) RefreshStatus();
        }
    }

    /// <summary>
    /// Loads more items from <c>_remainingSources</c>, up to <see cref="PageSize"/>.
    /// Links the caller's token with the current scan's CTS so that switching
    /// folders cancels in-flight Load More.
    ///
    /// <para>
    /// Called by scrolling near the bottom (GalleryView), by the viewer when it
    /// runs past the last loaded item, and by the background pass re-arming.
    /// There is no "Load More" button any more: scrolling covers it.
    /// </para>
    /// </summary>
    public async Task LoadMoreAsync(CancellationToken ct = default)
    {
        if (!CanLoadMore || IsLoadingMore) return;

        var loadCts = Volatile.Read(ref _loadCts);
        using var linkedCts = loadCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, loadCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);

        IsLoadingMore = true;
        try
        {
            await LoadNextPageAsync(linkedCts.Token);
            UpdateStatus();
            // Items the user pulled in are now generated on the visible path; if no
            // background pass is running (it finished, or never started), start one
            // so newly pending items are covered too.
            if (!IsBackfilling)
            {
                StartBackfill(linkedCts.Token);
            }
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefreshCommand))]
    public async Task RefreshAsync()
    {
        if (string.IsNullOrEmpty(FolderPath)) return;
        LastViewedYOffset = 0;
        await LoadDirectoryAsync(FolderPath);
    }

    private bool CanRefreshCommand() => !string.IsNullOrEmpty(FolderPath)
        && LoadingState != LoadingState.Scanning;

    // ── 后台缩略图生成 ──────────────────────────────────────────────────

    /// <summary>
    /// Starts (or restarts) the background backfill for the items the user has
    /// not reached yet. The pending list is snapshotted on the UI thread; the
    /// walk itself runs on the thread pool. Call on the UI thread.
    ///
    /// <para>
    /// No-op while the scanner is still running (the scan gets the drive to
    /// itself) and when there is nothing pending.
    /// </para>
    /// </summary>
    private void StartBackfill(CancellationToken ct)
    {
        StopBackfill();
        if (_disposed || !_scanFinished) return;

        List<MediaRef> pending;
        lock (_remainingLock) pending = _remainingSources.ToList();
        if (pending.Count == 0) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _backfillCts = cts;
        var runId = ++_backfillRunId;

        BackfillDone = 0;
        BackfillTotal = pending.Count;
        _backfillLastReportTick = Environment.TickCount64;
        RefreshStatus();

        _ = Task.Run(() => RunBackfillAsync(runId, pending, cts.Token), CancellationToken.None);
    }

    /// <summary>Cancels the backfill and hides its progress. Call on the UI thread.</summary>
    private void StopBackfill()
    {
        var old = _backfillCts;
        _backfillCts = null;
        old?.Cancel();
        old?.Dispose();

        _backfillRunId++;   // in-flight reports from the cancelled run are ignored
        if (BackfillTotal != 0 || BackfillDone != 0)
        {
            BackfillDone = 0;
            BackfillTotal = 0;
        }
    }

    /// <summary>
    /// Generates thumbnails for <paramref name="pending"/> with a fixed number of
    /// workers pulling from a shared index, then clears the progress. Cancellation
    /// (folder switch, rebuild, close) stops it promptly between items.
    /// </summary>
    private async Task RunBackfillAsync(int runId, List<MediaRef> pending, CancellationToken ct)
    {
        try
        {
            var next = 0;
            var completed = 0;
            var workers = new List<Task>(BackfillConcurrency);

            for (var i = 0; i < BackfillConcurrency; i++)
            {
                workers.Add(Task.Run(async () =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        // Held by playback or the open viewer page, or while
                        // the visible pipeline has cards waiting for their
                        // thumbnails: wait rather than cancel, so the pass
                        // keeps its place and its progress.
                        while ((IsBackfillPaused || Volatile.Read(ref _visibleThumbnailDemand) > 0)
                               && !ct.IsCancellationRequested)
                        {
                            await Task.Delay(100, ct).ConfigureAwait(false);
                        }

                        var index = Interlocked.Increment(ref next) - 1;
                        if (index >= pending.Count) break;
                        var media = pending[index];

                        // Already materialised by the visible pipeline: it
                        // owns the thumbnail now, skip without re-decoding.
                        if (_loadedItemIds.ContainsKey(media.ToString()))
                        {
                            ReportBackfillProgress(runId, Interlocked.Increment(ref completed), pending.Count);
                            continue;
                        }

                        await _thumbnailLoadSemaphore.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            await GenerateThumbnailAsync(media, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _thumbnailLoadSemaphore.Release();
                        }

                        ReportBackfillProgress(runId, Interlocked.Increment(ref completed), pending.Count);
                    }
                }, CancellationToken.None));
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            _dispatcher.TryEnqueue(() => FinishBackfill(runId));
        }
        catch (OperationCanceledException)
        {
            // Folder switched / view rebuilt / app closing: progress is already
            // cleared (or owned by the new run).
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"GalleryViewModel backfill failed: {ex}");
        }
    }

    /// <summary>
    /// Produces one thumbnail (which also persists it to the disk cache — the
    /// same loaders the visible pipeline uses, so a later request is a hit).
    /// A single unreadable file must not stop the pass.
    /// </summary>
    private async Task GenerateThumbnailAsync(MediaRef media, CancellationToken ct)
    {
        try
        {
            if (_loadedItemIds.ContainsKey(media.ToString())) return;

            if (media.Kind == MediaKind.Video)
            {
                await _videoMetadataService.ExtractVideoThumbnailAsync(media, GalleryMetrics.ThumbMaxEdge, ct);
            }
            else if (_imageLoader.IsSvg(media))
            {
                // SVG thumbnails are the platform vector source itself (no
                // SoftwareBitmap, no disk entry) and are created on the UI
                // path; the backfill worker cannot build SvgImageSource and
                // must not try the WIC decoder on it.
                return;
            }
            else
            {
                await _imageLoader.LoadThumbnailAsync(media, GalleryMetrics.ThumbMaxEdge, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"GalleryViewModel backfill skipped {media}: {ex.Message}");
        }
    }

    /// <summary>Throttled, generation-checked progress report (worker thread → UI thread).</summary>
    private void ReportBackfillProgress(int runId, int completed, int total)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _backfillLastReportTick);
        if (completed < total && now - last < BackfillReportIntervalMs) return;
        Interlocked.Exchange(ref _backfillLastReportTick, now);

        _dispatcher.TryEnqueue(() =>
        {
            if (runId != _backfillRunId) return;
            BackfillDone = completed;
            RefreshStatus();
        });
    }

    /// <summary>Backfill finished on its own: hide the progress line.</summary>
    private void FinishBackfill(int runId)
    {
        if (runId != _backfillRunId) return;
        BackfillDone = 0;
        BackfillTotal = 0;
        RefreshStatus();
    }

    /// <summary>
    /// Status refresh that respects the current phase. The backfill can now run
    /// while the first page is still settling (i.e. LoadingState is still
    /// Scanning), and it must not replace the live scanning line with the settled
    /// one — both carry the backfill segment, so either is correct for its phase.
    /// </summary>
    private void RefreshStatus()
    {
        if (LoadingState == LoadingState.Scanning) UpdateScanningStatusText();
        else UpdateStatus();
    }

    /// <summary>Video playback holds the backfill while it runs (it competes for the drive).</summary>
    public void HoldBackfillForPlayback(bool hold) => _backfillPausedByPlayback = hold;

    /// <summary>
    /// The viewer page holds the backfill for as long as it is open on screen:
    /// flipping images is exactly when the backfill's decode/encode work would
    /// compete with the load the user is waiting for. Both holds wait rather
    /// than cancel, so the pass keeps its place and resumes where it stopped.
    /// </summary>
    public void HoldBackfillForViewer(bool hold) => _backfillPausedByViewer = hold;

    private async Task LoadNextPageAsync(CancellationToken ct, int pageSize = -1)
    {
        if (pageSize < 0) pageSize = PageSize;

        // Capture the view generation so a batch started before a filter/sort
        // change is discarded rather than mixed into the rebuilt collection.
        var generation = Volatile.Read(ref _viewGeneration);

        List<MediaRef> batch;
        lock (_remainingLock)
        {
            if (_remainingSources.Count == 0)
            {
                CanLoadMore = false;
                return;
            }
            batch = _remainingSources.Take(pageSize).ToList();
            _remainingSources.RemoveRange(0, batch.Count);
            CanLoadMore = _remainingSources.Count > 0;
        }

        // FileInfo (or archive entry size) then add placeholders immediately.
        // Oriented W×H / duration arrive with the thumbnail — no extra
        // BitmapDecoder / FFmpeg open first. The metadata pass runs on a
        // worker thread: for loose files FileInfo stat is synchronous, and
        // doing 30–200 of them inline on the UI thread stalls the page fill
        // (very noticeable on slow/network drives).
        List<MediaItem> created;
        bool allKnown = true;
        foreach (var media in batch)
        {
            if (!media.HasCarriedMetadata && !_metadataCache.ContainsKey(media.ToString()))
            {
                allKnown = false;
                break;
            }
        }

        if (allKnown)
        {
            // Scanner already captured (size, mtime) for every source (or a
            // previous sort cached it): no filesystem stat is needed at all.
            created = new List<MediaItem>(batch.Count);
            foreach (var media in batch)
            {
                var id = media.ToString();
                if (!TryGetCarriedMetadata(media, out var meta) &&
                    !_metadataCache.TryGetValue(id, out meta))
                {
                    meta = GetSourceMetadata(media);
                }
                _metadataCache[id] = meta;
                created.Add(CreatePlaceholderItem(media, meta.Size, meta.ModifiedTime));
            }
        }
        else
        {
            try
            {
                created = await Task.Run(() =>
                {
                    var list = new List<MediaItem>(batch.Count);
                    foreach (var media in batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        var id = media.ToString();
                        if (!TryGetCarriedMetadata(media, out var meta) &&
                            !_metadataCache.TryGetValue(id, out meta))
                        {
                            meta = GetSourceMetadata(media);
                        }
                        _metadataCache[id] = meta;
                        list.Add(CreatePlaceholderItem(media, meta.Size, meta.ModifiedTime));
                    }
                    return list;
                }, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        if (ct.IsCancellationRequested) return;

        await RunOnUiAsync(() =>
        {
            if (generation != Volatile.Read(ref _viewGeneration)) return;
            foreach (var item in created)
            {
                if (ct.IsCancellationRequested) return;
                Items.Add(item);
                _ = LoadThumbnailAsync(item, ct);
            }
            StatusText = GalleryStatusFormatter.FormatLoadingMore(Items.Count, DiscoveredCount);
        });
    }

    private static MediaItem CreatePlaceholderItem(MediaRef media, long size, DateTime mtime)
    {
        if (media.Kind == MediaKind.Video)
        {
            return new VideoItem(
                media: media,
                fileSize: size,
                modifiedTime: mtime,
                originalWidth: 0,
                originalHeight: 0,
                duration: TimeSpan.Zero,
                hasAudio: false,
                codec: string.Empty);
        }

        return new ImageItem(
            media: media,
            fileSize: size,
            modifiedTime: mtime,
            originalWidth: 0,
            originalHeight: 0);
    }

    private Task RunOnUiAsync(Action action)
    {
        var tcs = new TaskCompletionSource();
        if (!_dispatcher.TryEnqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled();
        }
        return tcs.Task;
    }

    /// <summary>
    /// Returns the (uncompressed size, modification time) for the given
    /// media. For loose files this is just FileInfo. For archive entries
    /// the size comes from the archive's central directory; the modification
    /// time is the archive file's mtime (entry-level mtime is not reliably
    /// exposed by SharpCompress and is uninteresting for cache invalidation
    /// when the archive file itself is the media of truth).
    /// </summary>
    private static bool TryGetCarriedMetadata(MediaRef media, out (long Size, DateTime ModifiedTime) metadata)
    {
        if (media.HasCarriedMetadata)
        {
            var local = new DateTime(media.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime();
            metadata = (media.FileSize, local);
            return true;
        }
        metadata = default;
        return false;
    }

    private static (long Size, DateTime ModifiedTime) GetSourceMetadata(MediaRef media)
    {
        if (TryGetCarriedMetadata(media, out var carried))
        {
            return carried;
        }
        if (!media.IsInArchive)
        {
            var info = new FileInfo(media.Path);
            return (info.Exists ? info.Length : 0L,
                    info.Exists ? info.LastWriteTime : DateTime.MinValue);
        }

        try
        {
            var archiveInfo = new FileInfo(media.Path);
            var size = ArchiveHelper.GetEntryUncompressedSize(media.Path, media.ArchiveEntry!);
            return (size, archiveInfo.Exists ? archiveInfo.LastWriteTime : DateTime.MinValue);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"GetSourceMetadata archive error for {media}: {ex.Message}");
            return (0L, DateTime.MinValue);
        }
    }

    /// <summary>
    /// Async wrapper for the watcher paths (which run on the UI thread): the
    /// FileInfo/archive stat goes to a worker thread instead of blocking the
    /// dispatcher for every file in a bulk-copy burst.
    /// </summary>
    private static Task<(long Size, DateTime ModifiedTime)> GetSourceMetadataAsync(MediaRef media, CancellationToken ct)
        => Task.Run(() => GetSourceMetadata(media), ct);

    /// <summary>
    /// Status bar after settle / Load More / watcher mutations.
    /// Wording from shared <see cref="GalleryStatusFormatter"/>.
    /// </summary>
    private void UpdateStatus()
    {
        int remaining;
        lock (_remainingLock) remaining = _remainingSources.Count;
        var videos = Items.Count(i => i.IsVideo);
        var images = Items.Count - videos;
        var breakdown = GalleryStatusFormatter.FormatItemBreakdown(images, videos);
        string? firstName = null;
        string? firstReason = null;
        if (_scanErrors.Count > 0)
        {
            firstName = Path.GetFileName(_scanErrors[0].Path);
            firstReason = _scanErrors[0].Reason;
        }

        var queryLabel = GalleryStatusFormatter.FormatQueryLabel(Filter, SearchText);
        var status = GalleryStatusFormatter.FormatGallery(
            breakdown,
            DiscoveredCount,
            remaining,
            scanErrorCount: _scanErrors.Count,
            firstSkippedFileName: firstName,
            firstSkippedReason: firstReason,
            queryLabel: queryLabel,
            matchedCount: queryLabel is null ? null : Items.Count + remaining);

        // The backfill segment rides along with every status update, so the
        // progress stays visible while the gallery also reports its counts.
        StatusText = GalleryStatusFormatter.AppendBackfill(status, BackfillDone, BackfillTotal);
    }

    /// <summary>
    /// Status while scanner is running. Uses path form when
    /// <see cref="CurrentScanningPath"/> is available (WinUI-only live path UI).
    /// </summary>
    private void UpdateScanningStatusText()
    {
        var videos = Items.Count(i => i.IsVideo);
        var images = Items.Count - videos;
        var breakdown = GalleryStatusFormatter.FormatItemBreakdown(images, videos);
        string? firstName = null;
        string? firstReason = null;
        if (_scanErrors.Count > 0)
        {
            firstName = Path.GetFileName(_scanErrors[0].Path);
            firstReason = _scanErrors[0].Reason;
        }

        StatusText = GalleryStatusFormatter.AppendBackfill(
            GalleryStatusFormatter.FormatScanning(
                DiscoveredCount,
                breakdown,
                currentPath: string.IsNullOrEmpty(CurrentScanningPath) ? null : CurrentScanningPath,
                scanErrorCount: _scanErrors.Count,
                firstSkippedFileName: firstName,
                firstSkippedReason: firstReason,
                queryLabel: GalleryStatusFormatter.FormatQueryLabel(Filter, SearchText)),
            BackfillDone,
            BackfillTotal);
    }

    private void StartWatching(string path)
    {
        _fileWatcher?.Dispose();
        try
        {
            _fileWatcher = _scanner.Watch(path, recursive: true, OnFileChanged);
        }
        catch (Exception ex)
        {
            // Don't crash the app if the folder can't be watched (no permission,
            // network share dropped, etc.) — just surface the failure to the user
            // and keep the gallery working.
            _fileWatcher = null;
            Trace.TraceError($"StartWatching failed for {path}: {ex.Message}");
            StatusText = GalleryStatusFormatter.FormatWatchUnavailable(ex.Message);
        }
    }

    private void OnFileChanged(FileChangeInfo info)
    {
        if (DirectoryScanner.IsRecycleBin(info.Path)) return;

        // Modified events for unrelated files (documents, temp files, …) are
        // the most common watcher noise; only media and archive candidates
        // can affect the gallery.
        if (info.ChangeType == WatchChangeType.Modified
            && !_imageLoader.IsSupportedFormat(info.Path)
            && !ArchiveHelper.IsArchiveFileName(info.Path))
        {
            return;
        }

        // Watcher callbacks run on a pool thread and can arrive in large
        // bursts (bulk copy / delete). Only enqueue the event and schedule a
        // single debounced UI drain — one dispatcher work item per burst
        // instead of one per file event.
        bool schedule;
        lock (_fileChangeLock)
        {
            _pendingFileChanges.Add(info);
            schedule = !_fileChangeDrainScheduled;
            if (schedule) _fileChangeDrainScheduled = true;
        }

        if (!schedule) return;
        if (!_dispatcher.TryEnqueue(StartFileChangeTimer))
        {
            lock (_fileChangeLock) { _fileChangeDrainScheduled = false; }
            Trace.TraceWarning($"OnFileChanged dropped (dispatcher unavailable): {info.ChangeType} {info.Path}");
        }
    }

    private void StartFileChangeTimer()
    {
        if (_disposed) return;
        if (_fileChangeTimer is null)
        {
            var t = _dispatcher.CreateTimer();
            t.IsRepeating = false;
            t.Tick += OnFileChangeTimerTick;
            _fileChangeTimer = t;
        }
        _fileChangeTimer.Stop();
        _fileChangeTimer.Interval = TimeSpan.FromMilliseconds(FileChangeDebounceMs);
        _fileChangeTimer.Start();
    }

    private async void OnFileChangeTimerTick(DispatcherQueueTimer sender, object args)
    {
        List<FileChangeInfo> batch;
        lock (_fileChangeLock)
        {
            _fileChangeDrainScheduled = false;
            if (_pendingFileChanges.Count == 0) return;
            batch = new List<FileChangeInfo>(_pendingFileChanges);
            _pendingFileChanges.Clear();
        }

        var token = _loadCts?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested || _disposed) return;

        try
        {
            await _fileChangeGate.WaitAsync(token);
            try
            {
                await ProcessFileChangeBatchAsync(batch, token);
            }
            finally
            {
                _fileChangeGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"OnFileChangeTimerTick error: {ex.Message}");
        }
    }

    /// <summary>
    /// Processes one debounced watcher burst on the UI thread. Duplicate
    /// Modified events for the same path collapse to the last one, Modified
    /// events for files created in the same burst are skipped (the Created
    /// handler already loads their current state), and deletions are collected
    /// into one batch removal instead of O(n) work per deleted file.
    /// </summary>
    private async Task ProcessFileChangeBatchAsync(List<FileChangeInfo> batch, CancellationToken token)
    {
        var lastModifiedIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < batch.Count; i++)
        {
            if (batch[i].ChangeType == WatchChangeType.Modified)
                lastModifiedIndex[batch[i].Path] = i;
        }

        var createdPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modifiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingDeletedIds = new HashSet<string>(StringComparer.Ordinal);

        void FlushDeleted()
        {
            if (pendingDeletedIds.Count == 0) return;
            if (RemoveSourcesByIds(pendingDeletedIds)) UpdateStatus();
            pendingDeletedIds.Clear();
        }

        for (var i = 0; i < batch.Count && !token.IsCancellationRequested; i++)
        {
            var info = batch[i];
            try
            {
                switch (info.ChangeType)
                {
                    case WatchChangeType.Created:
                        FlushDeleted();
                        createdPaths.Add(info.Path);
                        modifiedPaths.Remove(info.Path);
                        await HandleCreatedAsync(info, token);
                        break;

                    case WatchChangeType.Deleted:
                        createdPaths.Remove(info.Path);
                        modifiedPaths.Remove(info.Path);
                        CollectDeletedIds(info, pendingDeletedIds);
                        break;

                    case WatchChangeType.Modified:
                        if (lastModifiedIndex[info.Path] != i) break;
                        if (createdPaths.Contains(info.Path)) break;
                        modifiedPaths.Add(info.Path);
                        break;

                    case WatchChangeType.Renamed:
                        FlushDeleted();
                        modifiedPaths.Remove(info.Path);
                        if (info.OldPath is not null) modifiedPaths.Remove(info.OldPath);
                        await HandleRenamedAsync(info, token);
                        break;

                    case WatchChangeType.Overflow:
                        // The watcher lost events while its buffer overlapped;
                        // rescan the current root to resync the whole gallery.
                        RequestWatcherRescan();
                        break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceError($"OnFileChanged error for {info.Path} ({info.ChangeType}): {ex.Message}");
            }
        }

        FlushDeleted();
        if (modifiedPaths.Count > 0) ScheduleModifiedSettle(modifiedPaths);
    }

    /// <summary>
    /// Modified events wait until writes settle (files being copied emit a
    /// long tail of Modified events; reloading the thumbnail on each one both
    /// burns CPU and decodes half-written files). Restartable debounce: any
    /// new Modified batch pushes the settle deadline out.
    /// </summary>
    private void ScheduleModifiedSettle(HashSet<string> paths)
    {
        foreach (var path in paths) _pendingModifiedPaths.Add(path);
        if (_modifiedDebounceTimer is null)
        {
            var t = _dispatcher.CreateTimer();
            t.IsRepeating = false;
            t.Tick += OnModifiedSettleTimerTick;
            _modifiedDebounceTimer = t;
        }
        _modifiedDebounceTimer.Stop();
        _modifiedDebounceTimer.Interval = TimeSpan.FromMilliseconds(ModifiedSettleMs);
        _modifiedDebounceTimer.Start();
    }

    private async void OnModifiedSettleTimerTick(DispatcherQueueTimer sender, object args)
    {
        _modifiedDebounceTimer?.Stop();
        if (_pendingModifiedPaths.Count == 0) return;
        var paths = new List<string>(_pendingModifiedPaths);
        _pendingModifiedPaths.Clear();

        var token = _loadCts?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested || _disposed) return;

        try
        {
            await _fileChangeGate.WaitAsync(token);
            try
            {
                foreach (var path in paths)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        await HandleModifiedAsync(new FileChangeInfo(WatchChangeType.Modified, path), token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Trace.TraceError($"HandleModified error for {path}: {ex.Message}");
                    }
                }
            }
            finally
            {
                _fileChangeGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ResetFileChangeState()
    {
        lock (_fileChangeLock)
        {
            _pendingFileChanges.Clear();
            _fileChangeDrainScheduled = false;
        }
        _fileChangeTimer?.Stop();
        _modifiedDebounceTimer?.Stop();
        _pendingModifiedPaths.Clear();
        _watcherRescanScheduled = false;
    }

    /// <summary>
    /// Schedules one deferred full reload of the current folder (watcher
    /// overflow or a directory-level structural change). The work is queued
    /// on the dispatcher so the batch handler can finish and release its gate
    /// before LoadDirectoryAsync replaces the watcher/CTS.
    /// </summary>
    private void RequestWatcherRescan()
    {
        if (_disposed || _watcherRescanScheduled) return;
        var folder = FolderPath;
        if (string.IsNullOrEmpty(folder)) return;
        _watcherRescanScheduled = true;
        if (!_dispatcher.TryEnqueue(() =>
        {
            _watcherRescanScheduled = false;
            if (_disposed || string.IsNullOrEmpty(FolderPath)) return;
            if (!string.Equals(FolderPath, folder, StringComparison.OrdinalIgnoreCase)) return;
            _ = LoadDirectoryAsync(folder);
        }))
        {
            _watcherRescanScheduled = false;
        }
    }

    private async Task HandleCreatedAsync(FileChangeInfo info, CancellationToken token)
    {
        if (Directory.Exists(info.Path))
        {
            // A folder appeared (moved in / copied in / renamed in): scan its
            // subtree so its media joins the gallery without a full refresh.
            await AddDirectorySourcesAsync(info.Path, token);
            return;
        }
        if (!File.Exists(info.Path)) return;

        if (ArchiveHelper.IsArchiveFileName(info.Path) && ArchiveHelper.IsArchive(info.Path))
        {
            // A new archive appeared: enumerate its entries into the master
            // list, then rebuild the (filtered/sorted) view.
            var (refs, error) = await AddArchiveEntriesAsync(info.Path, token);
            if (error is not null) _scanErrors.Add(error);
            if (AddSourcesToMaster(refs)) ScheduleViewRebuild();
            else UpdateStatus();
            return;
        }

        if (!_imageLoader.IsSupportedFormat(info.Path)) return;
        var media = MediaRef.FromFile(info.Path, _imageLoader.GetKindForFile(info.Path));
        if (!AddSourcesToMaster(new[] { media })) return;

        var (size, mtime) = await GetSourceMetadataAsync(media, token);
        if (token.IsCancellationRequested) return;
        _metadataCache[media.ToString()] = (size, mtime);
        ScheduleViewRebuild();
    }

    private async Task AddDirectorySourcesAsync(string directory, CancellationToken token)
    {
        List<MediaRef> refs;
        try
        {
            refs = await Task.Run(async () =>
            {
                var list = new List<MediaRef>();
                await foreach (var media in _scanner.ScanAsync(
                    directory, recursive: true, extensions: _imageLoader.SupportedMedia, ct: token))
                {
                    token.ThrowIfCancellationRequested();
                    list.Add(media);
                }
                return list;
            }, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"AddDirectorySourcesAsync error for {directory}: {ex.Message}");
            return;
        }
        if (token.IsCancellationRequested) return;

        if (AddSourcesToMaster(refs)) ScheduleViewRebuild();
    }

    /// <summary>
    /// Enumerates media entries in the given archive. Returns the refs plus an
    /// optional <see cref="ScanError"/> if the archive could not be read at all
    /// (caller surfaces it in the status bar alongside scan errors).
    /// </summary>
    private async Task<(List<MediaRef> Refs, ScanError? Error)> AddArchiveEntriesAsync(
        string archivePath, CancellationToken token)
    {
        var result = new List<MediaRef>();
        try
        {
            // Build the extension → kind lookup once; the full media list
            // covers both image and video, so an archive's entries go through
            // the same dispatch as loose files.
            var extensionMap = new Dictionary<string, MediaKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ext, kind) in _imageLoader.SupportedMedia)
            {
                extensionMap[ext] = kind;
            }
            var extensionSet = new HashSet<string>(extensionMap.Keys, StringComparer.OrdinalIgnoreCase);

            await Task.Run(() =>
            {
                foreach (var entry in ArchiveHelper.ListEntries(archivePath, extensionSet))
                {
                    if (token.IsCancellationRequested) break;
                    var ext = Path.GetExtension(entry.Key);
                    if (!extensionMap.TryGetValue(ext, out var kind)) continue;
                    result.Add(MediaRef.FromArchive(archivePath, entry.Key, kind));
                }
            }, token);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"AddArchiveEntriesAsync error for {archivePath}: {ex.Message}");
            return (result, new ScanError(archivePath, ClassifyArchiveError(ex)));
        }
        return (result, null);
    }

    /// <summary>Adds refs not already known to the master list. Returns true if anything was added.</summary>
    private bool AddSourcesToMaster(IReadOnlyList<MediaRef> refs)
    {
        var added = false;
        lock (_remainingLock)
        {
            foreach (var media in refs)
            {
                if (_allSourceIds.Add(media.ToString()))
                {
                    _allSources.Add(media);
                    added = true;
                }
            }
            if (added) DiscoveredCount = _allSources.Count;
        }
        return added;
    }

    /// <summary>
    /// Removes a batch of source ids from the master list, the pending view
    /// and the loaded collection. One pass over each list for the whole batch
    /// (bulk delete of N files is O(n) total, not O(n*N)). Returns true when
    /// at least one id was known.
    /// </summary>
    private bool RemoveSourcesByIds(HashSet<string> ids)
    {
        if (ids.Count == 0) return false;

        bool known = false;
        lock (_remainingLock)
        {
            foreach (var id in ids)
            {
                if (_allSourceIds.Remove(id)) known = true;
            }
            if (known)
            {
                _allSources.RemoveAll(s => ids.Contains(s.ToString()));
                _remainingSources.RemoveAll(s => ids.Contains(s.ToString()));
                DiscoveredCount = _allSources.Count;
                CanLoadMore = _remainingSources.Count > 0;
            }
        }
        if (!known) return false;

        foreach (var id in ids)
        {
            _metadataCache.TryRemove(id, out _);
            if (_imageIndex.TryGetValue(id, out var loaded))
            {
                Items.Remove(loaded);
            }
        }
        return true;
    }

    /// <summary>
    /// Maps a SharpCompress / IO exception to a short reason suitable for
    /// the status bar. Same logic as the scanner-side classifier; duplicated
    /// here because this code path (FileSystemWatcher → add new archive)
    /// never goes through the scanner.
    /// </summary>
    private static string ClassifyArchiveError(Exception ex) => ex switch
    {
        FileNotFoundException => UiCopy.ArchiveFileMissing,
        IOException => UiCopy.ArchiveIoError,
        UnauthorizedAccessException => UiCopy.ArchiveAccessDenied,
        _ => UiCopy.ArchiveUnsupportedOrCorrupt
    };

    /// <summary>
    /// Resolves the source ids a Deleted event removes: the direct file id
    /// (loose .jpg / .mp4, kind-aware) or every entry whose archive path
    /// matches (case-insensitive to mirror Windows file lookup).
    /// </summary>
    private void CollectDeletedIds(FileChangeInfo info, HashSet<string> ids)
    {
        var directId = MediaRef.FromFile(info.Path, _imageLoader.GetKindForFile(info.Path)).ToString();
        lock (_remainingLock)
        {
            if (_allSourceIds.Contains(directId))
            {
                ids.Add(directId);
                return;
            }
            foreach (var m in _allSources)
            {
                // Exact archive path (its entries share that Path) or any
                // source under a deleted directory (prefix + separator, so
                // "a" never matches "ab.jpg").
                if (IsUnderDirectory(m.Path, info.Path))
                    ids.Add(m.ToString());
            }
        }
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        if (string.Equals(path, directory, StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Length <= directory.Length) return false;
        if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)) return false;
        var separator = path[directory.Length];
        return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
    }

    private static MediaRef RewriteDirectoryMedia(MediaRef media, string oldDir, string newDir)
    {
        if (!IsUnderDirectory(media.Path, oldDir)) return media;
        var suffix = media.Path.Substring(oldDir.Length);
        return media with { Path = string.Concat(newDir, suffix) };
    }

    /// <summary>
    /// Rewrites every known source under <paramref name="oldDir"/> to the
    /// matching path under <paramref name="newDir"/> in the master list,
    /// pending queue, metadata cache and already-loaded Items. Keeps the
    /// MediaItem instances (and their thumbnails/FullImage/scroll position)
    /// instead of clearing the collection; returns false if nothing matched.
    /// </summary>
    private bool RewriteDirectorySources(string oldDir, string newDir)
    {
        var keyMap = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_remainingLock)
        {
            for (var i = 0; i < _allSources.Count; i++)
            {
                var oldMedia = _allSources[i];
                var rewritten = RewriteDirectoryMedia(oldMedia, oldDir, newDir);
                if (rewritten.Path == oldMedia.Path) continue;
                var oldId = oldMedia.ToString();
                var newId = rewritten.ToString();
                if (oldId == newId) continue;
                keyMap[oldId] = newId;
                _allSourceIds.Remove(oldId);
                _allSourceIds.Add(newId);
                _allSources[i] = rewritten;
            }
            for (var i = 0; i < _remainingSources.Count; i++)
            {
                _remainingSources[i] = RewriteDirectoryMedia(_remainingSources[i], oldDir, newDir);
            }
            DiscoveredCount = _allSources.Count;
            CanLoadMore = _remainingSources.Count > 0;
        }
        if (keyMap.Count == 0) return false;

        foreach (var pair in keyMap)
        {
            if (_metadataCache.TryRemove(pair.Key, out var meta))
            {
                _metadataCache[pair.Value] = meta;
            }
        }

        // Loaded items keep their existing Thumbnail/FullImage; update their
        // identity/media and both the UI-thread index and the thread-safe
        // loaded-id mirror manually (CollectionChanged isn't raised because
        // the instances and positions stay unchanged).
        foreach (var item in Items)
        {
            var oldId = item.Id;
            if (!IsUnderDirectory(item.Media.Path, oldDir)) continue;
            var rewritten = RewriteDirectoryMedia(item.Media, oldDir, newDir);
            var newId = rewritten.ToString();
            _imageIndex.Remove(oldId);
            _loadedItemIds.TryRemove(oldId, out _);
            item.UpdateMedia(rewritten);
            _imageIndex[newId] = item;
            _loadedItemIds[newId] = 0;
            if (oldId != newId && _metadataCache.TryRemove(oldId, out var meta))
            {
                _metadataCache[newId] = meta;
            }
        }
        return true;
    }

    private bool HasSourcesStrictlyUnder(string directory)
    {
        lock (_remainingLock)
        {
            foreach (var media in _allSources)
            {
                var path = media.Path;
                if (path.Length <= directory.Length) continue;
                if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)) continue;
                var separator = path[directory.Length];
                if (separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private async Task HandleModifiedAsync(FileChangeInfo info, CancellationToken token)
    {
        // The watcher only reports the file path, not which archive entry
        // changed, so Modified on an archive is too coarse to act on — the
        // safest behaviour is to leave the existing thumbnails alone.
        if (ArchiveHelper.IsArchiveFileName(info.Path)) return;

        // Include the file's kind in the lookup id — a .mp4's id was
        // created with Kind=Video, so a Kind=Image id won't find it.
        var id = MediaRef.FromFile(info.Path, _imageLoader.GetKindForFile(info.Path)).ToString();
        if (!_imageIndex.TryGetValue(id, out var modifiedItem)) return;
        modifiedItem.Thumbnail = null;
        modifiedItem.FullImage = null;
        modifiedItem.FullImageIsNative = false;
        modifiedItem.FullImageDecodedMaxSize = null;
        await LoadThumbnailAsync(modifiedItem, token);
        if (token.IsCancellationRequested) return;

        // size/mtime may have changed, which affects date/size ordering.
        var (size, mtime) = await GetSourceMetadataAsync(modifiedItem.Media, token);
        _metadataCache[id] = (size, mtime);
        ScheduleViewRebuild();
    }

    private async Task HandleRenamedAsync(FileChangeInfo info, CancellationToken token)
    {
        if (info.OldPath == null) return;

        // Renamed directory (e.g. replacing a folder in Explorer, or moving a
        // folder out of the watched root): paths of all sources beneath it
        // change. When the new directory is still inside the watched root,
        // rewrite the known source paths in place so loaded Items and the
        // gallery's scroll position survive; only moved-out/in cases fall
        // back to subtree removal / scan.
        if (Directory.Exists(info.Path) || HasSourcesStrictlyUnder(info.OldPath))
        {
            var oldDir = Path.TrimEndingDirectorySeparator(info.OldPath);
            var newDir = Path.TrimEndingDirectorySeparator(info.Path);
            if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var root = string.IsNullOrEmpty(FolderPath)
                ? null
                : Path.TrimEndingDirectorySeparator(FolderPath);
            var newInsideRoot = Directory.Exists(newDir) &&
                root is not null &&
                IsUnderDirectory(newDir, root);
            var hadOldSources = HasSourcesStrictlyUnder(oldDir);

            if (newInsideRoot && hadOldSources && RewriteDirectorySources(oldDir, newDir))
            {
                UpdateStatus();
                StartBackfill(token);
                return;
            }
            if (hadOldSources)
            {
                HashSet<string> oldIds;
                lock (_remainingLock)
                {
                    oldIds = _allSources
                        .Where(m => IsUnderDirectory(m.Path, oldDir))
                        .Select(m => m.ToString())
                        .ToHashSet(StringComparer.Ordinal);
                }
                if (RemoveSourcesByIds(oldIds))
                {
                    UpdateStatus();
                    ScheduleViewRebuild();
                }
                if (newInsideRoot)
                {
                    await AddDirectorySourcesAsync(newDir, token);
                }
                return;
            }
            if (newInsideRoot)
            {
                await AddDirectorySourcesAsync(newDir, token);
                return;
            }
            RequestWatcherRescan();
            return;
        }

        // Archive renames: drop the old entries, re-add from the new path.
        if (ArchiveHelper.IsArchiveFileName(info.OldPath))
        {
            List<string> oldIds;
            lock (_remainingLock)
            {
                oldIds = _allSources
                    .Where(m => string.Equals(m.Path, info.OldPath, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.ToString())
                    .ToList();
            }
            RemoveSourcesByIds(new HashSet<string>(oldIds, StringComparer.Ordinal));

            if (File.Exists(info.Path) && ArchiveHelper.IsArchive(info.Path))
            {
                var (refs, error) = await AddArchiveEntriesAsync(info.Path, token);
                if (error is not null) _scanErrors.Add(error);
                AddSourcesToMaster(refs);
            }
            ScheduleViewRebuild();
            return;
        }

        // Same kind-aware lookup as HandleModified/HandleDeleted.
        var oldId = MediaRef.FromFile(info.OldPath, _imageLoader.GetKindForFile(info.OldPath)).ToString();
        var newMedia = MediaRef.FromFile(info.Path, _imageLoader.GetKindForFile(info.Path));
        var newSupported = _imageLoader.IsSupportedFormat(info.Path);

        // Keep the same MediaItem instance when it is loaded (preserves state);
        // the remove/add pair refreshes the id index. Otherwise only the master
        // list changes and the debounced rebuild picks it up.
        var oldKnown = false;
        if (_imageIndex.TryGetValue(oldId, out var renamedItem))
        {
            oldKnown = true;
            if (!newSupported)
            {
                RemoveSourcesByIds(new HashSet<string>(StringComparer.Ordinal) { oldId });
                UpdateStatus();
                ScheduleViewRebuild();
                return;
            }
            Items.Remove(renamedItem);   // index removal on OldPath
            renamedItem.UpdateMedia(newMedia);
            Items.Add(renamedItem);      // index insertion on NewPath
            renamedItem.Thumbnail = null;
            renamedItem.FullImage = null;
            renamedItem.FullImageIsNative = false;
            renamedItem.FullImageDecodedMaxSize = null;
            await LoadThumbnailAsync(renamedItem, token);
            if (token.IsCancellationRequested) return;
        }
        else
        {
            lock (_remainingLock)
            {
                oldKnown = _allSourceIds.Contains(oldId);
            }
        }

        if (!oldKnown)
        {
            // Renamed from something we were not tracking (e.g. .txt → .jpg):
            // treat a supported new path like a Created event.
            if (!newSupported) return;
            if (AddSourcesToMaster(new[] { newMedia }))
            {
                var (size, mtime) = await GetSourceMetadataAsync(newMedia, token);
                if (token.IsCancellationRequested) return;
                _metadataCache[newMedia.ToString()] = (size, mtime);
                ScheduleViewRebuild();
            }
            else
            {
                UpdateStatus();
            }
            return;
        }

        if (!newSupported)
        {
            // Renamed to an unsupported extension: it leaves the gallery.
            RemoveSourcesByIds(new HashSet<string>(StringComparer.Ordinal) { oldId });
            UpdateStatus();
            ScheduleViewRebuild();
            return;
        }

        lock (_remainingLock)
        {
            _allSourceIds.Remove(oldId);
            _allSources.RemoveAll(s => s.ToString() == oldId);
            if (_allSourceIds.Add(newMedia.ToString())) _allSources.Add(newMedia);
            DiscoveredCount = _allSources.Count;
        }
        _metadataCache.TryRemove(oldId, out _);
        UpdateStatus();
        ScheduleViewRebuild();
    }

    private async Task LoadThumbnailAsync(MediaItem item, CancellationToken ct)
    {
        Interlocked.Increment(ref _visibleThumbnailDemand);
        var handedOff = false;
        try
        {
            if (item.Thumbnail != null)
            {
                if (!item.Media.IsInArchive && File.Exists(item.Media.Path))
                {
                    var fileInfo = new FileInfo(item.Media.Path);
                    if (fileInfo.LastWriteTime == item.ModifiedTime)
                        return;
                }
                item.Thumbnail = null;
            }

            await _thumbnailLoadSemaphore.WaitAsync(ct);
            try
            {
                if (_imageLoader.IsSvg(item.Media))
                {
                    // SVG thumbnails: the platform vector source IS the
                    // displayable — no SoftwareBitmap pipeline, no disk-cache
                    // entry (see IMediaLoader.TryLoadSvgSourceAsync).
                    var svgSource = await _imageLoader.TryLoadSvgSourceAsync(item.Media, ct);
                    if (svgSource is not null)
                    {
                        await RunOnUiAsync(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            item.Thumbnail = svgSource;
                            item.IsThumbnailLoading = false;
                            handedOff = true;
                        });
                    }
                    return;
                }

                var thumb = item.Media.Kind == MediaKind.Video
                    ? await _videoMetadataService.ExtractVideoThumbnailAsync(item.Media, GalleryMetrics.ThumbMaxEdge, ct)
                    : await _imageLoader.LoadThumbnailAsync(item.Media, GalleryMetrics.ThumbMaxEdge, ct);

                if (thumb is { } t)
                {
                    await RunOnUiAsync(async () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        var uiStarted = Stopwatch.GetTimestamp();
                        var src = new SoftwareBitmapSource();
                        await src.SetBitmapAsync(t.Bitmap);
                        item.Thumbnail = src;
                        item.ApplyOriginalSize(t.OriginalWidth, t.OriginalHeight);
                        if (item.Media.Kind == MediaKind.Video)
                        {
                            item.FullImage = src;
                            item.FullImageDecodedMaxSize = null;
                            if (item is VideoItem video)
                            {
                                if (t.Duration is { } d)
                                    video.ApplyDuration(d);
                                // Thumbnail extraction already opened the
                                // container and read the stream table; carry
                                // the codec/audio facts forward so the first
                                // Play does not repeat the FFmpeg open.
                                if (!string.IsNullOrEmpty(t.VideoCodec))
                                    video.ApplyCodec(t.VideoCodec, t.HasAudio);
                            }
                        }
                        item.IsThumbnailLoading = false;
                        handedOff = true;
                        ThumbnailTimings.Add(ThumbnailPhase.UiHandoff, Stopwatch.GetTimestamp() - uiStarted);
                    });
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError($"LoadThumbnailAsync error for {item.Id}: {ex.Message}");
            }
            finally
            {
                _thumbnailLoadSemaphore.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _visibleThumbnailDemand);
            if (!handedOff)
            {
                _dispatcher.TryEnqueue(() => item.IsThumbnailLoading = false);
            }
        }
    }

    private Task RunOnUiAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource();
        if (!_dispatcher.TryEnqueue(async () =>
        {
            try
            {
                await action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled();
        }
        return tcs.Task;
    }
}
