using EvaPulse.Core.Configuration;
using EvaPulse.Core.Settings;

namespace EvaPulse.Core.Tests.Settings;

/// <summary>In-memory file system with injectable failures.</summary>
internal sealed class FakeFileSystem : ISettingsFileSystem
{
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> WritableDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Exception? FailOnWrite { get; set; }

    public Exception? FailOnReplace { get; set; }

    public Exception? FailOnRead { get; set; }

    public bool FileExists(string path) => Files.ContainsKey(path);

    public long GetFileLength(string path) => Files[path].Length;

    public string ReadAllText(string path) => FailOnRead is { } e ? throw e : Files[path];

    public void WriteAllTextDurable(string path, string contents)
    {
        if (FailOnWrite is { } e)
        {
            throw e;
        }

        Files.Add(path, contents);
    }

    public void Replace(string source, string destination, string backup)
    {
        if (FailOnReplace is { } e)
        {
            throw e;
        }

        Files[backup] = Files[destination];
        Files[destination] = Files[source];
        Files.Remove(source);
    }

    public void Move(string source, string destination)
    {
        if (Files.ContainsKey(destination))
        {
            throw new IOException("Destination exists.");
        }

        Files[destination] = Files[source];
        Files.Remove(source);
    }

    public void Delete(string path) => Files.Remove(path);

    public void CreateDirectory(string path)
    {
    }

    public bool IsDirectoryWritable(string path) => WritableDirectories.Contains(path);
}

/// <summary>Safe persistence: atomic save, recovery, protection of unknown or newer files, write failures.</summary>
public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evapulse-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;

    public SettingsServiceTests()
    {
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, SettingsLocator.PortableFileName);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private SettingsService Service(bool canWrite = true) =>
        new(new SettingsLocation(_file, true, canWrite, "test"), new PhysicalSettingsFileSystem());

    // ----- Real file system ----------------------------------------------------------------------------

    [Fact]
    public void MissingFile_GivesDefaults_AndCreatesNothing()
    {
        var result = Service().Load();

        Assert.Equal(SettingsLoadStatus.NotFound, result.Status);
        Assert.Equal(new MonitoringSettings(), result.Settings);
        Assert.Empty(result.Messages);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        var settings = new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(100), SelectedAdapterId = "{abc}", SelectedAdapterName = "Ethernet" };
        var service = Service();
        service.Load();

        var saved = service.Save(settings);
        var loaded = Service().Load();

        Assert.True(saved.Success, saved.Message);
        Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
        Assert.Equal(settings, loaded.Settings);
    }

    [Fact]
    public void Save_IsAtomic_LeavesNoTemporaryFile_AndKeepsABackup()
    {
        var service = Service();
        service.Load();
        service.Save(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(500) });
        service.Save(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(1000) });

        Assert.Empty(Directory.GetFiles(_directory, "*.tmp-*"));
        Assert.Contains("\"icmpMs\": 500", File.ReadAllText(_file + ".bak"));
        Assert.Contains("\"icmpMs\": 1000", File.ReadAllText(_file));
    }

    [Fact]
    public void CorruptFile_IsNeverDestroyed()
    {
        File.WriteAllText(_file, "{ this is not json");
        var service = Service();

        var loaded = service.Load();
        Assert.Equal(SettingsLoadStatus.Corrupt, loaded.Status);
        Assert.Equal(new MonitoringSettings(), loaded.Settings);
        Assert.Contains("damaged", loaded.Messages[0]);
        Assert.Equal("{ this is not json", File.ReadAllText(_file)); // untouched by loading

        var saved = service.Save(new MonitoringSettings());

        Assert.True(saved.Success, saved.Message);
        var setAside = Assert.Single(Directory.GetFiles(_directory, "*.corrupt-*"));
        Assert.Equal("{ this is not json", File.ReadAllText(setAside));
        Assert.Equal(SettingsLoadStatus.Loaded, Service().Load().Status);
    }

    [Fact]
    public void OversizedFile_IsTreatedAsCorrupt()
    {
        File.WriteAllText(_file, "{\"x\":\"" + new string('a', (int)SettingsService.MaximumFileSize) + "\"}");

        Assert.Equal(SettingsLoadStatus.Corrupt, Service().Load().Status);
    }

    [Fact]
    public void InvalidValues_AreReported_AndReplacedByDefaults()
    {
        File.WriteAllText(_file, """{ "schemaVersion": 1, "intervals": { "icmpMs": 333 } }""");

        var loaded = Service().Load();

        Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(200), loaded.Settings.IcmpInterval);
        Assert.Single(loaded.Messages);
    }

    [Fact]
    public void NewerVersion_IsUsedButNeverOverwrittenSilently()
    {
        const string newer = """{ "schemaVersion": 99, "intervals": { "icmpMs": 500 }, "future": { "feature": true } }""";
        File.WriteAllText(_file, newer);
        var service = Service();

        var loaded = service.Load();
        var refused = service.Save(new MonitoringSettings());

        Assert.Equal(SettingsLoadStatus.NewerVersion, loaded.Status);
        Assert.True(loaded.IsReadOnly);
        Assert.Equal(TimeSpan.FromMilliseconds(500), loaded.Settings.IcmpInterval);
        Assert.False(refused.Success);
        Assert.Equal(newer, File.ReadAllText(_file));

        var confirmed = service.Save(new MonitoringSettings(), overwriteProtectedFile: true);
        Assert.True(confirmed.Success, confirmed.Message);
        Assert.Equal(newer, File.ReadAllText(_file + ".bak")); // still recoverable
    }

    [Fact]
    public void OlderFormat_IsMigrated_AndSavedInTheNewFormat()
    {
        File.WriteAllText(_file, """{ "intervals": { "icmpMs": 1000 } }""");
        var service = Service();

        var loaded = service.Load();
        service.Save(loaded.Settings);

        Assert.Equal(SettingsLoadStatus.Migrated, loaded.Status);
        Assert.Contains("\"schemaVersion\": 1", File.ReadAllText(_file));
        Assert.Equal(TimeSpan.FromMilliseconds(1000), Service().Load().Settings.IcmpInterval);
    }

    [Fact]
    public void UnknownFields_SurviveASave()
    {
        File.WriteAllText(_file, """{ "schemaVersion": 1, "ui": { "theme": "dark" } }""");
        var service = Service();
        service.Load();

        service.Save(new MonitoringSettings { AudibleAlertEnabled = true });

        Assert.Contains("\"theme\": \"dark\"", File.ReadAllText(_file));
    }

    [Fact]
    public void InvalidSettings_AreNotSaved()
    {
        var result = Service().Save(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(42) });

        Assert.False(result.Success);
        Assert.StartsWith("Settings not saved:", result.Message);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void ReadOnlyLocation_IsReportedClearly()
    {
        var result = Service(canWrite: false).Save(new MonitoringSettings());

        Assert.False(result.Success);
        Assert.Contains("this session only", result.Message);
    }

    // ----- Simulated failures -----------------------------------------------------------------------------

    private static (SettingsService Service, FakeFileSystem FileSystem, string Path) Fake(string? existing = null)
    {
        var fs = new FakeFileSystem();
        var path = System.IO.Path.Combine("C:", "Tools", SettingsLocator.PortableFileName);
        if (existing is not null)
        {
            fs.Files[path] = existing;
        }

        return (new SettingsService(new SettingsLocation(path, true, true, "test"), fs), fs, path);
    }

    [Fact]
    public void WriteFailure_IsReported_WithoutExceptionOrDamage()
    {
        var original = SettingsJson.Write(new MonitoringSettings());
        var (service, fs, path) = Fake(original);
        service.Load();
        fs.FailOnWrite = new UnauthorizedAccessException("Access is denied.");

        var result = service.Save(new MonitoringSettings { AudibleAlertEnabled = true });

        Assert.False(result.Success);
        Assert.Contains("Access is denied.", result.Message);
        Assert.Contains("this session only", result.Message);
        Assert.Equal(original, fs.Files[path]);
        Assert.Single(fs.Files);
    }

    [Fact]
    public void ReplaceFailure_RemovesTheTemporaryFile()
    {
        var original = SettingsJson.Write(new MonitoringSettings());
        var (service, fs, path) = Fake(original);
        service.Load();
        fs.FailOnReplace = new IOException("The file is in use.");

        var result = service.Save(new MonitoringSettings { AudibleAlertEnabled = true });

        Assert.False(result.Success);
        Assert.Equal(original, fs.Files[path]);
        Assert.Single(fs.Files); // no leftover temporary file
    }

    [Fact]
    public void UnreadableFile_IsProtected()
    {
        var (service, fs, path) = Fake("{}");
        fs.FailOnRead = new IOException("Locked by another process.");

        var loaded = service.Load();
        var refused = service.Save(new MonitoringSettings());

        Assert.Equal(SettingsLoadStatus.Unreadable, loaded.Status);
        Assert.True(loaded.IsReadOnly);
        Assert.Contains("Locked by another process.", loaded.Messages[0]);
        Assert.False(refused.Success);
        Assert.Equal("{}", fs.Files[path]);
    }
}

