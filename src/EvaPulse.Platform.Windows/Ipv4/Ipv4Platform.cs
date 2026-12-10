using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EvaPulse.Core.Ipv4;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows.Ipv4;

/// <summary>
/// Runs %SystemRoot%\System32\netsh.exe with separate arguments (ProcessStartInfo.ArgumentList: no shell, no
/// command string). Used only inside the elevated helper, with commands from <see cref="NetshPlan"/>.
/// </summary>
public sealed class NetshRunner : INetshRunner
{
    public (int ExitCode, string Output) Run(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var netsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
        var start = new ProcessStartInfo(netsh)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("netsh could not be started.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already exited, or cannot be stopped: reported as a timeout either way.
            }

            return (-2, "netsh did not finish in time.");
        }

        process.WaitForExit();
        return (process.ExitCode, (output.GetAwaiter().GetResult() + Environment.NewLine + error.GetAwaiter().GetResult()).Trim());
    }
}

/// <summary>
/// Sends one change to the elevated helper (EvaPulse.NetConfig.exe) through the Windows administrator prompt (UAC).
/// <list type="bullet">
/// <item>The application itself stays non-elevated; the helper runs for this single operation and exits.</item>
/// <item>The request is a structured JSON file in the user's local data folder; its SHA-256 is passed on the
/// command line and checked by the helper, which writes its result next to it (new file only).</item>
/// <item>UAC cancelled, helper missing, timeout and invalid results are reported separately; nothing is guessed.</item>
/// </list>
/// </summary>
public sealed class ElevatedIpv4Writer : IIpv4ConfigurationWriter
{
    public const string HelperFileName = "EvaPulse.NetConfig.exe";
    private const int ErrorCancelled = 1223;

    private readonly string _helperDirectory;
    private readonly string _workDirectory;
    private readonly TimeSpan _timeout;

    /// <param name="helperDirectory">Folder containing EvaPulse.NetConfig.exe (next to EvaPulse.exe).</param>
    /// <param name="workDirectory">Folder for request / result files (per-user local data).</param>
    /// <param name="timeout">Maximum wait for the helper, including the time the user takes to answer the prompt.</param>
    public ElevatedIpv4Writer(string helperDirectory, string workDirectory, TimeSpan? timeout = null)
    {
        _helperDirectory = helperDirectory;
        _workDirectory = workDirectory;
        _timeout = timeout ?? TimeSpan.FromMinutes(3);
    }

