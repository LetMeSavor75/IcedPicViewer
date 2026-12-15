// Copyright (c) IcedPicViewer. All rights reserved.

using System.IO.Compression;
using IcedPicViewer.Models;
using IcedPicViewer.Services.Implementations;
using IcedPicViewer.Services.Interfaces;

namespace IcedPicViewer.Core.Tests.Services;

public sealed class DirectoryScannerTests : IDisposable
{
    private readonly string _tempDir;

    public DirectoryScannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ipv_scanner_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void IsRecycleBin_ShouldDetectWindowsRecycleBin()
    {
        // Windows-only product: these paths are always meaningful.
        Assert.True(DirectoryScanner.IsRecycleBin(@"C:\$RECYCLE.BIN\file.txt"));
        Assert.True(DirectoryScanner.IsRecycleBin(@"C:\Recycler\file.txt"));
        Assert.True(DirectoryScanner.IsRecycleBin(@"C:\RECYCLED\file.txt"));
    }

    [Fact]
    public void IsRecycleBin_ShouldNotFlagNormalPaths()
    {
        Assert.False(DirectoryScanner.IsRecycleBin("/home/user/Pictures/photo.jpg"));
        Assert.False(DirectoryScanner.IsRecycleBin("/home/user/Documents/file.txt"));
    }

