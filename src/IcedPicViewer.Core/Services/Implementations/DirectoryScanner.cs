// Copyright (c) IcedPicViewer. All rights reserved.

using System.Diagnostics;
using System.Threading.Channels;
using IcedPicViewer.Models;
using IcedPicViewer.Services.Interfaces;

namespace IcedPicViewer.Services.Implementations;

public class DirectoryScanner : IDirectoryScanner
{
    private static readonly HashSet<string> _recycleBinNames = new(
        ["$RECYCLE.BIN", "Recycler", "RECYCLED"], StringComparer.OrdinalIgnoreCase);

    // Bounded filesystem enumeration concurrency: hides per-directory latency
    // on HDD / network shares without drowning the drive in random seeks.
    private const int MaxScanConcurrency = 4;

    private readonly IScanCache? _scanCache;

    /// <summary>
    /// <paramref name="scanCache"/> is optional: when null the scanner always
    /// walks the filesystem (tests, or a shell that opts out). Production
    /// injects a <see cref="FileScanCache"/> via DI.
    /// </summary>
    public DirectoryScanner(IScanCache? scanCache = null) => _scanCache = scanCache;

    public static bool IsRecycleBin(string path)
    {
        var current = path;
        while (current != null)
        {
            if (_recycleBinNames.Contains(Path.GetFileName(current)))
                return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    public async IAsyncEnumerable<MediaRef> ScanAsync(
        string rootPath,
        bool recursive,
        IEnumerable<(string Extension, MediaKind Kind)>? extensions = null,
        IProgress<ScanError>? errorReporter = null,
        IProgress<int>? discoveredReporter = null,
        IProgress<string>? currentPathReporter = null,
        IProgress<ScanStats>? statsReporter = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // Build a (lowercase extension → kind) lookup once, outside the
        // directory loop. The caller passes the combined image+video list
        // (see IMediaLoader.SupportedMedia); null means "no filter, default
        // everything to Image". The dictionary avoids per-file string
        // allocations and lets the inner loop use a single hash lookup.
        Dictionary<string, MediaKind>? extensionMap = null;
        if (extensions != null)
        {
            extensionMap = new Dictionary<string, MediaKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ext, kind) in extensions)
            {
                extensionMap[ext] = kind;
            }
        }

        var normalizedRoot = NormalizeRoot(rootPath);
        var extensionSet = extensionMap is null
            ? null
            : new HashSet<string>(extensionMap.Keys, StringComparer.OrdinalIgnoreCase);

        // Enumeration skips reparse points (junctions / symlinks): following
        // them can duplicate whole subtrees or loop forever, and media
        // libraries should not traverse links implicitly. Hidden/system items
        // stay included (the compat default of the parameterless overload).
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        // Cache is used only for the production path, where a media extension
        // filter is always supplied. A null filter means "every file as Image",
        // which a cache built from a media filter cannot represent, so we fall
        // back to a plain walk and do not save.
        var cacheEnabled = _scanCache is not null && extensionMap is not null;
        ScanCacheSnapshot? loadedSnapshot = null;
        ScanCacheSnapshot? saveSnapshot = null;
        if (cacheEnabled)
        {
            var signature = ComputeExtensionsSignature(extensions!);
            // A missing/corrupt/expired cache is normal on the first run; fall
            // back to an empty snapshot so every directory is enumerated.
            loadedSnapshot = _scanCache!.Load(rootPath, signature)
                ?? new ScanCacheSnapshot
                {
                    RootPath = normalizedRoot,
                    ExtensionsSignature = signature,
                };
            // Rebuilt fresh: only directories actually visited this run are
            // emitted, so deleted/moved directories fall out of the cache.
            saveSnapshot = new ScanCacheSnapshot
            {
                RootPath = normalizedRoot,
                ExtensionsSignature = signature,
            };
        }

        // P1 instrumentation counters. ElapsedMs fields are wall-clock and
        // only for relative comparison; see ScanStats.
        var discovered = 0;
        var directoryCount = 0;
        var fileCount = 0;
        var archiveCount = 0;
        long sumDirectoryMs = 0;
        long archiveMs = 0;
        var totalSw = Stopwatch.StartNew();
        var saveLock = new object();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;

        var mediaChannel = Channel.CreateBounded<MediaRef>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var directoryChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

        var pendingDirectories = 0;
        var activeWorkers = 0;

        void EnqueueDirectory(string dir)
        {
            Interlocked.Increment(ref pendingDirectories);
            if (!directoryChannel.Writer.TryWrite(dir))
            {
                if (Interlocked.Decrement(ref pendingDirectories) == 0)
                {
                    directoryChannel.Writer.TryComplete();
                }
            }
        }

        void Emit(MediaRef media)
        {
            token.ThrowIfCancellationRequested();
            var count = Interlocked.Increment(ref discovered);
            if (discoveredReporter is not null) discoveredReporter.Report(count);
            if (mediaChannel.Writer.TryWrite(media)) return;
            // Bounded channel full: block this scanner worker until the
            // consumer drains a slot (or cancellation).
            mediaChannel.Writer.WriteAsync(media, token).AsTask().GetAwaiter().GetResult();
        }

        void ProcessDirectory(string currentDir)
        {
            token.ThrowIfCancellationRequested();

            // Ancestors were already rejected when the directory was queued,
            // so checking the leaf name is enough (avoids walking the full
            // parent chain twice per directory).
            if (_recycleBinNames.Contains(Path.GetFileName(currentDir))) return;

            Interlocked.Increment(ref directoryCount);

            // Announce the directory before any blocking work so a slow folder
            // does not leave the status bar stuck on the previous one.
            if (currentPathReporter is not null) currentPathReporter.Report(currentDir);

            var relPath = RelativePath(normalizedRoot, currentDir);
            var dirMtimeTicks = GetDirMtimeUtcTicks(currentDir);

            CachedDirectory? cached = null;
            if (cacheEnabled && loadedSnapshot!.Directories.TryGetValue(relPath, out var c))
            {
                cached = c;
            }

            // A directory is reusable when its mtime is unchanged. NTFS bumps a
            // directory's mtime on child add/remove/rename, so this catches the
            // cases that matter for a viewer (new/deleted media).
            var reuse = cached is not null && cached.DirMtimeUtcTicks == dirMtimeTicks;
            var dirEntry = new CachedDirectory { RelativePath = relPath, DirMtimeUtcTicks = dirMtimeTicks };
            var cacheable = true;
            var dirSw = Stopwatch.StartNew();
            long localArchiveMs = 0;

            if (reuse)
            {
                foreach (var sub in cached!.Subdirectories)
                {
                    dirEntry.Subdirectories.Add(sub);
                    if (recursive && !_recycleBinNames.Contains(sub))
                    {
                        EnqueueDirectory(Path.Combine(currentDir, sub));
                    }
                }

                Interlocked.Add(ref fileCount, cached.Files.Count);
                foreach (var f in cached.Files)
                {
                    token.ThrowIfCancellationRequested();
                    dirEntry.Files.Add(f);
                    if (extensionMap!.TryGetValue(Path.GetExtension(f.Name), out var kind))
                    {
                        Emit(MediaRef.FromFile(
                            Path.Combine(currentDir, f.Name), kind, f.Size, f.MtimeUtcTicks));
                    }
                }

                // Archives are validated per file, not by the containing
                // directory's mtime: an in-place archive edit does not change
                // the directory mtime.
                foreach (var a in cached.Archives)
                {
                    token.ThrowIfCancellationRequested();
                    var full = Path.Combine(currentDir, a.Name);
                    var (size, ticks) = StatFile(full);
                    if (size == a.Size && ticks == a.MtimeUtcTicks)
                    {
                        dirEntry.Archives.Add(a);
                        foreach (var e in a.Entries)
                        {
                            token.ThrowIfCancellationRequested();
                            Emit(MediaRef.FromArchive(full, e.Key, e.Kind, e.Size, ticks));
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref archiveCount);
                        if (currentPathReporter is not null) currentPathReporter.Report(full);
                        var archiveSw = Stopwatch.StartNew();
                        var listed = ListArchiveEntries(full, extensionMap, extensionSet, errorReporter, token);
                        localArchiveMs += archiveSw.ElapsedMilliseconds;
                        var ca = new CachedArchive { Name = a.Name, Size = size, MtimeUtcTicks = ticks };
                        foreach (var e in listed)
                        {
                            token.ThrowIfCancellationRequested();
                            ca.Entries.Add(e);
                            Emit(MediaRef.FromArchive(full, e.Key, e.Kind, e.Size, ticks));
                        }
                        dirEntry.Archives.Add(ca);
                    }
                }
            }
            else
            {
                IEnumerator<FileSystemInfo>? enumerator = null;
                try
                {
                    // P0: enumerate FileSystemInfo, not path strings. The old
                    // Directory.GetFileSystemEntries + Directory.Exists +
                    // File.Exists sequence cost two extra metadata syscalls per
                    // entry; the FileSystemInfo returned here already carries the
                    // attributes from the single FindNextFile pass.
                    enumerator = new DirectoryInfo(currentDir).EnumerateFileSystemInfos("*", enumerationOptions).GetEnumerator();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();

                        FileSystemInfo info;
                        try
                        {
                            if (!enumerator.MoveNext()) break;
                            info = enumerator.Current;
                        }
                        catch (UnauthorizedAccessException) { cacheable = false; break; }
                        catch (DirectoryNotFoundException) { cacheable = false; break; }
                        catch (IOException) { cacheable = false; break; }

                        bool isDirectory;
                        try
                        {
                            isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
                        {
                            // The entry vanished between enumeration and
                            // attribute read.
                            continue;
                        }

                        if (isDirectory)
                        {
                            var dirName = Path.GetFileName(info.FullName);
                            dirEntry.Subdirectories.Add(dirName);
                            if (recursive && !_recycleBinNames.Contains(dirName))
                            {
                                EnqueueDirectory(info.FullName);
                            }
                            continue;
                        }

                        Interlocked.Increment(ref fileCount);
                        var entry = info.FullName;

                        if (ArchiveHelper.IsArchiveFileName(entry) && ArchiveHelper.IsArchive(entry))
                        {
                            Interlocked.Increment(ref archiveCount);
                            if (currentPathReporter is not null) currentPathReporter.Report(entry);
                            var archiveSw = Stopwatch.StartNew();
                            var listed = ListArchiveEntries(entry, extensionMap, extensionSet, errorReporter, token);
                            localArchiveMs += archiveSw.ElapsedMilliseconds;

                            // The DirectoryInfo already carries the stat data
                            // from the FindNextFile pass — no extra FileInfo
                            // syscall is needed for the cache token.
                            var (size, ticks) = info is FileInfo archiveInfo
                                ? (archiveInfo.Length, archiveInfo.LastWriteTimeUtc.Ticks)
                                : StatFile(entry);
                            var ca = new CachedArchive
                            {
                                Name = Path.GetFileName(entry),
                                Size = size,
                                MtimeUtcTicks = ticks,
                            };
                            foreach (var e in listed)
                            {
                                token.ThrowIfCancellationRequested();
                                ca.Entries.Add(e);
                                Emit(MediaRef.FromArchive(entry, e.Key, e.Kind, e.Size, ticks));
                            }
                            dirEntry.Archives.Add(ca);
                        }
                        else
                        {
                            // Loose file: classify by extension. With no filter
                            // (null map) every file is included as Image.
                            var ext = Path.GetExtension(entry);
                            MediaKind kind = MediaKind.Image;
                            bool include = true;
                            if (extensionMap is not null)
                            {
                                if (!extensionMap.TryGetValue(ext, out kind))
                                {
                                    include = false;
                                }
                            }
                            if (!include) continue;

                            var (size, ticks) = info is FileInfo fileInfo
                                ? (fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks)
                                : StatFile(entry);
                            dirEntry.Files.Add(new CachedFile(Path.GetFileName(entry), kind, size, ticks));
                            Emit(MediaRef.FromFile(entry, kind, size, ticks));
                        }
                    }
                }
                finally
                {
                    try
                    {
                        enumerator?.Dispose();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Trace.TraceError($"DirectoryScanner: enumerator dispose failed for {currentDir}: {ex.Message}");
                    }
                }
            }

            Interlocked.Add(ref sumDirectoryMs, dirSw.ElapsedMilliseconds);
            Interlocked.Add(ref archiveMs, localArchiveMs);

            // Only cache a directory whose enumeration completed; a partially
            // enumerated (access-denied / vanished) directory would otherwise
            // be served from cache as if it were empty.
            if (cacheEnabled && cacheable)
            {
                lock (saveLock)
                {
                    saveSnapshot!.Directories[relPath] = dirEntry;
                }
            }
        }

        async Task WorkerAsync()
        {
            try
            {
                while (await directoryChannel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (directoryChannel.Reader.TryRead(out var currentDir))
                    {
                        try
                        {
                            ProcessDirectory(currentDir);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref pendingDirectories) == 0)
                            {
                                directoryChannel.Writer.TryComplete();
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceError($"DirectoryScanner worker error: {ex}");
            }
            finally
            {
                if (Interlocked.Decrement(ref activeWorkers) == 0)
                {
                    mediaChannel.Writer.TryComplete();
                }
            }
        }

        if (!IsRecycleBin(rootPath))
        {
            EnqueueDirectory(rootPath);
        }
        else
        {
            directoryChannel.Writer.TryComplete();
        }

        var workerCount = Math.Clamp(Environment.ProcessorCount, 2, MaxScanConcurrency);
        Interlocked.Exchange(ref activeWorkers, workerCount);
        var workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            // Cancellation is handled inside the worker loop via the linked
            // token; passing ct here would only race Task.Run against it.
            workers[i] = Task.Run(WorkerAsync, CancellationToken.None);
        }

        try
        {
            await foreach (var media in mediaChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                yield return media;
            }

            await Task.WhenAll(workers).ConfigureAwait(false);

            // Persist only on a completed scan. Archive listing happens inside
            // the per-directory timing, so subtract it to keep EnumerateMs
            // about pure enumeration.
            if (cacheEnabled && !ct.IsCancellationRequested)
            {
                saveSnapshot!.SavedUtcTicks = DateTime.UtcNow.Ticks;
                _scanCache!.Save(saveSnapshot);
            }

            statsReporter?.Report(new ScanStats(
                DirectoryCount: Volatile.Read(ref directoryCount),
                FileCount: Volatile.Read(ref fileCount),
                ArchiveCount: Volatile.Read(ref archiveCount),
                MediaCount: Volatile.Read(ref discovered),
                ElapsedMs: totalSw.ElapsedMilliseconds,
                EnumerateMs: Math.Max(0, Interlocked.Read(ref sumDirectoryMs) - Interlocked.Read(ref archiveMs)),
                ArchiveMs: Interlocked.Read(ref archiveMs)));
        }
        finally
        {
            linkedCts.Cancel();
            directoryChannel.Writer.TryComplete();
            mediaChannel.Writer.TryComplete();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceError($"DirectoryScanner worker shutdown error: {ex}");
            }
        }
    }