    public async Task<Ipv4ChangeResult> ApplyAsync(Ipv4ChangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = request.RequestId;
        var helper = Path.Combine(_helperDirectory, HelperFileName);
        if (!File.Exists(helper))
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Unavailable,
                $"The helper {HelperFileName} was not found next to EvaPulse.exe. Nothing was changed. Rebuild with Build-EVA-Pulse.bat.");
        }

        var requestPath = Path.Combine(_workDirectory, $"ipv4-{id:N}.request.json");
        var resultPath = Path.Combine(_workDirectory, $"ipv4-{id:N}.result.json");
        try
        {
            Directory.CreateDirectory(_workDirectory);
            var bytes = Encoding.UTF8.GetBytes(request.ToJsonString());
            await File.WriteAllBytesAsync(requestPath, bytes, cancellationToken).ConfigureAwait(false);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));

            var start = new ProcessStartInfo(helper)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = _helperDirectory,
            };
            start.ArgumentList.Add("--request");
            start.ArgumentList.Add(requestPath);
            start.ArgumentList.Add("--sha256");
            start.ArgumentList.Add(hash);
            start.ArgumentList.Add("--result");
            start.ArgumentList.Add(resultPath);

            Process? process;
            try
            {
                process = Process.Start(start);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Cancelled, "The administrator prompt was cancelled. Nothing was changed.");
            }
            catch (Win32Exception ex)
            {
                return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Unavailable, $"The helper could not be started ({ex.Message}). Nothing was changed.");
            }

            if (process is null)
            {
                return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Unavailable, "The helper could not be started. Nothing was changed.");
            }

            using (process)
            {
                using var timeout = new CancellationTokenSource(_timeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                try
                {
                    await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.TimedOut,
                        "The helper did not answer in time. The result is unknown: check the configuration read back below.");
                }
            }

            var text = File.Exists(resultPath) ? await File.ReadAllTextAsync(resultPath, CancellationToken.None).ConfigureAwait(false) : null;
            return Ipv4ChangeResult.Parse(text, id)
                   ?? Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.TimedOut,
                       "The helper finished without a valid result. The outcome is unknown: check the configuration read back below.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Unavailable, $"The change could not be prepared ({ex.Message}). Nothing was changed.");
        }
        finally
        {
            TryDelete(requestPath);
            TryDelete(resultPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Best-effort on-link check of one address with a single ARP request (SendARP) from the interface's current
/// address. Only when the candidate is on the interface's current subnet; never a scan. "No answer" is
/// inconclusive by design.
/// </summary>
public sealed class ArpAddressConflictProbe : IAddressConflictProbe
{
    private readonly IIpv4ConfigurationReader _reader;

    public ArpAddressConflictProbe(IIpv4ConfigurationReader reader) => _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public Task<AddressCheck> CheckAsync(string adapterId, IPAddress candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return Task.Run(() => Check(adapterId, candidate), cancellationToken);
    }

    /// <summary>Turns a SendARP result into a message. Pure, unit-tested.</summary>
    internal static AddressCheck Interpret(int result, byte[] mac, uint length, IPAddress candidate)
    {
        if (result == NativeMethods.ErrorSuccess && length > 0)
        {
            var text = MacText(mac, length);
            return new AddressCheck(AddressCheckOutcome.InUse, $"{candidate} answered (MAC {text}): the address is in use on this link.");
        }

        return result is NativeMethods.ErrorBadNetName or NativeMethods.ErrorGenFailure
            ? new AddressCheck(AddressCheckOutcome.NoAnswer, $"No device answered for {candidate}. Inconclusive: a device that is off, asleep or filtering ARP would not answer either.")
            : new AddressCheck(AddressCheckOutcome.NotChecked, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The check could not be made (Windows error {result})."));
    }

    private AddressCheck Check(string adapterId, IPAddress candidate)
    {
        var current = _reader.Read(adapterId);
        if (current is not { IsUp: true } || current.PrimaryAddress is not { } source)
        {
            return new AddressCheck(AddressCheckOutcome.NotChecked, "Not checked: the interface is down or has no usable IPv4 address.");
        }

        if (source.Address.Equals(candidate))
        {
            return new AddressCheck(AddressCheckOutcome.ThisComputer, $"{candidate} is this computer's current address on this interface.");
        }

        if (!Ipv4Math.SameSubnet(source.Address, candidate, source.PrefixLength))
        {
            return new AddressCheck(AddressCheckOutcome.NotChecked, $"Not checked: {candidate} is not on the interface's current subnet ({source}).");
        }

        // r5.4.4: what the neighbour cache already held (read-only), to qualify the answer below
        var neighbours = NeighbourCache.Read(current.InterfaceIndex);
        var cachedBefore = neighbours.TryGetValue(candidate, out var cached) ? cached : null;
        var gatewayMac = current.Gateway is { } gateway && !gateway.Equals(candidate) && neighbours.TryGetValue(gateway, out var g) ? g : null;

        var mac = new byte[8];
        uint length = (uint)mac.Length;
        var result = NativeMethods.SendARP(
            BitConverter.ToUInt32(candidate.GetAddressBytes(), 0),
            BitConverter.ToUInt32(source.Address.GetAddressBytes(), 0),
            mac,
            ref length);
        return Qualify(Interpret(result, mac, length, candidate), MacText(mac, length), cachedBefore, gatewayMac, candidate);
    }

    internal static string MacText(byte[] mac, uint length) =>
        string.Join('-', mac.Take((int)Math.Min(length, (uint)mac.Length)).Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>
    /// r5.4.4: an ARP "answer" is only evidence when it is not the gateway's MAC (proxy ARP) and the address was not
    /// already in Windows' neighbour cache (SendARP may answer from the cache without a fresh reply). Pure, unit-tested.
    /// </summary>
    internal static AddressCheck Qualify(AddressCheck check, string mac, string? cachedBefore, string? gatewayMac, IPAddress candidate)
    {
        if (check.Outcome != AddressCheckOutcome.InUse)
        {
            return check;
        }

        if (gatewayMac is not null && string.Equals(mac, gatewayMac, StringComparison.OrdinalIgnoreCase))
        {
            return new AddressCheck(AddressCheckOutcome.Ambiguous, $"{candidate} answered with the gateway's MAC ({mac}): proxy ARP, not proof of a device.");
        }

        return cachedBefore is not null
            ? new AddressCheck(AddressCheckOutcome.Ambiguous, $"{candidate} was already in Windows' neighbour cache (MAC {mac}): seen recently, may be stale.")
            : check;
    }
}

/// <summary>r5.4.4: read-only view of the IPv4 neighbour cache of one interface (address → MAC text).</summary>
internal static class NeighbourCache
{
    private const int RowSize = 24; // MIB_IPNETROW: index, physLen, phys[8], addr, type

    public static Dictionary<IPAddress, string> Read(int? interfaceIndex)
    {
        var result = new Dictionary<IPAddress, string>();
        if (interfaceIndex is not { } index)
        {
            return result;
        }

        var size = 0;
        if (NativeMethods.GetIpNetTable(IntPtr.Zero, ref size, false) != NativeMethods.ErrorInsufficientBuffer || size <= 0)
        {
            return result;
        }

        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            if (NativeMethods.GetIpNetTable(buffer, ref size, false) != NativeMethods.ErrorSuccess)
            {
                return result;
            }

            var count = System.Runtime.InteropServices.Marshal.ReadInt32(buffer);
            for (var i = 0; i < count; i++)
            {
                var row = buffer + 4 + (i * RowSize);
                var type = System.Runtime.InteropServices.Marshal.ReadInt32(row, 20);
                var length = System.Runtime.InteropServices.Marshal.ReadInt32(row, 4);
                if (System.Runtime.InteropServices.Marshal.ReadInt32(row) != index || type is not (3 or 4) || length is <= 0 or > 8)
                {
                    continue; // other interface, invalid entry, or no MAC
                }

                var mac = new byte[8];
                System.Runtime.InteropServices.Marshal.Copy(row + 8, mac, 0, 8);
                var address = new IPAddress(BitConverter.GetBytes(System.Runtime.InteropServices.Marshal.ReadInt32(row, 16)));
                result[address] = ArpAddressConflictProbe.MacText(mac, (uint)length);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }

        return result;
    }
}
