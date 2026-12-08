using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EvaPulse.Core.Configuration;

namespace EvaPulse.Core.Settings;

/// <summary>What happened when the settings were loaded.</summary>
public enum SettingsLoadStatus
{
    /// <summary>File read; see warnings for individual fields that were ignored.</summary>
    Loaded,

    /// <summary>No file yet: defaults. Nothing is written until the user saves.</summary>
    NotFound,

    /// <summary>Older format converted in memory; written in the new format on the next save.</summary>
    Migrated,

    /// <summary>Not valid JSON: defaults. The file is kept untouched and set aside before the next save.</summary>
    Corrupt,

    /// <summary>Written by a newer EVA Pulse: known fields used, file protected from overwriting.</summary>
    NewerVersion,

    /// <summary>The file exists but could not be read (permissions, lock): defaults, file protected from overwriting.</summary>
    Unreadable,
}

/// <summary>Result of <see cref="SettingsService.Load"/>.</summary>
/// <param name="Settings">Settings to use (always valid).</param>
/// <param name="Status">What happened.</param>
/// <param name="Messages">Plain-English lines for the user (empty when all is well).</param>
/// <param name="IsReadOnly">True when saving would overwrite a file we could not fully understand.</param>
public sealed record SettingsLoadResult(MonitoringSettings Settings, SettingsLoadStatus Status, IReadOnlyList<string> Messages, bool IsReadOnly);

/// <summary>Result of <see cref="SettingsService.Save"/>. Saving never throws.</summary>
/// <param name="Success">The file now contains the settings.</param>
/// <param name="Message">Plain-English outcome for the user.</param>
public sealed record SettingsSaveResult(bool Success, string Message);

/// <summary>
/// Loads and saves <see cref="MonitoringSettings"/> as versioned JSON. UI-independent and thread-safe.
/// </summary>
/// <remarks>
/// Safety rules:
/// <list type="bullet">
/// <item><b>Atomic save</b>: write a temporary file in the same folder, flush it to disk, then replace the
/// old file in one operation (the previous version is kept as <c>.bak</c>). A crash never leaves a half-written file.</item>
/// <item><b>No silent destructive overwrite</b>: a corrupt file is renamed <c>.corrupt-yyyyMMdd-HHmmss</c> before
/// the first save; a file from a newer version, or one that could not be read, is not overwritten unless the
/// caller explicitly asks.</item>
/// <item><b>Graceful recovery</b>: missing, corrupt or partly invalid files give valid settings plus clear messages.</item>
/// <item>Unknown fields are preserved. No registry, no admin rights, no credentials.</item>
/// </list>
/// </remarks>
public sealed class SettingsService
{
    /// <summary>Settings files are small; anything larger is not a settings file.</summary>
    public const long MaximumFileSize = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly ISettingsFileSystem _fileSystem;
    private readonly TimeProvider _time;
    private JsonObject? _loadedRoot;
    private SettingsLoadStatus _lastStatus = SettingsLoadStatus.NotFound;
    private bool _protected;

    // Sections owned by other parts of the application ("workspace", "accessPoints"), written with the
    // monitoring settings but independent of them.
    private readonly Dictionary<string, JsonNode?> _sections = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>Top-level names used by the monitoring settings themselves; not usable as extra sections.</summary>
    private static readonly HashSet<string> ReservedSections = new(StringComparer.Ordinal)
    {
        "schemaVersion", "adapter", "targets", "intervals", "probes", "display", "diagnostics", "alerts", "publicIp",
    };

    public SettingsService(SettingsLocation location, ISettingsFileSystem fileSystem, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(fileSystem);
        Location = location;
        _fileSystem = fileSystem;
        _time = time ?? TimeProvider.System;
    }

    public SettingsLocation Location { get; }

    private string FilePath => Location.FilePath;