    /// <summary>
    /// Lists an archive's media entries, resolving each entry's kind from the
    /// extension map. Returns an empty list (and reports a scan error) when the
    /// archive cannot be read, so one bad archive never aborts the scan.
    /// Runs synchronously on a scanner worker thread.
    /// </summary>
    private static List<CachedArchiveEntry> ListArchiveEntries(
        string archivePath,
        Dictionary<string, MediaKind>? extensionMap,
        HashSet<string>? extensionSet,
        IProgress<ScanError>? errorReporter,
        CancellationToken ct)
    {
        List<ArchiveEntryInfo> entries;
        try
        {
            // .ToList() forces enumeration inside this try/catch so one bad
            // archive is reported and skipped instead of aborting the scan.
            entries = ArchiveHelper.ListEntries(archivePath, extensionSet).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"DirectoryScanner: failed to enumerate {archivePath}: {ex.Message}");
            errorReporter?.Report(new ScanError(archivePath, ClassifyArchiveError(ex)));
            return new List<CachedArchiveEntry>();
        }

        var result = new List<CachedArchiveEntry>(entries.Count);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            // Fall back to Image for an entry whose extension isn't in the map
            // (the record-struct default).
            var ext = Path.GetExtension(entry.Key);
            var kind = extensionMap is not null && extensionMap.TryGetValue(ext, out var k)
                ? k
                : MediaKind.Image;
            result.Add(new CachedArchiveEntry(entry.Key, kind, entry.UncompressedSize));
        }
        return result;
    }

    private static long GetDirMtimeUtcTicks(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"DirectoryScanner: directory mtime failed for {dir}: {ex.Message}");
            return -1;
        }
    }

    private static (long Size, long Ticks) StatFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1L, -1L);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (-1L, -1L);
        }
    }

    private static string RelativePath(string normalizedRoot, string dir)
    {
        var normalizedDir = NormalizeRoot(dir);
        if (string.Equals(normalizedRoot, normalizedDir, StringComparison.OrdinalIgnoreCase)) return "";
        return Path.GetRelativePath(normalizedRoot, normalizedDir);
    }

    private static string NormalizeRoot(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string ComputeExtensionsSignature(IEnumerable<(string Extension, MediaKind Kind)> extensions)
    {
        var parts = extensions
            .Select(e => $"{e.Extension.ToLowerInvariant()}:{(int)e.Kind}")
            .OrderBy(s => s, StringComparer.Ordinal);
        return string.Join(";", parts);
    }

    /// <summary>
    /// Maps a SharpCompress / IO exception to a short reason suitable for
    /// the status bar. We don't surface the raw exception message because
    /// it's usually technical (e.g. "Cannot determine compressed stream
    /// type") and not actionable.
    /// </summary>
    private static string ClassifyArchiveError(Exception ex) => ex switch
    {
        FileNotFoundException => IcedPicViewer.Core.Text.UiCopy.ArchiveFileMissing,
        IOException => IcedPicViewer.Core.Text.UiCopy.ArchiveIoError,
        UnauthorizedAccessException => IcedPicViewer.Core.Text.UiCopy.ArchiveAccessDenied,
        _ => IcedPicViewer.Core.Text.UiCopy.ArchiveUnsupportedOrCorrupt
    };

    public IDisposable Watch(string rootPath, bool recursive, Action<FileChangeInfo> onChanged)
    {
        var watcher = new FileSystemWatcher(rootPath)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            // Default 8 KB overflows quickly in directories with hundreds
            // of files — each event costs ~16 B + path length.  64 KB
            // handles ~3 000 short-path events simultaneously, which is
            // enough for the burst of Created events during a full scan
            // or a bulk delete in Explorer.
            InternalBufferSize = 65536
        };

        watcher.Created += (_, e) => onChanged(new FileChangeInfo(WatchChangeType.Created, e.FullPath));
        watcher.Deleted += (_, e) => onChanged(new FileChangeInfo(WatchChangeType.Deleted, e.FullPath));
        watcher.Renamed += (_, e) => onChanged(new FileChangeInfo(WatchChangeType.Renamed, e.FullPath, e.OldFullPath));
        watcher.Changed += (_, e) => onChanged(new FileChangeInfo(WatchChangeType.Modified, e.FullPath));
        watcher.Error += (_, e) =>
        {
            var ex = e.GetException();
            Trace.TraceError($"FileSystemWatcher error for {rootPath}: {ex.GetType().Name}: {ex.Message}");
            // Toggle EnableRaisingEvents to restart the internal
            // buffer — without this the watcher stays dead after an
            // InternalBufferOverflowException or similar fatal error.
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex2)
            {
                Trace.TraceError($"FileSystemWatcher restart failed for {rootPath}: {ex2.GetType().Name}: {ex2.Message}");
            }
            // Some events were lost while the buffer was overflowing/failing;
            // ask the consumer to resync instead of leaving a stale gallery.
            onChanged(new FileChangeInfo(WatchChangeType.Overflow, rootPath));
        };

        watcher.EnableRaisingEvents = true;

        return watcher;
    }
}
