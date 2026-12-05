// Copyright (c) IcedPicViewer. All rights reserved.

using IcedPicViewer.Models;
using IcedPicViewer.Services.Implementations;

namespace IcedPicViewer.Core.Media;

/// <summary>
/// Copies one media source — a loose file or an archive entry — to a
/// caller-chosen destination path, byte-for-byte.
///
/// <para>
/// "Save as" must not re-encode: the destination is the same picture / video
/// the user was looking at, so the original bytes are copied as-is. For an
/// archive entry this means extracting the single entry, never rewriting the
/// archive.
/// </para>
///
/// <para>
/// The copy runs on the thread pool and refuses to overwrite the source
/// itself. For an archive entry the source is the archive path (the entry
/// lives inside it), so choosing the archive as the destination is rejected
/// too — otherwise the entry bytes would replace the whole archive.
/// </para>
/// </summary>
public static class MediaSaver
{
    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destinationPath"/>,
    /// overwriting an existing destination file.
    /// </summary>
    /// <param name="source">Loose file or archive entry to copy.</param>
    /// <param name="destinationPath">Chosen output path.</param>
    /// <param name="ct">Checked before the copy starts; the OS copy itself is not interruptible.</param>
    /// <exception cref="ArgumentException"><paramref name="destinationPath"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    /// The destination resolves to the source file (or the containing archive).
    /// </exception>
    /// <exception cref="FileNotFoundException">The source file / archive is missing.</exception>
    public static Task SaveAsAsync(
        MediaRef source,
        string destinationPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var destinationFullPath = Path.GetFullPath(destinationPath);
        var sourceFullPath = Path.GetFullPath(source.Path);
        if (string.Equals(sourceFullPath, destinationFullPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "源文件和目标文件相同，请选择其他位置或文件名。");
        }

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            if (source.IsInArchive)
            {
                if (!File.Exists(source.Path))
                {
                    throw new FileNotFoundException("压缩包不存在。", source.Path);
                }

                ArchiveHelper.ExtractEntryToFile(source.Path, source.ArchiveEntry!, destinationPath);
                return;
            }

            if (!File.Exists(source.Path))
            {
                throw new FileNotFoundException("源文件不存在。", source.Path);
            }

            // File.Copy (CopyFile) also carries the source's file times, so
            // the saved copy keeps the original modified date.
            File.Copy(source.Path, destinationPath, overwrite: true);
        }, ct);
    }
}