    public SettingsLoadResult Load()
    {
        lock (_gate)
        {
            _loadedRoot = null;
            _protected = false;
            _sections.Clear();

            if (!_fileSystem.FileExists(FilePath))
            {
                _lastStatus = SettingsLoadStatus.NotFound;
                return new SettingsLoadResult(new MonitoringSettings(), SettingsLoadStatus.NotFound, [], false);
            }

            string json;
            try
            {
                if (_fileSystem.GetFileLength(FilePath) > MaximumFileSize)
                {
                    return Corrupt("The settings file is too large to be a settings file.");
                }

                json = _fileSystem.ReadAllText(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _lastStatus = SettingsLoadStatus.Unreadable;
                _protected = true;
                return new SettingsLoadResult(new MonitoringSettings(), SettingsLoadStatus.Unreadable,
                    [$"The settings file could not be read ({ex.Message}). Default settings are used and the file will not be overwritten."],
                    true);
            }

            SettingsDocument document;
            try
            {
                document = SettingsJson.Read(json);
            }
            catch (JsonException)
            {
                return Corrupt("The settings file is damaged (not valid JSON).");
            }

            _loadedRoot = document.Root;
            var messages = new List<string>(document.Warnings);

            if (document.SchemaVersion > SettingsJson.CurrentSchemaVersion)
            {
                _lastStatus = SettingsLoadStatus.NewerVersion;
                _protected = true;
                messages.Insert(0,
                    $"These settings were saved by a newer EVA Pulse (format {document.SchemaVersion}). " +
                    "Known values are used; the file will not be overwritten unless you confirm.");
                return new SettingsLoadResult(document.Settings, SettingsLoadStatus.NewerVersion, messages, true);
            }

            if (document.SchemaVersion < SettingsJson.CurrentSchemaVersion)
            {
                _lastStatus = SettingsLoadStatus.Migrated;
                messages.Insert(0, $"Settings converted from format {document.SchemaVersion} to {SettingsJson.CurrentSchemaVersion}; they will be saved in the new format.");
                return new SettingsLoadResult(document.Settings, SettingsLoadStatus.Migrated, messages, false);
            }

            _lastStatus = SettingsLoadStatus.Loaded;
            return new SettingsLoadResult(document.Settings, SettingsLoadStatus.Loaded, messages, false);
        }
    }

    /// <summary>
    /// Saves atomically. Refuses invalid settings, read-only locations, and — unless
    /// <paramref name="overwriteProtectedFile"/> is true — files from a newer version or that could not be read.
    /// </summary>
    public SettingsSaveResult Save(MonitoringSettings settings, bool overwriteProtectedFile = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            return new SettingsSaveResult(false, "Settings not saved: " + string.Join(" ", errors));
        }

        lock (_gate)
        {
            if (!Location.CanWrite)
            {
                return new SettingsSaveResult(false, "Settings not saved: the settings folder is read-only. Changes apply to this session only.");
            }

            if (_protected && !overwriteProtectedFile)
            {
                return new SettingsSaveResult(false,
                    "Settings not saved: the existing file was written by a newer EVA Pulse or could not be read. Confirm to overwrite it.");
            }

            var directory = Path.GetDirectoryName(FilePath)!;
            var temp = Path.Combine(directory, $"{Path.GetFileName(FilePath)}.tmp-{Guid.NewGuid():N}");
            try
            {
                _fileSystem.CreateDirectory(directory);

                if (_lastStatus == SettingsLoadStatus.Corrupt && _fileSystem.FileExists(FilePath))
                {
                    // Never destroy a file we could not read: set it aside first.
                    _fileSystem.Move(FilePath, CorruptCopyPath());
                }

                var json = WithSections(SettingsJson.Write(settings, _protected ? null : _loadedRoot));
                _fileSystem.WriteAllTextDurable(temp, json);

                if (_fileSystem.FileExists(FilePath))
                {
                    _fileSystem.Replace(temp, FilePath, FilePath + ".bak");
                }
                else
                {
                    _fileSystem.Move(temp, FilePath);
                }

                _loadedRoot = JsonNode.Parse(json) as JsonObject;
                _lastStatus = SettingsLoadStatus.Loaded;
                _protected = false;
                return new SettingsSaveResult(true, $"Settings saved to {FilePath}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp);
                return new SettingsSaveResult(false,
                    $"Settings could not be saved to {FilePath} ({ex.Message}). Changes apply to this session only.");
            }
        }
    }

    /// <summary>
    /// A copy of an extra top-level section (for example "workspace"), from the last save request or the
    /// loaded file; null when absent. Never the section of a damaged file.
    /// </summary>
    public JsonNode? ReadSection(string name)
    {
        CheckSectionName(name);
        lock (_gate)
        {
            return _sections.TryGetValue(name, out var pending)
                ? pending?.DeepClone()
                : _loadedRoot?[name]?.DeepClone();
        }
    }

    /// <summary>
    /// Replaces one extra section and saves the file with <paramref name="current"/> unchanged. Same safety
    /// rules as <see cref="Save"/>. The section is kept in memory even when saving fails, and written with
    /// the next successful save.
    /// </summary>
    public SettingsSaveResult SaveSection(MonitoringSettings current, string name, JsonNode? value, bool overwriteProtectedFile = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        CheckSectionName(name);
        lock (_gate)
        {
            _sections[name] = value?.DeepClone();
        }

        return Save(current, overwriteProtectedFile);
    }

    private static void CheckSectionName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (ReservedSections.Contains(name))
        {
            throw new ArgumentException($"\"{name}\" belongs to the monitoring settings.", nameof(name));
        }
    }

