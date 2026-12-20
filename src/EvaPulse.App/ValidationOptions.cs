using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using EvaPulse.Storage;

namespace EvaPulse.App;

/// <summary>
/// 6.5-m5.1 — command-line options for Windows validation of long sessions, without waiting 72 hours and without touching
/// the normal recordings:
/// <list type="bullet">
/// <item><c>EvaPulse.exe --recordings "D:\EVA test"</c> — record and review in that folder's database instead of the normal
/// one (shown in the Session Manager header).</item>
/// <item><c>EvaPulse.exe --recordings "D:\EVA test" --synthetic-session 72</c> — writes one protected synthetic session of
/// 1–168 hours there (documentation addresses, labelled SYNTHETIC) and exits. Refused for the normal recordings folder.</item>
/// </list>
/// Without options, EVA Pulse behaves as before.
/// </summary>
internal sealed record ValidationOptions(string? RecordingsFolder, int? SyntheticHours)
{
    private const string Usage = "EVA Pulse options (Windows validation only):\n\n"
        + "  --recordings \"<test folder>\"                  use a separate recordings database\n"
        + "  --recordings \"<test folder>\" --synthetic-session <hours>   write one synthetic session (1–168 h) there and exit";

    public static bool TryParse(string[] args, out ValidationOptions options, out string usage)
    {
        options = new ValidationOptions(null, null);
        usage = Usage;
        string? folder = null;
        int? hours = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--recordings" when i + 1 < args.Length && args[i + 1].Trim().Length > 0:
                    folder = Path.GetFullPath(args[++i].Trim());
                    break;
                case "--synthetic-session" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h is >= 1 and <= 168:
                    hours = h;
                    i++;
                    break;
                default:
                    return false;
            }
        }

        if (hours is not null && folder is null)
        {
            return false;
        }

        options = new ValidationOptions(folder, hours);
        return true;
    }

    /// <summary>Writes the synthetic session (off the UI thread), reports the result and returns the exit code.</summary>
    public static int GenerateSynthetic(string folder, int hours, string defaultDatabase)
    {
        var path = Path.Combine(folder, SqliteRecordingSink.FileName);
        if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(defaultDatabase), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Synthetic data is never written into the normal recordings folder. Choose a separate test folder.", "EVA Pulse",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }

        var minutes = Math.Max(1, (int)Math.Ceiling(hours * 230_400.0 / 8 / 25_000 / 60)); // about 25 000 attempts/s
        if (MessageBox.Show($"Write a {hours} h synthetic session ({hours * 28_800:N0} attempts) into\n{path}?\n\nIt takes about {minutes} min; a message appears when it is done. "
                + "The normal recordings are not touched.", "EVA Pulse — synthetic test data", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return 0;
        }

        try
        {
            var result = Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                using var sink = new SqliteRecordingSink(path);
                sink.Open();
                var session = SyntheticRecording.Write(sink, TimeSpan.FromHours(hours),
                    name: string.Create(CultureInfo.InvariantCulture, $"SYNTHETIC TEST DATA — {hours} h (generated {DateTime.Now:yyyy-MM-dd HH:mm})"));
                sink.SetProtected(session.Session.Id, true);
                return session;
            }).GetAwaiter().GetResult();
            MessageBox.Show(string.Create(CultureInfo.InvariantCulture,
                    $"Done: {result.Measurements:N0} measurements in {path} (protected).\n\nStart EVA Pulse with  --recordings \"{folder}\"  and open Recorded sessions… to review it."),
                "EVA Pulse — synthetic test data", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EvaPulse.Core.Recording.RecordingStorageException)
        {
            MessageBox.Show($"The synthetic session could not be written: {ex.Message}", "EVA Pulse", MessageBoxButton.OK, MessageBoxImage.Error);
            return 2;
        }
    }
}
