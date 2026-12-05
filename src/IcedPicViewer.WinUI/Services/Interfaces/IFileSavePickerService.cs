// Copyright (c) IcedPicViewer. All rights reserved.

namespace IcedPicViewer.Services.Interfaces;

/// <summary>
/// Lets the user pick a destination path with the modern Windows App SDK
/// save picker. The picker is the only platform-specific part of "另存为";
/// the actual byte copy lives in Core <c>MediaSaver</c>.
/// </summary>
public interface IFileSavePickerService
{
    /// <summary>
    /// Shows the save picker with the source file name / folder pre-filled.
    /// </summary>
    /// <param name="title">Picker title, e.g. "另存为".</param>
    /// <param name="suggestedFileName">Source file name including its extension.</param>
    /// <param name="suggestedFolder">Folder to open in, or null for the library default.</param>
    /// <param name="extension">Source extension including the dot; empty means "all files".</param>
    /// <param name="commitButtonText">Commit-button caption, e.g. "保存".</param>
    /// <returns>The chosen path, or null when cancelled / unavailable.</returns>
    Task<string?> PickSavePathAsync(
        string title,
        string suggestedFileName,
        string? suggestedFolder,
        string extension,
        string commitButtonText);
}
