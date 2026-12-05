// Copyright (c) IcedPicViewer. All rights reserved.

using System.IO.Compression;
using IcedPicViewer.Core.Media;
using IcedPicViewer.Models;

namespace IcedPicViewer.Core.Tests.Media;

public sealed class MediaSaverTests : IDisposable
{
    private readonly string _dir;

    public MediaSaverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "IcedPicViewer.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup, same convention as VideoFrameExtractorTests.
        }
    }

    [Fact]
    public async Task SaveAsAsync_LooseFile_CopiesOriginalBytes()
    {
        var source = Path.Combine(_dir, "source.bin");
        var payload = MakePayload(4096);
        await File.WriteAllBytesAsync(source, payload);
        var destination = Path.Combine(_dir, "copy.bin");

        await MediaSaver.SaveAsAsync(MediaRef.FromFile(source), destination);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.True(File.Exists(source), "the source file must remain untouched");
    }

    [Fact]
    public async Task SaveAsAsync_ArchiveEntry_ExtractsOnlyThatEntry()
    {
        var archivePath = Path.Combine(_dir, "pack.zip");
        var wanted = MakePayload(1024);
        var other = MakePayload(2048);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "photos/wanted.bin", wanted);
            WriteEntry(archive, "photos/other.bin", other);
        }

        var destination = Path.Combine(_dir, "wanted.bin");
        await MediaSaver.SaveAsAsync(
            MediaRef.FromArchive(archivePath, "photos/wanted.bin"),
            destination);

        Assert.Equal(wanted, await File.ReadAllBytesAsync(destination));
        Assert.True(File.Exists(archivePath), "the containing archive must remain untouched");
    }

    [Fact]
    public async Task SaveAsAsync_OverwritesExistingDestination()
    {
        var source = Path.Combine(_dir, "source.bin");
        var payload = MakePayload(512);
        await File.WriteAllBytesAsync(source, payload);
        var destination = Path.Combine(_dir, "copy.bin");
        await File.WriteAllBytesAsync(destination, new byte[] { 9, 9, 9 });

        await MediaSaver.SaveAsAsync(MediaRef.FromFile(source), destination);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task SaveAsAsync_DestinationIsSource_Throws()
    {
        var source = Path.Combine(_dir, "source.bin");
        await File.WriteAllBytesAsync(source, MakePayload(64));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MediaSaver.SaveAsAsync(MediaRef.FromFile(source), source));

        Assert.Contains("相同", ex.Message);
    }

    [Fact]
    public async Task SaveAsAsync_ArchiveEntryOntoArchive_Throws()
    {
        var archivePath = Path.Combine(_dir, "pack.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "a.bin", MakePayload(64));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => MediaSaver.SaveAsAsync(
                MediaRef.FromArchive(archivePath, "a.bin"),
                archivePath));
    }

    [Fact]
    public async Task SaveAsAsync_MissingSource_Throws()
    {
        var missing = Path.Combine(_dir, "missing.jpg");
        var destination = Path.Combine(_dir, "copy.jpg");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => MediaSaver.SaveAsAsync(MediaRef.FromFile(missing), destination));
    }

    private static byte[] MakePayload(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 31 + 7);
        }
        return bytes;
    }

    private static void WriteEntry(ZipArchive archive, string key, byte[] bytes)
    {
        var entry = archive.CreateEntry(key);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }
}
