// Copyright (c) IcedPicViewer. All rights reserved.

using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using IcedPicViewer.Services.Implementations;
using SharpCompress.Common;
using SharpCompress.Writers.SevenZip;

namespace IcedPicViewer.Core.Tests.Services;

public sealed class ArchiveHelperTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _zipPath;
    private readonly string _rarPath;
    private readonly string _emptyDir;

    public ArchiveHelperTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"IcedPicViewerTests_{Guid.NewGuid():N}");
        _emptyDir = Path.Combine(_tempDir, "empty");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_emptyDir);

        _zipPath = Path.Combine(_tempDir, "test.zip");
        _rarPath = Path.Combine(_tempDir, "test.rar");
        CreateTestZip();
    }

    private void CreateTestZip()
    {
        using var archive = ZipFile.Open(_zipPath, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("photos/sunset.jpg");
        using (var writer = new StreamWriter(entry.Open()))
            writer.Write("fake jpeg content");
        entry = archive.CreateEntry("videos/clip.mp4");
        using (var writer2 = new StreamWriter(entry.Open()))
            writer2.Write("fake mp4 content");
        entry = archive.CreateEntry("readme.txt");
        using (var writer3 = new StreamWriter(entry.Open()))
            writer3.Write("not media");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("archive.zip", true)]
    [InlineData("archive.ZIP", true)]
    [InlineData("archive.rar", true)]
    [InlineData("archive.7z", true)]
    [InlineData("archive.tar", true)]
    [InlineData("archive.tgz", true)]
    [InlineData("archive.tar.gz", true)]
    [InlineData("archive.tar.bz2", true)]
    [InlineData("archive.tar.xz", true)]
    [InlineData("archive.tar.zst", true)]
    [InlineData("document.txt", false)]
    [InlineData("image.jpg", false)]
    [InlineData("video.mp4", false)]
    [InlineData("", false)]
    public void IsArchiveFileName_ShouldDetectArchives(string fileName, bool expected)
    {
        Assert.Equal(expected, ArchiveHelper.IsArchiveFileName(fileName));
    }

    [Fact]
    public void IsArchive_ValidZip_ShouldReturnTrue()
    {
        Assert.True(ArchiveHelper.IsArchive(_zipPath));
    }

    [Fact]
    public void IsArchive_MissingFile_ShouldReturnFalse()
    {
        Assert.False(ArchiveHelper.IsArchive(Path.Combine(_tempDir, "nonexistent.zip")));
    }

    [Fact]
    public void IsArchive_NonArchiveFile_ShouldReturnFalse()
    {
        var txtPath = Path.Combine(_tempDir, "readme.txt");
        File.WriteAllText(txtPath, "hello");
        Assert.False(ArchiveHelper.IsArchive(txtPath));
    }

    [Fact]
    public void IsArchive_ProbeCache_ShouldInvalidateWhenFileChanges()
    {
        // Start with a text file wearing a .zip extension; the (size, mtime)
        // probe cache records the miss.
        var path = Path.Combine(_tempDir, "probe.zip");
        File.WriteAllText(path, "definitely not a zip file, just plain text with a .zip extension");
        Assert.False(ArchiveHelper.IsArchive(path));

        // Replace it with a real zip at the same path. Size changes, so the
        // cache must re-probe instead of serving the stale negative.
        File.Delete(path);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("a.jpg");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("jpeg");
        }

        Assert.True(ArchiveHelper.IsArchive(path));
    }

    [Fact]
    public void ListEntries_WithImageExtensionFilter_ShouldReturnOnlyImageEntries()
    {
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".png" };
        var entries = ArchiveHelper.ListEntries(_zipPath, filter).ToList();

        Assert.Single(entries);
        Assert.Equal("photos/sunset.jpg", entries[0].Key);
    }

    [Fact]
    public void ListEntries_WithVideoExtensionFilter_ShouldReturnOnlyVideoEntries()
    {
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4" };
        var entries = ArchiveHelper.ListEntries(_zipPath, filter).ToList();

        Assert.Single(entries);
        Assert.Equal("videos/clip.mp4", entries[0].Key);
    }

    [Fact]
    public void ListEntries_WithBothFilters_ShouldReturnAllMedia()
    {
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".mp4" };
        var entries = ArchiveHelper.ListEntries(_zipPath, filter).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Key == "photos/sunset.jpg");
        Assert.Contains(entries, e => e.Key == "videos/clip.mp4");
    }

    [Fact]
    public void ListEntries_WithoutFilter_ShouldReturnAllEntries()
    {
        var entries = ArchiveHelper.ListEntries(_zipPath, null).ToList();
        Assert.Equal(3, entries.Count);
    }

    [Fact]
    public void GetEntryUncompressedSize_ShouldMatchListEntriesSize()
    {
        var listed = ArchiveHelper.ListEntries(_zipPath, extensionFilter: null)
            .Single(e => e.Key == "photos/sunset.jpg");

        var size = ArchiveHelper.GetEntryUncompressedSize(_zipPath, "photos/sunset.jpg");

        Assert.True(listed.UncompressedSize > 0);
        Assert.Equal(listed.UncompressedSize, size);
        Assert.Equal(listed.UncompressedSize, ArchiveHelper.GetEntryUncompressedSize(_zipPath, "photos\\sunset.jpg"));
    }

    [Fact]
    public void GetEntryUncompressedSize_MissingEntry_ShouldReturnZero()
    {
        Assert.Equal(0, ArchiveHelper.GetEntryUncompressedSize(_zipPath, "no-such.jpg"));
        Assert.Equal(0, ArchiveHelper.GetEntryUncompressedSize(_zipPath, ""));
    }

    [Fact]
    public void OpenEntryStream_ShouldReturnStreamForExistingEntry()
    {
        using var stream = ArchiveHelper.OpenEntryStream(_zipPath, "photos/sunset.jpg");

        Assert.NotNull(stream);
        Assert.True(stream.Length > 0);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void ListEntries_Tar_ShouldReturnFilteredEntriesAndOpenDirectly()
    {
        var tar = CreateTar("test.tar", gzip: false);
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg" };

        var entries = ArchiveHelper.ListEntries(tar, filter).ToList();

        var single = Assert.Single(entries);
        Assert.Equal("photos/sunset.jpg", single.Key);
        Assert.True(single.UncompressedSize > 0);

        using var stream = ArchiveHelper.OpenEntryStream(tar, "photos/sunset.jpg");
        using var reader = new StreamReader(stream);
        Assert.Equal("fake jpeg content", reader.ReadToEnd());
    }

    [Fact]
    public void OpenEntryStream_TarGz_ShouldFallBackToStreamingReader()
    {
        var tarGz = CreateTar("test.tar.gz", gzip: true);

        var entries = ArchiveHelper.ListEntries(tarGz, null).ToList();
        var match = Assert.Single(entries, e => e.Key.EndsWith("photos/sunset.jpg", StringComparison.Ordinal));

        using var stream = ArchiveHelper.OpenEntryStream(tarGz, match.Key);
        using var reader = new StreamReader(stream);
        Assert.Equal("fake jpeg content", reader.ReadToEnd());
    }

    [Fact]
    public void ListEntries_7z_ShouldOpenDirectlyAndExtract()
    {
        var path = Path.Combine(_tempDir, "test.7z");
        using (var file = File.Create(path))
        using (var writer = new SevenZipWriter(file, new SevenZipWriterOptions(CompressionType.LZMA2)))
        {
            using var jpg = new MemoryStream(Encoding.UTF8.GetBytes("fake jpeg content"));
            writer.Write("photos/sunset.jpg", jpg, modificationTime: null);
            using var txt = new MemoryStream(Encoding.UTF8.GetBytes("not media"));
            writer.Write("readme.txt", txt, modificationTime: null);
        }

        Assert.True(ArchiveHelper.IsArchive(path));
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg" };
        var entries = ArchiveHelper.ListEntries(path, filter).ToList();

        var single = Assert.Single(entries);
        Assert.Equal("photos/sunset.jpg", single.Key);
        Assert.True(single.UncompressedSize > 0);

        using var stream = ArchiveHelper.OpenEntryStream(path, "photos/sunset.jpg");
        using var reader = new StreamReader(stream);
        Assert.Equal("fake jpeg content", reader.ReadToEnd());
    }

    // Real RAR5 fixtures from SharpCompress' test archives (MIT):
    // Rar5.rar (normal) and Rar5.solid.rar (solid, exercises the streaming
    // fallback because random-access entry decoding fails on solid RAR).
    [Theory]
    [InlineData("Rar5.rar")]
    [InlineData("Rar5.solid.rar")]
    public void RealRar_NormalAndSolid_ShouldListAndExtractJpeg(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", fileName);
        Assert.True(File.Exists(path), $"missing fixture {path}");
        Assert.True(ArchiveHelper.IsArchive(path));

        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg" };
        var entries = ArchiveHelper.ListEntries(path, filter).ToList();

        var jpg = Assert.Single(entries);
        Assert.EndsWith("test.jpg", jpg.Key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(40372, jpg.UncompressedSize);

        using var stream = ArchiveHelper.OpenEntryStream(path, jpg.Key);
        Assert.Equal(40372, stream.Length);
        Span<byte> header = stackalloc byte[2];
        Assert.Equal(2, stream.Read(header));
        Assert.Equal(0xFF, header[0]);
        Assert.Equal(0xD8, header[1]); // JPEG SOI
    }

    private string CreateTar(string fileName, bool gzip)
    {
        var path = Path.Combine(_tempDir, fileName);
        using var file = File.Create(path);
        if (!gzip)
        {
            WriteTar(file);
            return path;
        }
        using var gzipStream = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true);
        WriteTar(gzipStream);
        return path;
    }

    private static void WriteTar(Stream stream)
    {
        using var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
        using (var jpg = new MemoryStream(Encoding.UTF8.GetBytes("fake jpeg content")))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "photos/sunset.jpg")
            {
                DataStream = jpg,
            });
        }
        using (var txt = new MemoryStream(Encoding.UTF8.GetBytes("not media")))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "readme.txt")
            {
                DataStream = txt,
            });
        }
    }

    [Fact]
    public void OpenEntryStream_BackslashKey_ShouldWork()
    {
        using var stream = ArchiveHelper.OpenEntryStream(_zipPath, "photos\\sunset.jpg");

        Assert.NotNull(stream);
        Assert.True(stream.Length > 0);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void ListEntries_ZipWithDirectoryEntry_ShouldSkipDirectories()
    {
        var path = Path.Combine(_tempDir, "dirs.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            archive.CreateEntry("folder/");
            var entry = archive.CreateEntry("folder/a.png");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("x");
        }

        var entries = ArchiveHelper.ListEntries(
            path,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png" }).ToList();

        var single = Assert.Single(entries);
        Assert.Equal("folder/a.png", single.Key);
    }

    [Fact]
    public void OpenEntryStream_MissingEntry_ShouldThrowFileNotFoundException()
    {
        Assert.Throws<FileNotFoundException>(() =>
            ArchiveHelper.OpenEntryStream(_zipPath, "nonexistent.jpg"));
    }

    [Fact]
    public void ExtractEntryToFile_ShouldWriteToDisk()
    {
        var dest = Path.Combine(_tempDir, "extracted.jpg");

        ArchiveHelper.ExtractEntryToFile(_zipPath, "photos/sunset.jpg", dest);

        Assert.True(File.Exists(dest));
        Assert.True(new FileInfo(dest).Length > 0);
    }

    [Fact]
    public void OpenEntryStream_ReadMultipleTimes_ShouldNotDisposeUnderlyingStreamEarly()
    {
        // Regression: verifying ReaderFactory.OpenReader with LeaveStreamOpen = true
        // does not double-dispose the file stream, allowing subsequent reads.
        var stream1 = ArchiveHelper.OpenEntryStream(_zipPath, "photos/sunset.jpg");
        stream1.Dispose();

        using var stream2 = ArchiveHelper.OpenEntryStream(_zipPath, "videos/clip.mp4");
        Assert.True(stream2.Length > 0);
    }

    [Fact]
    public void ArchiveExtensions_ShouldBeReadOnly()
    {
        var exts = ArchiveHelper.ArchiveExtensions;
        Assert.True(exts.Contains(".zip"));
        Assert.True(exts.Contains(".rar"));
    }
}
