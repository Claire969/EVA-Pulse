using System.Globalization;
using System.Net;

namespace EvaPulse.Core.Ipv4;

/// <summary>Reads the IPv4 configuration of one interface (non-elevated). Implemented by the platform layer.</summary>
public interface IIpv4ConfigurationReader
{
    /// <summary>Current configuration, or null when the interface does not exist.</summary>
    /// <param name="adapterId">Interface GUID.</param>
    Ipv4Snapshot? Read(string adapterId);
}

/// <summary>Writes a change through the elevated helper (UAC). Implemented by the platform layer; faked in tests.</summary>
public interface IIpv4ConfigurationWriter
{
    /// <summary>Runs one change request; never throws for an expected failure (cancelled prompt, timeout…).</summary>
    /// <param name="request">Validated request.</param>
    /// <param name="cancellationToken">Stops waiting (the helper itself is not killed).</param>
    Task<Ipv4ChangeResult> ApplyAsync(Ipv4ChangeRequest request, CancellationToken cancellationToken);
}

/// <summary>Result of a best-effort on-link address check.</summary>
public enum AddressCheckOutcome
{
    /// <summary>A device answered for this address: it is in use.</summary>
    InUse,

    /// <summary>The answer came from this computer (the address is already ours).</summary>
    ThisComputer,

    /// <summary>No answer: inconclusive (the device may be off or filtering).</summary>
    NoAnswer,

    /// <summary>Not checked (not on the interface's current subnet, interface down, error).</summary>
    NotChecked,

    /// <summary>r5.4.4: an answer whose origin is uncertain (already in the neighbour cache, or the gateway's MAC: proxy ARP).</summary>
    Ambiguous,
}

/// <summary>Best-effort check of one address (a single ARP request; never a scan).</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Message">Plain-English explanation, always stating the limits.</param>
public sealed record AddressCheck(AddressCheckOutcome Outcome, string Message);

/// <summary>Checks whether one IPv4 address answers on the local link. Implemented by the platform layer.</summary>
public interface IAddressConflictProbe
{
    /// <summary>Sends one on-link request for <paramref name="candidate"/> from the interface's current address.</summary>
    /// <param name="adapterId">Interface GUID.</param>
    /// <param name="candidate">Address to check.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task<AddressCheck> CheckAsync(string adapterId, IPAddress candidate, CancellationToken cancellationToken);
}

/// <summary>One built-in tool invocation: fixed program (netsh), separate arguments, never a shell string.</summary>
/// <param name="Description">What it does, for the user.</param>
/// <param name="Arguments">Arguments, one per element.</param>
public sealed record NetshCommand(string Description, IReadOnlyList<string> Arguments);

/// <summary>Runs netsh with separate arguments (no shell). Implemented by the platform layer; faked in tests.</summary>
public interface INetshRunner
{
    /// <summary>Runs netsh.exe and waits for it.</summary>
    /// <param name="arguments">Arguments built by <see cref="NetshPlan"/>.</param>
    /// <param name="timeout">Maximum wait.</param>
    (int ExitCode, string Output) Run(IReadOnlyList<string> arguments, TimeSpan timeout);
}

