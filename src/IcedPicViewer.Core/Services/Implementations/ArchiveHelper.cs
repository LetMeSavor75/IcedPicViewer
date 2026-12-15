// Copyright (c) IcedPicViewer. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace IcedPicViewer.Services.Implementations;

/// <summary>
/// Lightweight wrapper around SharpCompress for reading image entries out of
/// ZIP / RAR / 7z / TAR archives. Deliberately read-only: we never modify the
/// archive on disk. ZIP uses <see cref="ZipFile"/>; uncompressed TAR, RAR and
/// 7z use SharpCompress' random-access archive view (with a streaming-reader
/// fallback for containers/entries that need sequential decoding, e.g. solid
/// RAR); compressed TAR variants stream through <c>ReaderFactory</c>.
///
/// <para>
/// All public methods are synchronous I/O — callers are expected to be on a
/// background thread (the gallery's thumbnail loader runs each call on a
/// thread-pool worker via the SemaphoreSlim in
/// <c>GalleryViewModel</c>).
/// </para>
/// </summary>
public static class ArchiveHelper
{
    private static readonly HashSet<string> _archiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".tgz"
    };

    // Compound extensions checked separately because Path.GetExtension only
    // returns the last component (".gz" for "foo.tar.gz"). We still treat
    // these as a single "archive" for the FileWatcher and scanner.
    private static readonly string[] _compoundArchiveSuffixes =
    {
        ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst"
    };

    public static IReadOnlySet<string> ArchiveExtensions => _archiveExtensions;

    public static bool IsArchiveFileName(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var suffix in _compoundArchiveSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return _archiveExtensions.Contains(Path.GetExtension(path));
    }

    /// <summary>
    /// Cheaply tests whether <paramref name="path"/> is a supported archive by
    /// reading the file's magic bytes via <see cref="ArchiveFactory"/>.
    /// Returns false for missing files or any I/O error — callers treat
    /// unrecognised files as "not an archive" and skip them.
    /// </summary>
    public static bool IsArchive(string path)
    {
        // Probe result cache, validated by (size, mtime). Re-reading the same
        // archive candidate's magic bytes is pure waste on a refresh or a
        // second scan of the same folder; the probe is cheap per file, but
        // the scanner hits it once per archive-extension candidate.
        long size = -1;
        long ticks = 0;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                size = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            if (ArchiveProbeCache.TryGetValue(path, out var cached) &&
                cached.Size == size && cached.Ticks == ticks)
            {
                return cached.IsArchive;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fall through to a cold probe on any stat failure.
            Trace.TraceError($"ArchiveHelper.IsArchive stat failed for {path}: {ex.Message}");
        }

        bool result;
        try
        {
            result = ArchiveFactory.IsArchive(path, out _);
        }
        catch (IOException ex)
        {
            Trace.TraceError($"ArchiveHelper.IsArchive probe failed for {path}: {ex.Message}");
            result = false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.TraceError($"ArchiveHelper.IsArchive probe failed for {path}: {ex.Message}");
            result = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // SharpCompress may throw NotSupportedException, InvalidDataException, etc.
            Trace.TraceError($"ArchiveHelper.IsArchive probe failed for {path}: {ex.Message}");
            result = false;
        }

        // Only cache when a stat validator was available (file exists). A
        // missing/unstattable path (size=-1, ticks=0) is not cached, so a file
        // that appears later is probed fresh instead of hitting a stale miss.
        if (size >= 0 || ticks != 0)
        {
            if (ArchiveProbeCache.Count >= ArchiveProbeCacheLimit)
                ArchiveProbeCache.Clear();
            ArchiveProbeCache[path] = (size, ticks, result);
        }
        return result;
    }

    private const int ArchiveProbeCacheLimit = 4096;
    private const int EntrySizeCacheLimit = 256;

    private static readonly ConcurrentDictionary<string, (long Size, long Ticks, bool IsArchive)> ArchiveProbeCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Enumerates non-directory image entries in <paramref name="archivePath"/>.
    /// Entries that fail to be parsed (corrupt header, encrypted, etc.) are
    /// skipped silently — a single bad entry must not abort the whole scan.
    /// </summary>
    /// <param name="extensionFilter">
    /// When non-null, only entries whose <c>Path.GetExtension</c> is in this
    /// set are yielded. Comparison is ordinal, case-insensitive.
    /// </param>
    public static IEnumerable<ArchiveEntryInfo> ListEntries(
        string archivePath,
        HashSet<string>? extensionFilter)
    {
        // ZIP is the common archive type and carries a central directory, so
        // reading it through System.IO.Compression skips the per-entry local
        // header walk and decompression-size probes SharpCompress' streaming
        // reader has to perform.
        if (IsZipPath(archivePath))
        {
            foreach (var info in ListZipEntries(archivePath, extensionFilter))
                yield return info;
            yield break;
        }

        // Uncompressed .tar, .rar and .7z have random-access archive views;
        // opening the archive object avoids a full forward-reader walk.
        if (CanOpenDirectArchive(archivePath))
        {
            var direct = TryListViaArchiveFactory(archivePath, extensionFilter);
            if (direct is not null)
            {
                foreach (var info in direct) yield return info;
                yield break;
            }
        }

        using var fileStream = OpenArchiveFile(archivePath);
        using var reader = ReaderFactory.OpenReader(fileStream, new ReaderOptions { LeaveStreamOpen = true });
        while (reader.MoveToNextEntry())
        {
            ArchiveEntryInfo? info = null;
            try
            {
                var entry = reader.Entry;
                if (entry is null) continue;
                if (entry.IsDirectory) continue;

                var key = entry.Key;
                if (string.IsNullOrEmpty(key)) continue;

                if (extensionFilter is not null &&
                    !extensionFilter.Contains(Path.GetExtension(key)))
                {
                    continue;
                }

                info = new ArchiveEntryInfo(key, entry.Size);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"ArchiveHelper.ListEntries skipped entry in {archivePath}: {ex.Message}");
                continue;
            }
            if (info is not null) yield return info;
        }
    }

    private static IEnumerable<ArchiveEntryInfo> ListZipEntries(
        string archivePath,
        HashSet<string>? extensionFilter)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var zipEntry in archive.Entries)
        {
            ArchiveEntryInfo? info = null;
            try
            {
                var key = zipEntry.FullName;
                if (string.IsNullOrEmpty(key)) continue;
                if (key.EndsWith('/') || key.EndsWith('\\')) continue;

                if (extensionFilter is not null &&
                    !extensionFilter.Contains(Path.GetExtension(key)))
                {
                    continue;
                }

                info = new ArchiveEntryInfo(key, zipEntry.Length);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.TraceError($"ArchiveHelper.ListEntries skipped entry in {archivePath}: {ex.Message}");
                continue;
            }
            if (info is not null) yield return info;
        }
    }

    private static bool IsZipPath(string path) =>
        Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool CanOpenDirectArchive(string path)
    {
        // Compressed tars (.tar.gz / .tgz / .tar.xz / ...) have no
        // random-access index: the compressed stream must be decompressed
        // from the start, and SharpCompress cannot open them through
        // ArchiveFactory. They intentionally stay on the streaming reader.
        var ext = Path.GetExtension(path);
        return ext.Equals(".tar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lists entries through SharpCompress' random-access archive view.
    /// Returns null when the archive cannot be opened that way so the caller
    /// can fall back to the streaming reader (e.g. unusual/encrypted RAR).
    /// </summary>
    private static List<ArchiveEntryInfo>? TryListViaArchiveFactory(
        string archivePath,
        HashSet<string>? extensionFilter)
    {
        try
        {
            using var fileStream = OpenArchiveFile(archivePath);
            using var archive = ArchiveFactory.OpenArchive(
                fileStream, new ReaderOptions { LeaveStreamOpen = true });
            var result = new List<ArchiveEntryInfo>();
            foreach (var entry in archive.Entries)
            {
                try
                {
                    if (entry.IsDirectory) continue;
                    var key = entry.Key;
                    if (string.IsNullOrEmpty(key)) continue;
                    if (extensionFilter is not null &&
                        !extensionFilter.Contains(Path.GetExtension(key)))
                    {
                        continue;
                    }
                    result.Add(new ArchiveEntryInfo(key, entry.Size));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Trace.TraceError($"ArchiveHelper.ListEntries skipped entry in {archivePath}: {ex.Message}");
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"ArchiveHelper: random-access list failed for {archivePath}, using reader: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Reads the given archive entry into memory and returns a seekable
    /// <see cref="MemoryStream"/> over the decompressed bytes. The caller
    /// owns the returned stream and is responsible for disposing it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SharpCompress's <c>OpenEntryStream</c> is forward-only. Wrapping it
    /// in a custom non-seekable <see cref="Stream"/> subclass and exposing
    /// it as <c>IRandomAccessStream</c> caused
    /// <c>Microsoft.UI.Xaml.Media.Imaging.BitmapImage</c> to render black
    /// (the decoder reads forward-only and ends up in a stuck loading
    /// state). Materialising into a <see cref="MemoryStream"/> here
    /// guarantees a seekable source that the WIC-based decoder handles
    /// correctly.
    /// </para>
    /// <para>
    /// The memory cost is the decompressed entry size; for image formats
    /// (jpg, png, webp, ...) this is typically 1-20 MB, which is fine for
    /// the gallery's per-image loading pattern.
    /// </para>
    /// </remarks>
    /// <exception cref="FileNotFoundException">
    /// The entry was not found, or the entry is a directory marker.
    /// </exception>
    public static MemoryStream OpenEntryStream(string archivePath, string entryKey)
    {
        if (IsZipPath(archivePath))
            return OpenZipEntryStream(archivePath, entryKey);

        if (CanOpenDirectArchive(archivePath) &&
            TryOpenEntryViaArchiveFactory(archivePath, entryKey, out var direct))
        {
            return direct ?? throw new FileNotFoundException(
                $"Entry '{entryKey}' was not found in archive '{archivePath}'.");
        }

        var fileStream = OpenArchiveFile(archivePath);
        try
        {
            using var reader = ReaderFactory.OpenReader(fileStream, new ReaderOptions { LeaveStreamOpen = true });
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry is null) continue;
                if (reader.Entry.Key == entryKey && !reader.Entry.IsDirectory)
                {
                    using var entryStream = reader.OpenEntryStream();
                    var memory = new MemoryStream();
                    entryStream.CopyTo(memory);
                    memory.Position = 0;
                    return memory;
                }
            }
        }
        finally
        {
            fileStream.Dispose();
        }

        throw new FileNotFoundException(
            $"Entry '{entryKey}' was not found in archive '{archivePath}'.");
    }

    /// <summary>
    /// Opens one entry through SharpCompress' random-access archive view
    /// without walking preceding entries. Returns false when the archive/entry
    /// cannot be read that way (caller falls back to the streaming reader).
    /// </summary>
    private static bool TryOpenEntryViaArchiveFactory(
        string archivePath, string entryKey, out MemoryStream? result)
    {
        result = null;
        try
        {
            using var fileStream = OpenArchiveFile(archivePath);
            using var archive = ArchiveFactory.OpenArchive(
                fileStream, new ReaderOptions { LeaveStreamOpen = true });
            var normalized = NormalizeEntryKey(entryKey);
            IArchiveEntry? match = null;
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                var key = entry.Key;
                if (string.IsNullOrEmpty(key)) continue;
                if (string.Equals(key, entryKey, StringComparison.Ordinal) ||
                    string.Equals(NormalizeEntryKey(key), normalized, StringComparison.Ordinal))
                {
                    match = entry;
                    break;
                }
            }
            if (match is null)
            {
                // Archive opened but the entry truly does not exist.
                result = null;
                return true;
            }

            using var entryStream = match.OpenEntryStream();
            var memory = new MemoryStream();
            entryStream.CopyTo(memory);
            memory.Position = 0;
            result = memory;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"ArchiveHelper: random-access open failed for {archivePath}!{entryKey}, using reader: {ex.Message}");
            result = null;
            return false;
        }
    }

    private static MemoryStream OpenZipEntryStream(string archivePath, string entryKey)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.GetEntry(entryKey)
            ?? archive.GetEntry(NormalizeEntryKey(entryKey));

        if (entry is null)
        {
            // Archive keys use '/', but entry keys from a few producers (and
            // callers that pass a Windows-style path) use '\'.
            var normalized = NormalizeEntryKey(entryKey);
            foreach (var candidate in archive.Entries)
            {
                if (string.Equals(NormalizeEntryKey(candidate.FullName), normalized, StringComparison.Ordinal))
                {
                    entry = candidate;
                    break;
                }
            }
        }

        if (entry is null || string.IsNullOrEmpty(entry.FullName) || entry.FullName.EndsWith('/'))
        {
            throw new FileNotFoundException(
                $"Entry '{entryKey}' was not found in archive '{archivePath}'.");
        }

        using var entryStream = entry.Open();
        var memory = new MemoryStream();
        entryStream.CopyTo(memory);
        memory.Position = 0;
        return memory;
    }

    /// <summary>
    /// Extracts a single archive entry directly to a file on disk. Used
    /// by <c>VideoMetadataService</c> to give FFmpeg a seekable file path
    /// (FFmpeg's <c>avformat_open_input</c> only accepts file paths or
    /// custom AVIO contexts; there's no built-in way to feed it a
    /// SharpCompress MemoryStream short of an AVIO read callback, which
    /// is significantly more code). The caller's
    /// <paramref name="destinationPath"/> is overwritten if it exists.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="OpenEntryStream"/>, this is not seekable-friendly
    /// for WIC (FFmpeg seeks internally) but is exactly what FFmpeg
    /// needs: a real file path. Disk cost equals the entry's
    /// decompressed size; for typical video this is the file itself,
    /// 100 MB-2 GB. The caller is expected to clean up the temp file
    /// after the consumer (FFmpeg / MediaPlayer) is done with it.
    /// </remarks>
    /// <exception cref="FileNotFoundException">
    /// The entry was not found, or the entry is a directory marker.
    /// </exception>
    public static void ExtractEntryToFile(string archivePath, string entryKey, string destinationPath)
    {
        using var entryStream = OpenEntryStream(archivePath, entryKey);
        // FileMode.Create overwrites; FileShare.Read keeps the file
        // readable by FFmpeg (which opens it with its own FileStream)
        // after this method returns. The destination's parent directory
        // must already exist — the caller picks the path and is
        // responsible for ensuring its directory tree.
        using var destStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: false);
        entryStream.CopyTo(destStream);
    }

    /// <summary>
    /// Uncompressed size of one archive entry (central-directory / reader
    /// <c>Size</c>). Used by gallery InfoLine so zip entries do not show
    /// the archive file's length. Cached per archive path + mtime so a
    /// folder of many entries does not re-walk the container each time.
    /// </summary>
    public static long GetEntryUncompressedSize(string archivePath, string entryKey)
    {
        if (string.IsNullOrEmpty(archivePath) || string.IsNullOrEmpty(entryKey))
            return 0;

        try
        {
            var map = GetEntrySizeMap(archivePath);
            if (map.TryGetValue(NormalizeEntryKey(entryKey), out var size))
                return size;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError($"ArchiveHelper.GetEntryUncompressedSize {archivePath}: {ex.Message}");
        }

        return 0;
    }

    private static readonly ConcurrentDictionary<string, (long Ticks, Dictionary<string, long> Map)> EntrySizeCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, long> GetEntrySizeMap(string archivePath)
    {
        var ticks = File.Exists(archivePath) ? File.GetLastWriteTimeUtc(archivePath).Ticks : 0L;
        if (EntrySizeCache.TryGetValue(archivePath, out var cached) && cached.Ticks == ticks)
            return cached.Map;

        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ListEntries(archivePath, extensionFilter: null))
            map[NormalizeEntryKey(entry.Key)] = entry.UncompressedSize;

        if (EntrySizeCache.Count >= EntrySizeCacheLimit)
            EntrySizeCache.Clear();
        EntrySizeCache[archivePath] = (ticks, map);
        return map;
    }

    private static string NormalizeEntryKey(string key) => key.Replace('\\', '/');

    private static FileStream OpenArchiveFile(string archivePath) =>
        new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
}

public sealed record ArchiveEntryInfo(string Key, long UncompressedSize);