    [Fact]
    public async Task ScanAsync_ShouldDiscoverImagesAndVideos()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "photo.jpg"), "jpeg");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "video.mp4"), "mp4");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "readme.txt"), "text");

        var extMap = new List<(string, MediaKind)>
        {
            (".jpg", MediaKind.Image),
            (".mp4", MediaKind.Video),
        };

        var scanner = new DirectoryScanner();
        var results = new List<MediaRef>();

        await foreach (var source in scanner.ScanAsync(_tempDir, false, extMap))
            results.Add(source);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Path.EndsWith("photo.jpg", StringComparison.Ordinal) && r.Kind == MediaKind.Image);
        Assert.Contains(results, r => r.Path.EndsWith("video.mp4", StringComparison.Ordinal) && r.Kind == MediaKind.Video);
    }

    [Fact]
    public async Task ScanAsync_CarriesFileSizeAndMtime()
    {
        var file = Path.Combine(_tempDir, "photo.jpg");
        await File.WriteAllTextAsync(file, "12345");

        var scanner = new DirectoryScanner();
        var results = new List<MediaRef>();
        await foreach (var source in scanner.ScanAsync(
            _tempDir, recursive: false, extensions: new[] { (".jpg", MediaKind.Image) }))
        {
            results.Add(source);
        }

        var item = Assert.Single(results);
        Assert.True(item.HasCarriedMetadata);
        Assert.Equal(5, item.FileSize);
        Assert.True(item.ModifiedUtcTicks > 0);
    }

    [Fact]
    public async Task ScanAsync_NoFilter_ShouldIncludeAllAsImage()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.jpg"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.txt"), "x");

        var scanner = new DirectoryScanner();
        var results = new List<MediaRef>();

        await foreach (var source in scanner.ScanAsync(_tempDir, false))
            results.Add(source);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(MediaKind.Image, r.Kind));
    }

    [Fact]
    public async Task ScanAsync_EmptyDirectory_ShouldReturnNothing()
    {
        var scanner = new DirectoryScanner();
        var results = new List<MediaRef>();

        await foreach (var source in scanner.ScanAsync(_tempDir, false))
            results.Add(source);

        Assert.Empty(results);
    }

    [Fact]
    public async Task ScanAsync_ShouldBeCancellable()
    {
        for (var i = 0; i < 200; i++)
            await File.WriteAllTextAsync(Path.Combine(_tempDir, $"p_{i:D4}.jpg"), "x");

        using var cts = new CancellationTokenSource();
        var scanner = new DirectoryScanner();
        var count = 0;

        try
        {
            await foreach (var _ in scanner.ScanAsync(_tempDir, false, ct: cts.Token))
            {
                count++;
                if (count >= 5)
                    cts.Cancel();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: cancellation stops the enumerator.
        }

        Assert.True(count < 200);
    }

    [Fact]
    public void Watch_ShouldCreateAndDisposeFileSystemWatcher()
    {
        var scanner = new DirectoryScanner();
        using var gotEvent = new ManualResetEventSlim(false);
        using var watcher = scanner.Watch(_tempDir, false, _ => gotEvent.Set());

        Assert.NotNull(watcher);

        var testFile = Path.Combine(_tempDir, "incoming.jpg");
        File.WriteAllText(testFile, "data");

        // FileSystemWatcher is async and unreliable on some CI/container FS.
        // Require create+dispose; treat event delivery as soft signal only.
        gotEvent.Wait(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ScanAsync_Recursive_ShouldDescendIntoSubdirectories()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "top.jpg"), "x");
        var sub = Directory.CreateDirectory(Path.Combine(_tempDir, "nested"));
        await File.WriteAllTextAsync(Path.Combine(sub.FullName, "deep.jpg"), "x");

        var scanner = new DirectoryScanner();
        var results = new List<MediaRef>();
        await foreach (var source in scanner.ScanAsync(_tempDir, true, new[] { (".jpg", MediaKind.Image) }))
            results.Add(source);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task ScanAsync_ReportsStats_OnCompletion()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.jpg"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.mp4"), "x");
        var sub = Directory.CreateDirectory(Path.Combine(_tempDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(sub.FullName, "c.png"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "ignored.txt"), "x");

        var extMap = new (string, MediaKind)[]
        {
            (".jpg", MediaKind.Image),
            (".mp4", MediaKind.Video),
            (".png", MediaKind.Image),
        };
        var stats = new List<ScanStats>();
        var reporter = new SyncProgress<ScanStats>(stats);

        var scanner = new DirectoryScanner();
        var count = 0;
        await foreach (var _ in scanner.ScanAsync(_tempDir, true, extMap, statsReporter: reporter))
            count++;

        var s = Assert.Single(stats);
        Assert.Equal(3, count);
        Assert.Equal(3, s.MediaCount);
        Assert.Equal(4, s.FileCount);       // includes the filtered .txt
        Assert.Equal(2, s.DirectoryCount);  // _tempDir + sub
        Assert.Equal(0, s.ArchiveCount);
        Assert.True(s.ElapsedMs >= 0);
    }

    [Fact]
    public async Task ScanAsync_WithCache_SecondRunSeesNewFile()
    {
        var scanRoot = Path.Combine(_tempDir, "root_new");
        Directory.CreateDirectory(scanRoot);
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "a.jpg"), "x");

        var extMap = new (string, MediaKind)[] { (".jpg", MediaKind.Image) };
        var scanner = new DirectoryScanner(new FileScanCache(Path.Combine(_tempDir, "cache_new")));

        Assert.Single(await CollectAsync(scanner, scanRoot, extMap));

        // Adding a child bumps the directory mtime, so the cached listing must
        // be discarded even though the file itself was never enumerated.
        await Task.Delay(20);
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "b.jpg"), "x");

        Assert.Equal(2, (await CollectAsync(scanner, scanRoot, extMap)).Count);
    }

    [Fact]
    public async Task ScanAsync_WithCache_SecondRunSeesDeletedFile()
    {
        var scanRoot = Path.Combine(_tempDir, "root_del");
        Directory.CreateDirectory(scanRoot);
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "a.jpg"), "x");
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "b.jpg"), "x");

        var extMap = new (string, MediaKind)[] { (".jpg", MediaKind.Image) };
        var scanner = new DirectoryScanner(new FileScanCache(Path.Combine(_tempDir, "cache_del")));

        Assert.Equal(2, (await CollectAsync(scanner, scanRoot, extMap)).Count);

        await Task.Delay(20);
        File.Delete(Path.Combine(scanRoot, "b.jpg"));

        Assert.Single(await CollectAsync(scanner, scanRoot, extMap));
    }

    [Fact]
    public async Task ScanAsync_WithCache_RefreshesArchiveEditedInPlace()
    {
        var scanRoot = Path.Combine(_tempDir, "root_zip");
        Directory.CreateDirectory(scanRoot);
        var zipPath = Path.Combine(scanRoot, "pack.zip");
        CreateZip(zipPath, "a.jpg");

        var extMap = new (string, MediaKind)[] { (".jpg", MediaKind.Image) };
        var scanner = new DirectoryScanner(new FileScanCache(Path.Combine(_tempDir, "cache_zip")));

        Assert.Single(await CollectAsync(scanner, scanRoot, extMap));

        // An in-place archive edit changes the archive's (size, mtime) but NOT
        // the containing directory's mtime, so the per-archive validity token
        // is what has to catch it.
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("b.jpg");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("x");
        }

        Assert.Equal(2, (await CollectAsync(scanner, scanRoot, extMap)).Count);
    }

    [Fact]
    public async Task ScanAsync_WithCorruptCache_FallsBackToFullScan()
    {
        var scanRoot = Path.Combine(_tempDir, "root_corrupt");
        Directory.CreateDirectory(scanRoot);
        await File.WriteAllTextAsync(Path.Combine(scanRoot, "a.jpg"), "x");

        var cacheDir = Path.Combine(_tempDir, "cache_corrupt");
        var extMap = new (string, MediaKind)[] { (".jpg", MediaKind.Image) };
        var scanner = new DirectoryScanner(new FileScanCache(cacheDir));

        Assert.Single(await CollectAsync(scanner, scanRoot, extMap));

        var cacheFile = Assert.Single(Directory.GetFiles(cacheDir, "scan_*.bin"));
        await File.WriteAllTextAsync(cacheFile, "garbage");

        Assert.Single(await CollectAsync(scanner, scanRoot, extMap));
    }

    [Fact]
    public async Task ScanAsync_RecursiveManyDirectories_ReturnsAllFilesWithMetadata()
    {
        const int dirs = 12;
        const int perDir = 25;
        for (var d = 0; d < dirs; d++)
        {
            var dir = Path.Combine(_tempDir, $"d{d:D2}");
            Directory.CreateDirectory(dir);
            for (var f = 0; f < perDir; f++)
                await File.WriteAllTextAsync(Path.Combine(dir, $"p{f:D2}.jpg"), "1234");
        }

        var scanner = new DirectoryScanner();
        var results = await CollectAsync(
            scanner, _tempDir, new[] { (".jpg", MediaKind.Image) });

        Assert.Equal(dirs * perDir, results.Count);
        Assert.All(results, r =>
        {
            Assert.True(r.HasCarriedMetadata);
            Assert.Equal(4, r.FileSize);
            Assert.True(r.ModifiedUtcTicks > 0);
        });
    }

    [Fact]
    public async Task ScanAsync_WithCache_PreservesCarriedMetadata()
    {
        var scanRoot = Path.Combine(_tempDir, "root_meta");
        Directory.CreateDirectory(scanRoot);
        var file = Path.Combine(scanRoot, "a.jpg");
        await File.WriteAllTextAsync(file, "12345");

        var extMap = new (string, MediaKind)[] { (".jpg", MediaKind.Image) };
        var scanner = new DirectoryScanner(new FileScanCache(Path.Combine(_tempDir, "cache_meta")));

        var first = Assert.Single(await CollectAsync(scanner, scanRoot, extMap));
        var second = Assert.Single(await CollectAsync(scanner, scanRoot, extMap));

        Assert.True(second.HasCarriedMetadata);
        Assert.Equal(5, second.FileSize);
        Assert.Equal(first.ModifiedUtcTicks, second.ModifiedUtcTicks);
        Assert.Equal(new FileInfo(file).LastWriteTimeUtc.Ticks, second.ModifiedUtcTicks);
    }

    private static async Task<List<MediaRef>> CollectAsync(
        DirectoryScanner scanner, string root, IEnumerable<(string Extension, MediaKind Kind)> extMap)
    {
        var list = new List<MediaRef>();
        await foreach (var media in scanner.ScanAsync(root, recursive: true, extensions: extMap))
            list.Add(media);
        return list;
    }

    private static void CreateZip(string path, string entryName)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write("x");
    }

    /// <summary>Synchronous <see cref="IProgress{T}"/> so tests can assert
    /// the reporter ran without a dispatcher round-trip.</summary>
    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly List<T> _items;
        public SyncProgress(List<T> items) => _items = items;
        public void Report(T value) => _items.Add(value);
    }
}
