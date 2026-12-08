namespace EvaPulse.Presentation.Themes;

/// <summary>r5.3 — files chosen by the user for theme import / export (standard Windows dialogs in the App layer).</summary>
public interface IThemeFiles
{
    /// <summary>Asks for a theme file to import; null when cancelled.</summary>
    string? PickImport();

    /// <summary>Asks where to export (the standard dialog confirms an overwrite); null when cancelled.</summary>
    string? PickExport(string suggestedFileName);

    /// <summary>Reads a chosen file as UTF-8 text, refusing anything larger than <paramref name="maxBytes"/>.</summary>
    string ReadText(string path, int maxBytes);

    /// <summary>Writes a chosen file (UTF-8, atomic replace).</summary>
    void WriteText(string path, string text);
}
