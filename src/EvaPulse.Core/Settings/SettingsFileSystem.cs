namespace EvaPulse.Core.Settings;

/// <summary>File operations used by the settings store (an interface so tests can simulate failures).</summary>
public interface ISettingsFileSystem
{
    bool FileExists(string path);

    long GetFileLength(string path);

    string ReadAllText(string path);

    /// <summary>Writes a new file and flushes it to disk before returning.</summary>
    void WriteAllTextDurable(string path, string contents);

    /// <summary>Atomically replaces <paramref name="destination"/> with <paramref name="source"/>, keeping the old file as <paramref name="backup"/>.</summary>
    void Replace(string source, string destination, string backup);

    void Move(string source, string destination);

    void Delete(string path);

    void CreateDirectory(string path);

    /// <summary>True when a file can be created in the folder (checked without leaving anything behind).</summary>
    bool IsDirectoryWritable(string path);
}

/// <summary>Real file system (System.IO only; no Windows-specific API).</summary>
public sealed class PhysicalSettingsFileSystem : ISettingsFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllTextDurable(string path, string contents)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true))
        {
            writer.Write(contents);
        }

        stream.Flush(flushToDisk: true);
    }

    public void Replace(string source, string destination, string backup) =>
        File.Replace(source, destination, backup, ignoreMetadataErrors: true);

    public void Move(string source, string destination) => File.Move(source, destination, overwrite: false);

    public void Delete(string path) => File.Delete(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public bool IsDirectoryWritable(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            var probe = Path.Combine(path, $".evapulse-write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Where the settings file lives, and why.</summary>
/// <param name="FilePath">Full path of the settings file.</param>
/// <param name="IsPortable">True when stored next to EvaPulse.exe.</param>
/// <param name="CanWrite">False when the folder is read-only: changes apply to this session only.</param>
/// <param name="Reason">Plain-English explanation shown in Settings.</param>
public sealed record SettingsLocation(string FilePath, bool IsPortable, bool CanWrite, string Reason);

/// <summary>
/// Chooses the settings file. Portable first: EVA Pulse is a portable tool, so settings travel with
/// the executable whenever its folder is writable. Explicit, documented fallback to the user's
/// AppData folder otherwise. Never the registry, never admin rights.
/// </summary>
public static class SettingsLocator
{
    public const string PortableFileName = "EvaPulse.settings.json";
    public const string UserFileName = "settings.json";

    /// <param name="applicationDirectory">Folder containing EvaPulse.exe.</param>
    /// <param name="userDataDirectory">%APPDATA% (Environment.SpecialFolder.ApplicationData).</param>
    /// <param name="fileSystem">File operations.</param>
    public static SettingsLocation Resolve(string applicationDirectory, string userDataDirectory, ISettingsFileSystem fileSystem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataDirectory);
        ArgumentNullException.ThrowIfNull(fileSystem);

        var portable = Path.Combine(applicationDirectory, PortableFileName);
        var userFolder = Path.Combine(userDataDirectory, "Clearcomputing", "EVA Pulse");
        var user = Path.Combine(userFolder, UserFileName);
        var appWritable = fileSystem.IsDirectoryWritable(applicationDirectory);

        // 1. An existing portable file always wins (settings travel with the executable).
        if (fileSystem.FileExists(portable))
        {
            return appWritable
                ? new SettingsLocation(portable, true, true, "Portable: settings are stored next to EvaPulse.exe.")
                : new SettingsLocation(portable, true, false,
                    "Portable settings found next to EvaPulse.exe, but that folder is read-only: changes apply to this session only.");
        }

        // 2. An existing per-user file (e.g. the executable was previously in a read-only folder).
        if (fileSystem.FileExists(user))
        {
            return new SettingsLocation(user, false, true, "Settings are stored in your user profile (AppData).");
        }

        // 3. New settings: next to the executable when possible...
        if (appWritable)
        {
            return new SettingsLocation(portable, true, true, "Portable: settings are stored next to EvaPulse.exe.");
        }

        // 4. ...otherwise the documented fallback.
        return new SettingsLocation(user, false, true,
            "The EvaPulse.exe folder is not writable, so settings are stored in your user profile (AppData).");
    }

    /// <summary>Resolves using the running executable's folder and the current user's AppData.</summary>
    public static SettingsLocation ResolveDefault(ISettingsFileSystem fileSystem) =>
        Resolve(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), fileSystem);
}