    private string WithSections(string json)
    {
        if (_sections.Count == 0)
        {
            return json;
        }

        var root = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        foreach (var (name, value) in _sections)
        {
            root[name] = value?.DeepClone();
        }

        return root.ToJsonString(IndentedJson);
    }

    private SettingsLoadResult Corrupt(string reason)
    {
        _lastStatus = SettingsLoadStatus.Corrupt;
        return new SettingsLoadResult(new MonitoringSettings(), SettingsLoadStatus.Corrupt,
            [$"{reason} Default settings are used. The damaged file is kept and will be renamed when settings are saved."],
            false);
    }

    /// <summary>
    /// Phase 6.2.2: saves the monitoring settings and several extra sections in ONE atomic write (configuration restore
    /// / reset). When the save fails, the previous in-memory sections are put back, so nothing is half-applied.
    /// </summary>
    public SettingsSaveResult SaveWithSections(MonitoringSettings settings, IReadOnlyDictionary<string, JsonNode?> sections, bool overwriteProtectedFile = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sections);
        var previous = new Dictionary<string, (bool Had, JsonNode? Value)>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var (name, value) in sections)
            {
                CheckSectionName(name);
                previous[name] = _sections.TryGetValue(name, out var old) ? (true, old) : (false, null);
                _sections[name] = value?.DeepClone();
            }
        }

        var result = Save(settings, overwriteProtectedFile);
        if (!result.Success)
        {
            lock (_gate)
            {
                foreach (var (name, (had, value)) in previous)
                {
                    if (had)
                    {
                        _sections[name] = value;
                    }
                    else
                    {
                        _sections.Remove(name);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Phase 6.2.2: copies the current settings file next to it ("&lt;file&gt;.&lt;label&gt;-&lt;time&gt;") before a
    /// configuration restore or reset. Returns the copy's path, null when there is no file yet.
    /// </summary>
    /// <exception cref="IOException">The copy could not be written (the caller then changes nothing).</exception>
    public string? SaveBackupCopy(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        lock (_gate)
        {
            if (!_fileSystem.FileExists(FilePath))
            {
                return null;
            }

            var stamp = _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var path = $"{FilePath}.{label}-{stamp}";
            for (var n = 2; _fileSystem.FileExists(path); n++)
            {
                path = $"{FilePath}.{label}-{stamp}-{n}";
            }

            try
            {
                _fileSystem.WriteAllTextDurable(path, _fileSystem.ReadAllText(FilePath));
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException(ex.Message, ex);
            }

            return path;
        }
    }

    private string CorruptCopyPath()
    {
        var stamp = _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = $"{FilePath}.corrupt-{stamp}";
        for (var n = 2; _fileSystem.FileExists(path); n++)
        {
            path = $"{FilePath}.corrupt-{stamp}-{n}";
        }

        return path;
    }

    private void TryDelete(string path)
    {
        try
        {
            if (_fileSystem.FileExists(path))
            {
                _fileSystem.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temporary file is harmless and never read.
        }
    }
}