/// <summary>
/// Builds the netsh commands for a target. This is the operation allowlist: only "interface ipv4 set address",
/// "interface ipv4 set dnsservers" and "interface ipv4 add dnsservers", with values produced from parsed
/// <see cref="IPAddress"/> and integers — never from user text. The interface is addressed by its current index,
/// resolved from its GUID right before writing. IPv6 commands are never produced.
/// </summary>
public static class NetshPlan
{
    /// <summary>Commands that move the interface to <paramref name="target"/>; parts already in place are skipped when <paramref name="current"/> is given.</summary>
    /// <param name="target">Validated target.</param>
    /// <param name="interfaceIndex">Current interface index.</param>
    /// <param name="current">Current configuration (null: write every part, as for a rollback).</param>
    public static IReadOnlyList<NetshCommand> For(Ipv4Target target, int interfaceIndex, Ipv4Snapshot? current)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interfaceIndex);
        var c = CultureInfo.InvariantCulture;
        var name = "name=" + interfaceIndex.ToString(c);
        var commands = new List<NetshCommand>();

        if (current is null || !target.AddressPartMatches(current))
        {
            if (target.AddressMode == Ipv4Mode.Automatic)
            {
                commands.Add(new NetshCommand("Obtain the IPv4 address automatically (DHCP)",
                    ["interface", "ipv4", "set", "address", name, "source=dhcp"]));
            }
            else
            {
                var address = target.Address ?? throw new ArgumentException("A static target needs an address.", nameof(target));
                var args = new List<string>
                {
                    "interface", "ipv4", "set", "address", name, "source=static",
                    "address=" + address, "mask=" + Ipv4Math.Mask(target.PrefixLength),
                };
                if (target.Gateway is { } gateway)
                {
                    args.Add("gateway=" + gateway);
                    if (target.GatewayMetric is { } metric)
                    {
                        args.Add("gwmetric=" + metric.ToString(c));
                    }
                }
                else
                {
                    args.Add("gateway=none");
                }

                commands.Add(new NetshCommand(string.Create(c,
                    $"Set static address {address}/{target.PrefixLength}, gateway {target.Gateway?.ToString() ?? "none"}"), args));
            }
        }

        if (current is null || !target.DnsPartMatches(current))
        {
            if (target.DnsMode == Ipv4Mode.Automatic)
            {
                commands.Add(new NetshCommand("Obtain IPv4 DNS servers automatically (DHCP)",
                    ["interface", "ipv4", "set", "dnsservers", name, "source=dhcp"]));
            }
            else if (target.DnsServers.Count == 0)
            {
                commands.Add(new NetshCommand("Remove manual IPv4 DNS servers (none)",
                    ["interface", "ipv4", "set", "dnsservers", name, "source=static", "address=none", "register=primary", "validate=no"]));
            }
            else
            {
                commands.Add(new NetshCommand($"Set DNS server 1: {target.DnsServers[0]}",
                    ["interface", "ipv4", "set", "dnsservers", name, "source=static", "address=" + target.DnsServers[0], "register=primary", "validate=no"]));
                for (var i = 1; i < target.DnsServers.Count; i++)
                {
                    commands.Add(new NetshCommand(string.Create(c, $"Add DNS server {i + 1}: {target.DnsServers[i]}"),
                        ["interface", "ipv4", "add", "dnsservers", name, "address=" + target.DnsServers[i], "index=" + (i + 1).ToString(c), "validate=no"]));
                }
            }
        }

        return commands;
    }

    /// <summary>True when every argument belongs to the allowlist (defence in depth for the helper).</summary>
    /// <param name="command">Command to check.</param>
    public static bool IsAllowed(NetshCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var a = command.Arguments;
        if (a.Count < 6 || a[0] != "interface" || a[1] != "ipv4" || !a[4].StartsWith("name=", StringComparison.Ordinal)
            || !int.TryParse(a[4].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        var verb = (a[2], a[3]);
        if (verb is not (("set", "address") or ("set", "dnsservers") or ("add", "dnsservers")))
        {
            return false;
        }

        foreach (var arg in a.Skip(5))
        {
            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return false;
            }

            var key = arg[..eq];
            var value = arg[(eq + 1)..];
            var ok = key switch
            {
                "source" => value is "dhcp" or "static",
                "address" or "mask" or "gateway" => value == "none" || Ipv4Math.TryParseAddress(value, out _),
                "gwmetric" or "index" => value.Length is > 0 and <= 4 && value.All(char.IsAsciiDigit),
                "register" => value == "primary",
                "validate" => value == "no",
                _ => false,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Applies one request inside the elevated helper: re-read, revalidate, write step by step, read back, and roll back
/// to the captured configuration when a step fails or the read-back does not match. Pure orchestration over
/// <see cref="IIpv4ConfigurationReader"/> and <see cref="INetshRunner"/>, so every path is unit tested.
/// </summary>
public sealed class Ipv4ChangeExecutor
{
    private readonly IIpv4ConfigurationReader _reader;
    private readonly INetshRunner _netsh;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IDhcpLeaseNative? _dhcp;

    /// <param name="reader">Reads the interface.</param>
    /// <param name="netsh">Runs the built-in tool.</param>
    /// <param name="delay">Waits between read-backs (Task.Delay; instant in tests).</param>
    /// <param name="dhcp">Native DHCP renew / release, for the Renew operations (null: refused).</param>
    public Ipv4ChangeExecutor(IIpv4ConfigurationReader reader, INetshRunner netsh, Func<TimeSpan, CancellationToken, Task>? delay = null, IDhcpLeaseNative? dhcp = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _netsh = netsh ?? throw new ArgumentNullException(nameof(netsh));
        _delay = delay ?? Task.Delay;
        _dhcp = dhcp;
    }

    /// <summary>Maximum wait for one netsh step.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the read-back waits for Windows to show the new configuration.</summary>
    public TimeSpan ReadBackTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReadBackInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public async Task<Ipv4ChangeResult> ExecuteAsync(Ipv4ChangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = request.RequestId;

        // 1. Revalidate against the configuration as it is now.
        var before = _reader.Read(request.AdapterId);
        if (before is null)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected, "The interface was not found. Nothing was changed.");
        }

        if (request.Operation is Ipv4Operation.Renew or Ipv4Operation.ReleaseRenew)
        {
            return RenewLease(request, before);
        }

        if (!string.Equals(before.Fingerprint(), request.ExpectedFingerprint, StringComparison.Ordinal))
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected,
                "The configuration of this interface changed since it was reviewed. Nothing was changed; review the change again.") with { Before = before };
        }

        var validation = Ipv4Validator.Validate(request.Target, before);
        if (!validation.IsValid)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected, "Refused: " + string.Join(" ", validation.Errors)) with { Before = before };
        }

        var missing = validation.Required.Where(r => !request.Acknowledgements.Contains(r)).ToList();
        if (missing.Count > 0)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected,
                $"Refused: not confirmed ({string.Join(", ", missing)}). Nothing was changed.") with { Before = before };
        }

        if (before.InterfaceIndex is not { } index || Ipv4Target.FromSnapshot(before) is not { } previous)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected,
                "The current configuration cannot be captured completely, so it could not be restored if something failed. Nothing was changed.") with { Before = before };
        }

        // 2. Write.
        var plan = NetshPlan.For(request.Target, index, before);
        var steps = new List<Ipv4StepRecord>();
        var failed = await RunAsync(plan, steps, cancellationToken).ConfigureAwait(false);
        if (failed && steps.Count == 1 && !steps[0].Succeeded && ReadIs(request.AdapterId, before))
        {
            // The very first step failed and nothing differs from before: nothing to roll back.
            return new Ipv4ChangeResult
            {
                RequestId = id, Outcome = Ipv4ChangeOutcome.Rejected, Before = before, After = before, Steps = steps,
                Message = "Windows refused the change; the configuration is unchanged. " + steps[0].Output,
            };
        }

        // 3. Read back.
        if (!failed)
        {
            var after = await ReadBackAsync(request.AdapterId, request.Target, cancellationToken).ConfigureAwait(false);
            if (after is not null && request.Target.Matches(after))
            {
                return new Ipv4ChangeResult
                {
                    RequestId = id, Outcome = Ipv4ChangeOutcome.Applied, Before = before, After = after, Steps = steps,
                    Message = request.Target.AddressMode == Ipv4Mode.Automatic
                        ? "DHCP enabled. The lease may take a few seconds; the address shown is what Windows reports now."
                        : "Applied and read back.",
                };
            }
        }

        // 4. Something failed or does not read back: put the captured configuration back.
        var rollbackSteps = new List<Ipv4StepRecord>();
        var current = _reader.Read(request.AdapterId);
        var rollbackIndex = current?.InterfaceIndex ?? index;
        var rollbackFailed = await RunAsync(NetshPlan.For(previous, rollbackIndex, null), rollbackSteps, CancellationToken.None).ConfigureAwait(false);
        var restored = await ReadBackAsync(request.AdapterId, previous, CancellationToken.None).ConfigureAwait(false);
        var ok = !rollbackFailed && restored is not null && previous.Matches(restored);
        var reason = failed
            ? "A step failed (" + (steps.LastOrDefault(s => !s.Succeeded)?.Description ?? "unknown") + ")."
            : "Windows did not report the requested configuration after the change.";
        return new Ipv4ChangeResult
        {
            RequestId = id,
            Outcome = ok ? Ipv4ChangeOutcome.RolledBack : Ipv4ChangeOutcome.RollbackFailed,
            Before = before,
            After = restored,
            Steps = steps,
            RollbackSteps = rollbackSteps,
            Message = ok
                ? $"{reason} The previous configuration was restored and read back."
                : $"{reason} The previous configuration could NOT be fully restored — check the interface and use the details below ({previous.Describe()}).",
        };
    }

    /// <summary>Renew / Release &amp; Renew: DHCP interfaces only; no configuration is changed, so there is nothing to roll back.</summary>
    private Ipv4ChangeResult RenewLease(Ipv4ChangeRequest request, Ipv4Snapshot before)
    {
        var id = request.RequestId;
        if (_dhcp is null)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected, "DHCP renew is not available in this helper.") with { Before = before };
        }

        if (before.AddressMode != Ipv4Mode.Automatic || before.InterfaceIndex is not { } index)
        {
            return Ipv4ChangeResult.NotWritten(id, Ipv4ChangeOutcome.Rejected, "The interface does not use DHCP: nothing to renew.") with { Before = before };
        }

        var steps = new List<Ipv4StepRecord>();
        if (request.Operation == Ipv4Operation.ReleaseRenew)
        {
            var released = _dhcp.Release(index, before.AdapterId);
            steps.Add(new Ipv4StepRecord("Release the DHCP lease", released, released == 0 ? "OK" : string.Create(CultureInfo.InvariantCulture, $"Windows error {released}")));
        }

        var renewed = _dhcp.Renew(index, before.AdapterId);
        steps.Add(new Ipv4StepRecord("Renew the DHCP lease", renewed, renewed == 0 ? "OK" : string.Create(CultureInfo.InvariantCulture, $"Windows error {renewed}")));
        var after = _reader.Read(request.AdapterId);
        return new Ipv4ChangeResult
        {
            RequestId = id,
            Outcome = renewed == 0 ? Ipv4ChangeOutcome.Applied : Ipv4ChangeOutcome.Failed,
            Before = before,
            After = after,
            Steps = steps,
            Message = renewed == 0
                ? "Windows reported the renewal as done. The address shown is what Windows reports now (it may be the same lease)."
                : "Windows reported an error while renewing; the interface keeps whatever DHCP gives it next.",
        };
    }

    private async Task<bool> RunAsync(IReadOnlyList<NetshCommand> plan, List<Ipv4StepRecord> records, CancellationToken cancellationToken)
    {
        foreach (var command in plan)
        {
            if (!NetshPlan.IsAllowed(command))
            {
                records.Add(new Ipv4StepRecord(command.Description, -1, "Refused: not an allowed operation."));
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var timeout = StepTimeout;
            int exitCode;
            string output;
            try
            {
                (exitCode, output) = await Task.Run(() => _netsh.Run(command.Arguments, timeout), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (exitCode, output) = (-1, "Could not run netsh: " + ex.Message);
            }

            records.Add(new Ipv4StepRecord(command.Description, exitCode, Trim(output)));
            if (exitCode != 0)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<Ipv4Snapshot?> ReadBackAsync(string adapterId, Ipv4Target expected, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        Ipv4Snapshot? last;
        while (true)
        {
            last = _reader.Read(adapterId);
            if ((last is not null && expected.Matches(last)) || waited >= ReadBackTimeout)
            {
                return last;
            }

            await _delay(ReadBackInterval, cancellationToken).ConfigureAwait(false);
            waited += ReadBackInterval;
        }
    }

    private bool ReadIs(string adapterId, Ipv4Snapshot before) =>
        _reader.Read(adapterId) is { } now && string.Equals(now.Fingerprint(), before.Fingerprint(), StringComparison.Ordinal);

    private static string Trim(string? output)
    {
        var text = (output ?? string.Empty).Trim();
        return text.Length > 500 ? text[..500] + "…" : text;
    }
}
