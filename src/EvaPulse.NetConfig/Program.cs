using System.Security.Cryptography;
using System.Text;
using EvaPulse.Core.Ipv4;
using EvaPulse.Platform.Windows.Ipv4;

namespace EvaPulse.NetConfig;

/// <summary>
/// EVA Pulse elevated IPv4 helper: one request in, one result out, then exit.
/// Exit codes: 0 result written, 2 invalid command line / files, 3 request rejected before reading, 4 result not written.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (!Ipv4HelperProtocol.TryParseArguments(args, out var requestPath, out var sha256, out var resultPath)
            || Ipv4HelperProtocol.IdFromPaths(requestPath, resultPath) is not { } fileId
            || File.Exists(resultPath))
        {
            return 2;
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(requestPath);
            if (!info.Exists || info.Length > Ipv4HelperProtocol.MaximumRequestBytes)
            {
                return 3;
            }

            bytes = await File.ReadAllBytesAsync(requestPath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 3;
        }

        // The request must be exactly what EvaPulse.exe wrote (hash passed on the command line).
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        var request = Ipv4ChangeRequest.Parse(Encoding.UTF8.GetString(bytes));
        Ipv4ChangeResult result;
        if (request is null || request.RequestId != fileId)
        {
            result = Ipv4ChangeResult.NotWritten(fileId, Ipv4ChangeOutcome.Rejected, "The request could not be read. Nothing was changed.");
        }
        else
        {
            try
            {
                var executor = new Ipv4ChangeExecutor(new WindowsIpv4ConfigurationReader(), new NetshRunner(), dhcp: new DhcpLeaseNative());
                result = await executor.ExecuteAsync(request, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Unexpected: say so plainly; the application reads the configuration back.
                result = Ipv4ChangeResult.NotWritten(fileId, Ipv4ChangeOutcome.RollbackFailed,
                    $"Unexpected error in the helper ({ex.GetType().Name}: {ex.Message}). The configuration may be partly changed: check it below.");
            }
        }

        try
        {
            await using var stream = new FileStream(resultPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var text = Encoding.UTF8.GetBytes(result.ToJsonString());
            await stream.WriteAsync(text).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 4;
        }
    }
}
