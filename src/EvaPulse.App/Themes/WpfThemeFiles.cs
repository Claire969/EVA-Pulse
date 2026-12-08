using System;
using System.IO;
using System.Text;
using EvaPulse.Presentation.Themes;
using Microsoft.Win32;

namespace EvaPulse.App.Themes;

/// <summary>
/// r5.3 — theme files chosen by the user with the standard Windows dialogs. Reading is bounded (a large file is refused
/// before it is read); writing goes to a temporary file in the same folder, then replaces the target in one step. The
/// save dialog asks before overwriting an existing file.
/// </summary>
public sealed class WpfThemeFiles : IThemeFiles
{
    private const string Filter = "EVA Pulse theme (*.evatheme)|*.evatheme";

    public string? PickImport()
    {
        var dialog = new OpenFileDialog { Filter = Filter, Title = "Import a theme", CheckFileExists = true, Multiselect = false };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickExport(string suggestedFileName)
    {
        var dialog = new SaveFileDialog
        {
            Filter = Filter,
            Title = "Export the theme",
            FileName = suggestedFileName,
            DefaultExt = ThemeFile.Extension,
            AddExtension = true,
            OverwritePrompt = true,
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string ReadText(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (info.Length > maxBytes)
        {
            throw new InvalidDataException($"The file is larger than {maxBytes / 1024} KB: not a theme file.");
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > maxBytes)
        {
            throw new InvalidDataException($"The file is larger than {maxBytes / 1024} KB: not a theme file.");
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("The file is not UTF-8 text.");
        }
    }

    public void WriteText(string path, string text)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new IOException("No folder for this file.");
        var temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
