// Copyright (c) IcedPicViewer. All rights reserved.

using System.Diagnostics;
using System.IO;
using IcedPicViewer.Core.Text;
using IcedPicViewer.Services.Interfaces;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace IcedPicViewer.Services.Implementations;

public sealed class FileSavePickerService : IFileSavePickerService
{
    public async Task<string?> PickSavePathAsync(
        string title,
        string suggestedFileName,
        string? suggestedFolder,
        string extension,
        string commitButtonText)
    {
        // Get the main window to associate the picker with (required for WinUI 3 desktop).
        Window? mainWindow = null;
        try
        {
            mainWindow = App.MainWindow;
        }
        catch
        {
            // In unit test or headless environments, accessing App.MainWindow can throw.
        }

        if (mainWindow == null)
            return null;

        try
        {
            var normalizedExtension = NormalizeExtension(extension);
            var picker = new FileSavePicker(mainWindow.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = normalizedExtension.Length > 0
                    ? Path.GetFileNameWithoutExtension(suggestedFileName)
                    : suggestedFileName,
                Title = title,
                CommitButtonText = commitButtonText,
                ShowOverwritePrompt = true,
            };

            if (!string.IsNullOrEmpty(suggestedFolder) && Directory.Exists(suggestedFolder))
            {
                // Takes precedence over SuggestedStartLocation when it exists.
                picker.SuggestedFolder = suggestedFolder;
            }

            if (normalizedExtension.Length > 0)
            {
                picker.DefaultFileExtension = normalizedExtension;
                picker.FileTypeChoices.Add(
                    UiCopy.SaveAsFileType,
                    new List<string> { normalizedExtension });
            }
            // No extension -> leave FileTypeChoices empty; the picker then
            // offers "All Files" and the user may pick any name.

            var result = await picker.PickSaveFileAsync();
            return result?.Path;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"FileSavePickerService error: {ex}");
            return null;
        }
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return string.Empty;

        extension = extension.Trim();
        return extension.StartsWith('.') ? extension : "." + extension;
    }
}