/// <summary>Where the settings file lives.</summary>
public class SettingsLocatorTests
{
    private static readonly string App = Path.Combine("D:", "EvaPulse");
    private static readonly string AppData = Path.Combine("C:", "Users", "User", "AppData", "Roaming");
    private static readonly string PortableFile = Path.Combine(App, SettingsLocator.PortableFileName);
    private static readonly string UserFile = Path.Combine(AppData, "Clearcomputing", "EVA Pulse", SettingsLocator.UserFileName);

    [Fact]
    public void WritableApplicationFolder_IsPortable()
    {
        var fs = new FakeFileSystem();
        fs.WritableDirectories.Add(App);

        var location = SettingsLocator.Resolve(App, AppData, fs);

        Assert.Equal(PortableFile, location.FilePath);
        Assert.True(location.IsPortable);
        Assert.True(location.CanWrite);
    }

    [Fact]
    public void ReadOnlyApplicationFolder_FallsBackToAppData_AndSaysWhy()
    {
        var location = SettingsLocator.Resolve(App, AppData, new FakeFileSystem());

        Assert.Equal(UserFile, location.FilePath);
        Assert.False(location.IsPortable);
        Assert.Contains("not writable", location.Reason);
    }

    [Fact]
    public void ExistingPortableFile_Wins_EvenOnReadOnlyMedia()
    {
        var fs = new FakeFileSystem();
        fs.Files[PortableFile] = "{}";
        fs.Files[UserFile] = "{}";

        var location = SettingsLocator.Resolve(App, AppData, fs);

        Assert.Equal(PortableFile, location.FilePath);
        Assert.False(location.CanWrite);
        Assert.Contains("read-only", location.Reason);
    }

    [Fact]
    public void ExistingUserFile_IsKept_WhenNoPortableFileExists()
    {
        var fs = new FakeFileSystem();
        fs.WritableDirectories.Add(App);
        fs.Files[UserFile] = "{}";

        Assert.Equal(UserFile, SettingsLocator.Resolve(App, AppData, fs).FilePath);
    }
}
