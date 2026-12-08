using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EvaPulse.Core.Settings;

namespace EvaPulse.Core.AccessPoints;

/// <summary>One IEEE Registration Authority public listing.</summary>
/// <param name="FileName">Local file name ("oui.csv").</param>
/// <param name="Registry">Value expected in the "Registry" column ("MA-L").</param>
/// <param name="Url">Official download address.</param>
/// <param name="MinimumRows">Fewer valid rows than this means a truncated or wrong file.</param>
public sealed record IeeeVendorFile(string FileName, string Registry, Uri Url, int MinimumRows);

/// <summary>Result of checking one listing.</summary>
/// <param name="IsValid">True when the header, registry column and row count are as expected.</param>
/// <param name="Rows">Valid data rows.</param>
/// <param name="Problem">Plain-English reason when invalid.</param>
public sealed record VendorFileCheck(bool IsValid, int Rows, string? Problem);

/// <summary>Downloads one file (HTTPS GET only; nothing about the user's network is sent).</summary>
public interface IVendorFileDownloader
{
    /// <summary>Downloads <paramref name="source"/> into <paramref name="destinationPath"/> (created or overwritten).</summary>
    /// <param name="source">Official IEEE address.</param>
    /// <param name="destinationPath">Temporary file to write.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    Task DownloadAsync(Uri source, string destinationPath, CancellationToken cancellationToken);
}

/// <summary>The manufacturer database on disk (implemented by <see cref="MacVendorStore"/>; faked in tests).</summary>
public interface IMacVendorStore
{
    /// <summary>Folder used first (next to EvaPulse.exe).</summary>
    string PrimaryDirectory { get; }

    /// <summary>Reads and validates the installed listings. Never downloads, never throws.</summary>
    VendorDataResult Load();

    /// <summary>Downloads, validates and installs the official listings; existing data is kept on failure.</summary>
    /// <param name="progress">Short status lines.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    Task<VendorDataResult> DownloadAsync(IProgress<string>? progress, CancellationToken cancellationToken);
}

/// <summary>State of the local manufacturer database.</summary>
public enum VendorDataState
{
    /// <summary>Not looked at yet.</summary>
    NotChecked,

    /// <summary>Reading the files.</summary>
    Loading,

    /// <summary>All listings present, valid and loaded.</summary>
    Ready,

    /// <summary>Some valid listings loaded, others missing or invalid.</summary>
    Incomplete,

    /// <summary>No usable listing: access points are named "Unknown AP".</summary>
    Missing,

    /// <summary>Downloading the official listings.</summary>
    Downloading,

    /// <summary>The last download failed; existing data (if any) was kept.</summary>
    Failed,
}

/// <summary>Outcome of a load or a download.</summary>
/// <param name="State">Resulting state.</param>
/// <param name="Database">Database to use (possibly <see cref="MacVendorDatabase.Empty"/>).</param>
/// <param name="Directory">Folder the data was read from or written to; null when none.</param>
/// <param name="Message">Plain-English status for the user.</param>
public sealed record VendorDataResult(VendorDataState State, MacVendorDatabase Database, string? Directory, string Message);

/// <summary>
/// The IEEE MAC vendor listings on disk: where they are, whether they are usable, and first-run download.
/// <list type="bullet">
/// <item>Runtime folder: "MacVendors" next to EvaPulse.exe (also where the build copies the files and where the
/// manual updater writes). If that folder cannot be written, the documented fallback is
/// %LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors. Both are read; the first complete set wins.</item>
/// <item>A download goes to temporary files; each is validated (header, registry column, minimum rows) and the
/// existing files are replaced only when all four are valid. A failure leaves the existing data untouched.</item>
/// <item>Nothing is downloaded unless asked (<see cref="DownloadAsync"/>); no MAC address or BSSID is ever sent.</item>
/// </list>
/// </summary>
public sealed class MacVendorStore : IMacVendorStore
{
    /// <summary>Header of every IEEE listing.</summary>
    public static readonly IReadOnlyList<string> ExpectedHeader = ["Registry", "Assignment", "Organization Name", "Organization Address"];

    /// <summary>The four official listings (same addresses as tools\Update-MacVendors.ps1).</summary>
    public static IReadOnlyList<IeeeVendorFile> OfficialFiles { get; } =
    [
        new("oui.csv", "MA-L", new Uri("https://standards-oui.ieee.org/oui/oui.csv"), 10_000),
        new("mam.csv", "MA-M", new Uri("https://standards-oui.ieee.org/oui28/mam.csv"), 1_000),
        new("oui36.csv", "MA-S", new Uri("https://standards-oui.ieee.org/oui36/oui36.csv"), 1_000),
        new("iab.csv", "IAB", new Uri("https://standards-oui.ieee.org/iab/iab.csv"), 1_000),
    ];

    /// <summary>Suffix of temporary download files.</summary>
    public const string TemporarySuffix = ".download";

    private readonly ISettingsFileSystem _files;
    private readonly IVendorFileDownloader _downloader;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<IeeeVendorFile> _listings;

    /// <param name="applicationDirectory">Folder containing EvaPulse.exe.</param>
    /// <param name="localDataDirectory">%LOCALAPPDATA% (writable fallback root).</param>
    /// <param name="files">File operations.</param>
    /// <param name="downloader">HTTPS downloader.</param>
    /// <param name="time">Clock (for SOURCE.txt).</param>
    /// <param name="listings">Listings to manage; <see cref="OfficialFiles"/> by default (tests use smaller minimums).</param>
    public MacVendorStore(string applicationDirectory, string localDataDirectory, ISettingsFileSystem files, IVendorFileDownloader downloader,
        TimeProvider? time = null, IReadOnlyList<IeeeVendorFile>? listings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDirectory);
        ApplicationDirectory = applicationDirectory;
        PrimaryDirectory = Path.Combine(applicationDirectory, "MacVendors");
        FallbackDirectory = Path.Combine(localDataDirectory, "Clearcomputing", "EVA Pulse", "MacVendors");
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _time = time ?? TimeProvider.System;
        _listings = listings ?? OfficialFiles;
    }

    public string ApplicationDirectory { get; }

    /// <summary>"MacVendors" next to EvaPulse.exe.</summary>
    public string PrimaryDirectory { get; }

    /// <summary>Per-user fallback when the application folder is read-only.</summary>
    public string FallbackDirectory { get; }

    /// <summary>The listings this store manages.</summary>
    public IReadOnlyList<IeeeVendorFile> Listings => _listings;

    /// <summary>
    /// Checks a listing's text: exact header, expected registry in every data row, a valid assignment,
    /// and at least <see cref="IeeeVendorFile.MinimumRows"/> rows. An HTML error page or a truncated file fails.
    /// </summary>
    /// <param name="listing">Listing description.</param>
    /// <param name="contents">File contents.</param>
    public static VendorFileCheck Validate(IeeeVendorFile listing, string? contents)
    {
        ArgumentNullException.ThrowIfNull(listing);
        if (string.IsNullOrWhiteSpace(contents))
        {
            return new VendorFileCheck(false, 0, $"{listing.FileName} is empty.");
        }

        var rows = 0;
        var wrong = 0;
        var first = true;
        using var reader = new StringReader(contents.TrimStart('﻿'));
        foreach (var fields in MacVendorDatabase.CsvRecords(reader))
        {
            if (first)
            {
                first = false;
                if (fields.Count < ExpectedHeader.Count
                    || !ExpectedHeader.Select((h, i) => fields[i].Trim().Equals(h, StringComparison.OrdinalIgnoreCase)).All(ok => ok))
                {
                    return new VendorFileCheck(false, 0, $"{listing.FileName} does not have the IEEE header (not a registry listing).");
                }

                continue;
            }

            if (fields.Count == 1 && string.IsNullOrWhiteSpace(fields[0]))
            {
                continue; // blank line
            }

            if (fields.Count < 3 || !fields[0].Trim().Equals(listing.Registry, StringComparison.OrdinalIgnoreCase)
                || !IsAssignment(fields[1], listing.Registry))
            {
                wrong++;
                continue;
            }

            rows++;
        }

        if (first)
        {
            return new VendorFileCheck(false, 0, $"{listing.FileName} is empty.");
        }

        if (wrong > Math.Max(5, rows / 100))
        {
            return new VendorFileCheck(false, rows, $"{listing.FileName}: {wrong} rows are not {listing.Registry} assignments.");
        }

        return rows < listing.MinimumRows
            ? new VendorFileCheck(false, rows, string.Create(CultureInfo.InvariantCulture,
                $"{listing.FileName}: only {rows} rows (at least {listing.MinimumRows} expected) — incomplete download?"))
            : new VendorFileCheck(true, rows, null);
    }

    /// <summary>
    /// Reads the listings (call off the UI thread: several MB). Never throws and never downloads.
    /// </summary>
    public VendorDataResult Load()
    {
        VendorDataResult? best = null;
        foreach (var directory in new[] { PrimaryDirectory, FallbackDirectory })
        {
            var result = LoadFrom(directory);
            if (result.State == VendorDataState.Ready)
            {
                return result;
            }

            if (best is null || (best.State == VendorDataState.Missing && result.State == VendorDataState.Incomplete))
            {
                best = result;
            }
        }

        return best!;
    }

    /// <summary>
    /// Downloads the official listings and installs them when all are valid. Existing valid data is never
    /// replaced by an invalid or partial download. Offline, proxy or read-only failures give a clear message.
    /// </summary>
    /// <param name="progress">Receives short status lines ("Downloading oui.csv (1/4)…").</param>
    /// <param name="cancellationToken">Cancels the download (application closing).</param>
    public async Task<VendorDataResult> DownloadAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string target;
        try
        {
            target = WritableTarget();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed($"No writable folder for the manufacturer database ({ex.Message}).", null);
        }

        var temporary = _listings.Select(l => Path.Combine(target, l.FileName + TemporarySuffix)).ToList();
        var contents = new List<string>();
        try
        {
            for (var i = 0; i < _listings.Count; i++)
            {
                var listing = _listings[i];
                progress?.Report(string.Create(CultureInfo.InvariantCulture, $"Downloading {listing.FileName} ({i + 1}/{_listings.Count})…"));
                DeleteQuietly(temporary[i]);
                await _downloader.DownloadAsync(listing.Url, temporary[i], cancellationToken).ConfigureAwait(false);
                var text = _files.ReadAllText(temporary[i]);
                var check = Validate(listing, text);
                if (!check.IsValid)
                {
                    return Failed($"Downloaded file rejected: {check.Problem} Existing data was kept.", target);
                }

                contents.Add(text);
            }

            // All valid: replace the installed files one by one (File.Replace keeps the old file until the new one is in place).
            progress?.Report("Installing…");
            for (var i = 0; i < _listings.Count; i++)
            {
                var destination = Path.Combine(target, _listings[i].FileName);
                if (_files.FileExists(destination))
                {
                    var backup = destination + ".bak";
                    DeleteQuietly(backup);
                    _files.Replace(temporary[i], destination, backup);
                    DeleteQuietly(backup);
                }
                else
                {
                    _files.Move(temporary[i], destination);
                }
            }

            WriteSource(target, contents);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failed("Download cancelled. Existing data was kept.", target);
        }
        catch (OperationCanceledException)
        {
            // HttpClient reports its own timeout as a cancellation.
            return Failed("Download timed out. Existing data was kept; check the Internet connection or proxy, then Retry.", target);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or TimeoutException)
        {
            return Failed($"Download failed ({Describe(ex)}). Existing data was kept; check the Internet connection or proxy, then Retry.", target);
        }
        finally
        {
            foreach (var path in temporary)
            {
                DeleteQuietly(path);
            }
        }

        var database = Build(contents, target);
        return new VendorDataResult(VendorDataState.Ready, database, target,
            string.Create(CultureInfo.InvariantCulture, $"Manufacturer database installed: {database.Count:N0} prefixes in {target}."));
    }

    // ----- Internals ------------------------------------------------------------------------------------------

    private VendorDataResult LoadFrom(string directory)
    {
        var texts = new List<string>();
        var problems = new List<string>();
        foreach (var listing in _listings)
        {
            var path = Path.Combine(directory, listing.FileName);
            try
            {
                if (!_files.FileExists(path))
                {
                    problems.Add($"{listing.FileName} missing");
                    continue;
                }

                var text = _files.ReadAllText(path);
                var check = Validate(listing, text);
                if (check.IsValid)
                {
                    texts.Add(text);
                }
                else
                {
                    problems.Add(check.Problem ?? listing.FileName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{listing.FileName} unreadable ({ex.Message})");
            }
        }

        if (texts.Count == 0)
        {
            return new VendorDataResult(VendorDataState.Missing, MacVendorDatabase.Empty, null,
                "Manufacturer database not installed: access points are named \"Unknown AP\".");
        }

        var database = Build(texts, directory);
        return problems.Count == 0
            ? new VendorDataResult(VendorDataState.Ready, database, directory,
                string.Create(CultureInfo.InvariantCulture, $"Manufacturer database: {database.Count:N0} prefixes ({directory})."))
            : new VendorDataResult(VendorDataState.Incomplete, database, directory,
                $"Manufacturer database incomplete ({string.Join("; ", problems)}). Some manufacturers may show as Unknown.");
    }

    private MacVendorDatabase Build(IReadOnlyList<string> texts, string directory)
    {
        var readers = texts.Select(t => (TextReader)new StringReader(t.TrimStart('﻿'))).ToList();
        try
        {
            return MacVendorDatabase.FromIeeeCsv(readers, $"IEEE Registration Authority listings ({directory})", out _);
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    private string WritableTarget()
    {
        // Same folder the application reads first: next to EvaPulse.exe when it can be written.
        if (_files.IsDirectoryWritable(ApplicationDirectory))
        {
            _files.CreateDirectory(PrimaryDirectory);
            if (_files.IsDirectoryWritable(PrimaryDirectory))
            {
                return PrimaryDirectory;
            }
        }

        _files.CreateDirectory(FallbackDirectory);
        if (!_files.IsDirectoryWritable(FallbackDirectory))
        {
            throw new UnauthorizedAccessException($"{PrimaryDirectory} and {FallbackDirectory} are read-only");
        }

        return FallbackDirectory;
    }

    private void WriteSource(string target, IReadOnlyList<string> contents)
    {
        var text = new StringBuilder()
            .AppendLine("EVA Pulse - MAC vendor database (IEEE Registration Authority public listings)")
            .AppendLine(string.Create(CultureInfo.InvariantCulture, $"Downloaded by EVA Pulse (first-run initialization): {_time.GetUtcNow():yyyy-MM-dd HH:mm:ss} UTC"))
            .AppendLine("Redistribution terms must be checked before packaging (Phase 7).");
        for (var i = 0; i < _listings.Count; i++)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents[i])));
            text.AppendLine(CultureInfo.InvariantCulture, $"{_listings[i].FileName}  {_listings[i].Url}  SHA-256(UTF-8 text) {hash}");
        }

        var path = Path.Combine(target, "SOURCE.txt");
        try
        {
            DeleteQuietly(path);
            _files.WriteAllTextDurable(path, text.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Informational file only: the database itself is installed.
        }
    }

    private VendorDataResult Failed(string message, string? directory)
    {
        // Whatever was usable before stays usable: report it with the failure.
        var existing = Load();
        return new VendorDataResult(VendorDataState.Failed, existing.Database, existing.Directory ?? directory,
            existing.State is VendorDataState.Ready or VendorDataState.Incomplete
                ? $"{message} The installed database ({existing.Database.Count:N0} prefixes) is still used."
                : message);
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            if (_files.FileExists(path))
            {
                _files.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; overwritten or ignored next time (never loaded: it has the temporary suffix).
        }
    }

    private static bool IsAssignment(string text, string registry)
    {
        var value = text.Trim();
        var expected = registry switch
        {
            "MA-L" => 6,
            "MA-M" => 7,
            _ => 9, // MA-S and IAB
        };
        return value.Length == expected && value.All(Uri.IsHexDigit);
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } => string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)code}"),
        HttpRequestException => "no connection to standards-oui.ieee.org",
        TimeoutException => "timed out",
        UnauthorizedAccessException => "folder is read-only",
        _ => ex.Message,
    };
}
