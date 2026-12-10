using System.Globalization;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Presentation.IpConfig;

// r5.4.4 — IP Navigator Configuration Overlay: the concise, anchored replacement of the review dialog for the normal
// apply paths (DHCP switch, Simple / Advanced apply, Return to DHCP, Restore previous). It writes through the same
// typed request, validator, elevated helper, per-interface gate, fingerprint revalidation, rollback and read-back.

/// <summary>Entry point of a configuration overlay.</summary>
public enum ConfigurationOverlayKind
{
    /// <summary>DHCP → static, keeping exactly the current lease.</summary>
    Freeze,

    /// <summary>Static → DHCP (address and DNS automatic).</summary>
    ReturnToDhcp,

    /// <summary>The module's draft (Simple or Advanced).</summary>
    Change,

    /// <summary>Restore the previous configuration.</summary>
    Restore,
}

public enum OverlayNoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>One concise notice line; the full explanation is its detail (tooltip / details).</summary>
public sealed record OverlayNotice(OverlayNoticeLevel Level, string Text, string Detail)
{
    public bool IsInfo => Level == OverlayNoticeLevel.Info;

    public bool IsWarning => Level == OverlayNoticeLevel.Warning;

    public bool IsError => Level == OverlayNoticeLevel.Error;
}

/// <summary>A changed field, old → new.</summary>
public sealed record OverlayChange(string Field, string Before, string After);

/// <summary>Which side of its owner an overlay opened on.</summary>
public enum OverlaySide
{
    Right,
    Left,
    Below,

    /// <summary>No side fits: over part of the owner, bounded to the work area (internal scroll).</summary>
    Over,
}

/// <summary>Placement of an anchored overlay. Pure: all values in the same DIP space.</summary>
public static class OverlayPlacement
{
    public const double Gap = 6;

    /// <summary>
    /// Right, then left, then below the anchor; otherwise over the anchor's right part. Always inside the work area;
    /// the returned height may be smaller than the overlay (it then scrolls inside).
    /// </summary>
    public static (WindowBounds Bounds, OverlaySide Side) Compute(WindowBounds anchor, double width, double height, WindowBounds workArea)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(workArea);
        var w = Math.Min(Math.Max(1, width), workArea.Width);
        var h = Math.Min(Math.Max(1, height), workArea.Height);
        var right = workArea.Left + workArea.Width;
        var bottom = workArea.Top + workArea.Height;
        double ClampX(double x) => Math.Clamp(x, workArea.Left, right - w);
        double ClampY(double y) => Math.Clamp(y, workArea.Top, bottom - h);

        if (anchor.Left + anchor.Width + Gap + w <= right)
        {
            return (new WindowBounds(anchor.Left + anchor.Width + Gap, ClampY(anchor.Top), w, h), OverlaySide.Right);
        }

        if (anchor.Left - Gap - w >= workArea.Left)
        {
            return (new WindowBounds(anchor.Left - Gap - w, ClampY(anchor.Top), w, h), OverlaySide.Left);
        }

        if (anchor.Top + anchor.Height + Gap + h <= bottom)
        {
            return (new WindowBounds(ClampX(anchor.Left), anchor.Top + anchor.Height + Gap, w, h), OverlaySide.Below);
        }

        return (new WindowBounds(ClampX(anchor.Left + anchor.Width - w), ClampY(anchor.Top), w, h), OverlaySide.Over);
    }
}

/// <summary>
/// The optional availability check of one address, from the interface's own address on its own link: ARP, one ICMP echo,
/// then a few TCP connects. One explicit action, bounded, cancellable; never a scan and never another interface.
/// </summary>
public sealed class AddressAvailabilityChecker
{
    private readonly IProbe? _icmp;
    private readonly IAddressConflictProbe? _arp;
    private readonly ITcpReachabilityProbe? _tcp;
    private readonly Func<string, IReadOnlyList<IPAddress>> _otherLocalAddresses;

    public AddressAvailabilityChecker(IProbe? icmp, IAddressConflictProbe? arp, ITcpReachabilityProbe? tcp, Func<string, IReadOnlyList<IPAddress>> otherLocalAddresses)
    {
        _icmp = icmp;
        _arp = arp;
        _tcp = tcp;
        _otherLocalAddresses = otherLocalAddresses ?? throw new ArgumentNullException(nameof(otherLocalAddresses));
    }

    /// <summary>Local decision only (no traffic): own address, another local interface, link down, off-link.</summary>
    public ConflictVerdict? Precheck(IPAddress candidate, Ipv4Snapshot? current, string adapterId) =>
        ConflictRules.BeforeProbe(candidate, current, _otherLocalAddresses(adapterId));

    /// <summary>Runs the check; <paramref name="report"/> receives every row as it changes (on the caller's context).</summary>
    public async Task<IReadOnlyList<AvailabilityRow>> RunAsync(IPAddress candidate, Ipv4Snapshot current, string adapterId,
        Action<AvailabilityRow> report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(report);
        var rows = AvailabilityRules.Plan().ToList();
        void Set(AvailabilityRow row)
        {
            var i = rows.FindIndex(r => r.Method == row.Method && r.Port == row.Port);
            rows[i] = row;
            report(row);
        }

        if (Precheck(candidate, current, adapterId) is { } early)
        {
            var status = early.Outcome == ConflictOutcome.NotNeeded ? AvailabilityStatus.NotApplicable : AvailabilityStatus.Unavailable;
            var reason = early.Outcome switch
            {
                ConflictOutcome.NotNeeded => "Already this interface's address: not applicable.",
                ConflictOutcome.LocalDuplicate => "Not sent: another interface of this computer has this address.",
                _ => early.Message,
            };
            foreach (var row in AvailabilityRules.Skipped(status, reason))
            {
                Set(row);
            }

            return rows;
        }

        var source = current.PrimaryAddress!.Address;
        try
        {
            // ARP (on-link only, from the interface's own address)
            Set(rows[0] with { Status = AvailabilityStatus.Running });
            AddressCheck? arp = null;
            if (_arp is not null)
            {
                try
                {
                    arp = await _arp.CheckAsync(adapterId, candidate, cancellationToken).WaitAsync(AvailabilityRules.ArpTimeout, cancellationToken).ConfigureAwait(true);
                }
                catch (TimeoutException)
                {
                    arp = new AddressCheck(AddressCheckOutcome.NotChecked, "No ARP result in time.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    arp = new AddressCheck(AddressCheckOutcome.NotChecked, "ARP failed: " + ex.Message);
                }
            }

            Set(AvailabilityRules.FromArp(arp));

            // ICMP echo bound to the interface's address
            Set(rows[1] with { Status = AvailabilityStatus.Running });
            AvailabilityRow icmpRow;
            if (_icmp is null)
            {
                icmpRow = AvailabilityRules.FromIcmp(null);
            }
            else
            {
                try
                {
                    var context = MonitoringContext.Create(ProbeKind.Internet, adapterId, current.AdapterName, source, candidate.ToString(), interfaceBindingGuaranteed: true);
                    var response = await _icmp.ExecuteAsync(new ProbeRequest(context, 1, AvailabilityRules.IcmpTimeout, current.InterfaceIndex), cancellationToken).ConfigureAwait(true);
                    icmpRow = AvailabilityRules.FromIcmp(response.Outcome, response.RoundTripTime);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    icmpRow = AvailabilityRules.FromIcmp(ProbeOutcome.LocalError);
                }
            }

            Set(icmpRow);

            // TCP connects (bounded, in parallel, closed at once)
            if (_tcp is null)
            {
                foreach (var port in AvailabilityRules.TcpPorts)
                {
                    Set(AvailabilityRules.FromTcp(port, TcpReachability.Unavailable) with { Detail = "TCP checks are not available here." });
                }

                return rows;
            }

            var pending = new Dictionary<Task<TcpReachability>, int>();
            foreach (var port in AvailabilityRules.TcpPorts)
            {
                Set(new AvailabilityRow(AvailabilityMethod.Tcp, port, AvailabilityStatus.Running, string.Empty));
                var request = new TcpReachabilityRequest(adapterId, current.InterfaceIndex, source, candidate, port, AvailabilityRules.TcpTimeout);
                pending[Connect(request, cancellationToken)] = port;
            }

            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending.Keys).ConfigureAwait(true);
                var port = pending[done];
                pending.Remove(done);
                cancellationToken.ThrowIfCancellationRequested();
                Set(AvailabilityRules.FromTcp(port, await done.ConfigureAwait(true)));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            foreach (var row in rows.Where(r => !r.IsDone).ToArray())
            {
                Set(row with { Status = AvailabilityStatus.Cancelled, Detail = "Cancelled." });
            }
        }

        return rows;
    }

    private async Task<TcpReachability> Connect(TcpReachabilityRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await _tcp!.ConnectAsync(request, cancellationToken).WaitAsync(request.Timeout + TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return TcpReachability.TimedOut;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return TcpReachability.Error;
        }
    }
}

/// <summary>
/// The overlay: transition, only the changed values, concise notices, optional Check, Apply / Force Apply. Nothing is
/// written by Check or Cancel. Force Apply is the explicit acknowledgement of the shown risks; it cannot override
/// validation errors, a local duplicate, a stale or missing interface, or the helper's own checks.
/// </summary>
public sealed class ConfigurationOverlayViewModel : ObservableObject
{
    private readonly Ipv4Snapshot _current;
    private readonly Func<Ipv4ChangeRequest, Task<Ipv4ChangeResult>> _apply;
    private readonly Func<Ipv4Snapshot?> _reread;
    private readonly AddressAvailabilityChecker? _checker;
    private readonly IReadOnlySet<Ipv4Acknowledgement> _required;
    private readonly IReadOnlyList<string> _errors;
    private readonly IPAddress? _candidate;
    private readonly bool _ownAddress;
    private IReadOnlyList<AvailabilityRow> _checkRows = [];
    private AvailabilitySummary _summary = AvailabilitySummary.NotRun;
    private CancellationTokenSource? _checkCts;
    private int _checkVersion;
    private bool _isApplying;
    private bool _isDone;
    private bool _showDetails;
    private string? _staleText;
    private string? _errorText;
    private string? _statusText;
    private string? _successText;
    private Ipv4ChangeOutcome? _outcome;

    public ConfigurationOverlayViewModel(NetworkAdapterInfo adapter, Ipv4Snapshot current, ConfigurationOverlayKind kind, Ipv4Target target,
        Func<Ipv4ChangeRequest, Task<Ipv4ChangeResult>> apply, Func<Ipv4Snapshot?> reread, AddressAvailabilityChecker? checker)
    {
        Adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _current = current ?? throw new ArgumentNullException(nameof(current));
        Target = target ?? throw new ArgumentNullException(nameof(target));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _reread = reread ?? throw new ArgumentNullException(nameof(reread));
        _checker = checker;
        Kind = kind;

        var validation = Ipv4Validator.Validate(target, current);
        var errors = validation.Errors.ToList();
        _required = validation.Required;
        Warnings = validation.Warnings;
        _candidate = target is { AddressMode: Ipv4Mode.Static, Address: { } a } ? a : null;
        if (_candidate is { } candidate && checker?.Precheck(candidate, current, adapter.Id) is { } early)
        {
            _ownAddress = early.Outcome == ConflictOutcome.NotNeeded;
            if (early.Outcome == ConflictOutcome.LocalDuplicate)
            {
                errors.Add(early.Message); // decided locally, nothing sent: cannot be forced
            }
        }
        else
        {
            _ownAddress = _candidate is { } c && current.Addresses.Any(x => x.Address.Equals(c));
        }

        _errors = errors;
        Changes = kind == ConfigurationOverlayKind.Freeze
            ? []
            : Ipv4Diff.Compute(current, target)
                .Where(r => r.Changed && r.Field is not ("Address mode" or "DNS mode" or "IPv6"))
                .Select(r => new OverlayChange(r.Field, r.Before, r.After))
                .ToArray();
        DetailRows = Ipv4Diff.Compute(current, target);
        Notices = BuildNotices();

        CheckCommand = new AsyncRelayCommand(CheckAsync, () => CanCheck);
        ApplyCommand = new AsyncRelayCommand(() => ApplyAsync(force: false), () => CanAct && !RequiresForce);
        ForceApplyCommand = new AsyncRelayCommand(() => ApplyAsync(force: true), () => CanAct && RequiresForce);
        CancelCommand = new RelayCommand(Cancel, () => !_isApplying);
        ToggleDetailsCommand = new RelayCommand(() => ShowDetails = !ShowDetails);
    }

    public NetworkAdapterInfo Adapter { get; }

    public string AdapterId => Adapter.Id;

    public ConfigurationOverlayKind Kind { get; }

    public Ipv4Target Target { get; }

    /// <summary>The configuration this overlay was prepared from (its fingerprint is revalidated before writing).</summary>
    public Ipv4Snapshot Base => _current;

    public string Heading => "CONFIGURATION";

    public string Transition => $"{Mode(_current.AddressMode)} → {Mode(Target.AddressMode)}";

    public string Subtitle => Kind switch
    {
        ConfigurationOverlayKind.Freeze => "Keep current settings",
        ConfigurationOverlayKind.ReturnToDhcp => "Address and DNS from DHCP",
        ConfigurationOverlayKind.Restore => "Previous configuration",
        _ => Target is { AddressMode: Ipv4Mode.Static, Address: { } a }
            ? string.Create(CultureInfo.InvariantCulture, $"{a}/{Target.PrefixLength}")
            : "Address and DNS from DHCP",
    };

    /// <summary>Only the fields that change (old → new).</summary>
    public IReadOnlyList<OverlayChange> Changes { get; }

    public bool HasChanges => Changes.Count > 0;

    public IReadOnlyList<OverlayNotice> Notices { get; private set; }

    /// <summary>The former detailed review, on demand.</summary>
    public IReadOnlyList<Ipv4DiffRow> DetailRows { get; }

    public IReadOnlyList<string> Warnings { get; }

    public bool ShowDetails { get => _showDetails; set => SetProperty(ref _showDetails, value); }

    public RelayCommand ToggleDetailsCommand { get; }

    // ----- Check (optional) ---------------------------------------------------------------------------------

    /// <summary>A static target address exists and a checker is available: Check is offered.</summary>
    public bool ShowsCheck => _candidate is not null && _checker is not null;

    public bool CanCheck => ShowsCheck && !IsBlocked && !_isApplying && !_isDone && _staleText is null && !IsChecking;

    public bool IsChecking => _summary == AvailabilitySummary.Running;

    public bool HasCheckResults => _checkRows.Count > 0;

    public IReadOnlyList<AvailabilityRow> CheckRows { get => _checkRows; private set { if (SetProperty(ref _checkRows, value)) { OnPropertyChanged(nameof(HasCheckResults)); } } }

    public AvailabilitySummary Summary
    {
        get => _summary;
        private set
        {
            if (SetProperty(ref _summary, value))
            {
                OnPropertyChanged(nameof(IsChecking));
                OnPropertyChanged(nameof(CheckLine));
                OnPropertyChanged(nameof(CheckIsConflict));
                OnPropertyChanged(nameof(CheckIsClear));
                Raise();
            }
        }
    }

    public string CheckLine => _candidate is null ? string.Empty : AvailabilityRules.SummaryText(_summary, _candidate);

    public bool CheckIsConflict => _summary == AvailabilitySummary.ConflictEvidence;

    public bool CheckIsClear => _summary == AvailabilitySummary.NoConflictDetected;

    public AsyncRelayCommand CheckCommand { get; }

    private async Task CheckAsync()
    {
        if (!CanCheck || _candidate is not { } candidate || _checker is null)
        {
            return;
        }

        _checkCts?.Cancel();
        _checkCts?.Dispose();
        var cts = new CancellationTokenSource();
        _checkCts = cts;
        var version = ++_checkVersion;
        CheckRows = AvailabilityRules.Plan();
        Summary = AvailabilitySummary.Running;
        IReadOnlyList<AvailabilityRow> rows;
        try
        {
            rows = await _checker.RunAsync(candidate, _current, AdapterId, row =>
            {
                if (version == _checkVersion)
                {
                    CheckRows = CheckRows.Select(r => r.Method == row.Method && r.Port == row.Port ? row : r).ToArray();
                }
            }, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            rows = CheckRows.Select(r => r.IsDone ? r : r with { Status = AvailabilityStatus.Cancelled, Detail = "Cancelled." }).ToArray();
        }

        if (version == _checkVersion) // a later check, an apply or a context change makes this result irrelevant
        {
            CheckRows = rows;
            Summary = AvailabilityRules.Summarize(rows);
        }
    }

    /// <summary>Stops any running check and forgets its result (draft, adapter or network context changed, or Apply).</summary>
    private void InvalidateCheck(bool keepRows)
    {
        _checkVersion++;
        _checkCts?.Cancel();
        if (!keepRows)
        {
            CheckRows = [];
            Summary = AvailabilitySummary.NotRun;
        }
        else if (Summary == AvailabilitySummary.Running)
        {
            CheckRows = CheckRows.Select(r => r.IsDone ? r : r with { Status = AvailabilityStatus.Cancelled, Detail = "Cancelled." }).ToArray();
            Summary = AvailabilityRules.Summarize(CheckRows);
        }
    }

    // ----- Apply / Force Apply ------------------------------------------------------------------------------

    /// <summary>Validation errors, a local duplicate: nothing can be applied, not even forced.</summary>
    public bool IsBlocked => _errors.Count > 0;

    /// <summary>The DHCP lease address is kept as static (not reserved on the DHCP server).</summary>
    public bool LeaseRisk => _required.Contains(Ipv4Acknowledgement.LeaseAddressAsStatic);

    /// <summary>A new address the overlay has not shown to be free of conflict.</summary>
    public bool NeedsAvailability => _candidate is not null && !_ownAddress;

    /// <summary>Only an explicit Force Apply can proceed (lease risk, or no completed clear check of a new address).</summary>
    public bool RequiresForce => LeaseRisk || (NeedsAvailability && _summary != AvailabilitySummary.NoConflictDetected);

    public bool ShowsApply => !RequiresForce;

    public bool ShowsForce => RequiresForce;

    private bool CanAct => !IsBlocked && !_isApplying && !_isDone && _staleText is null;

    public AsyncRelayCommand ApplyCommand { get; }

    public AsyncRelayCommand ForceApplyCommand { get; }

    public RelayCommand CancelCommand { get; }

    public bool IsApplying { get => _isApplying; private set { if (SetProperty(ref _isApplying, value)) { Raise(); } } }

    public bool IsDone { get => _isDone; private set { if (SetProperty(ref _isDone, value)) { Raise(); } } }

    public Ipv4ChangeOutcome? Outcome { get => _outcome; private set => SetProperty(ref _outcome, value); }

    /// <summary>"Applying…" while the helper runs.</summary>
    public string? StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    /// <summary>Concise, actionable error after a failed or refused apply (the overlay stays open).</summary>
    public string? ErrorText { get => _errorText; private set { if (SetProperty(ref _errorText, value)) { OnPropertyChanged(nameof(HasError)); } } }

    public bool HasError => _errorText is not null;

    /// <summary>Read-back summary after success ("Static · 192.0.2.10/24", "DHCP on · no lease yet"…).</summary>
    public string? SuccessText { get => _successText; private set => SetProperty(ref _successText, value); }

    /// <summary>The interface or its configuration changed since the overlay was prepared: nothing can be applied.</summary>
    public string? StaleText { get => _staleText; private set { if (SetProperty(ref _staleText, value)) { OnPropertyChanged(nameof(IsStale)); Raise(); } } }

    public bool IsStale => _staleText is not null;

    /// <summary>Applied (true) — the host collapses the overlay and the module shows a brief success.</summary>
    public event EventHandler<bool>? Completed;

    /// <summary>Cancelled / closed without writing.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>The request an apply sends (exposed for tests).</summary>
    public Ipv4ChangeRequest BuildRequest() => new()
    {
        RequestId = Guid.NewGuid(),
        Operation = Kind == ConfigurationOverlayKind.Restore ? Ipv4Operation.Restore : Ipv4Operation.Apply,
        AdapterId = Adapter.Id,
        AdapterName = Adapter.Name,
        ExpectedFingerprint = _current.Fingerprint(),
        Target = Target,
        Acknowledgements = new HashSet<Ipv4Acknowledgement>(_required), // the explicit Apply / Force Apply on the shown notices
    };

    private async Task ApplyAsync(bool force)
    {
        if (!CanAct || force != RequiresForce)
        {
            return;
        }

        InvalidateCheck(keepRows: true); // no late check result can interfere; no probe is sent by an apply
        ErrorText = null;
        IsApplying = true;
        StatusText = "Applying… Windows may ask for administrator approval.";
        try
        {
            var fresh = _reread();
            if (fresh is null)
            {
                ErrorText = "The interface is no longer available. Nothing was changed.";
                return;
            }

            if (!string.Equals(fresh.Fingerprint(), _current.Fingerprint(), StringComparison.Ordinal))
            {
                StaleText = "The interface changed since this was prepared. Nothing was changed — close and try again.";
                return;
            }

            var request = BuildRequest();
            Ipv4ChangeResult result;
            try
            {
                result = await _apply(request).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                result = Ipv4ChangeResult.NotWritten(request.RequestId, Ipv4ChangeOutcome.Unavailable, "The change could not be sent: " + ex.Message);
            }

            Outcome = result.Outcome;
            if (result.Outcome == Ipv4ChangeOutcome.Applied)
            {
                SuccessText = Describe(result.After);
                IsDone = true;
                Completed?.Invoke(this, true);
                return;
            }

            ErrorText = result.Outcome switch
            {
                Ipv4ChangeOutcome.Cancelled or Ipv4ChangeOutcome.Rejected or Ipv4ChangeOutcome.Unavailable => "Nothing was changed. " + result.Message,
                Ipv4ChangeOutcome.RolledBack => "The change failed and was undone. " + result.Message,
                _ => "⚠ " + result.Message,
            };
        }
        finally
        {
            StatusText = null;
            IsApplying = false;
        }
    }

    /// <summary>Cancel / Escape / ×: never writes; stops a running check.</summary>
    public void Cancel()
    {
        if (_isApplying)
        {
            return;
        }

        InvalidateCheck(keepRows: false);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The host lost its anchor for good: closes without writing (an apply already sent continues in the module).</summary>
    public void Dismiss()
    {
        InvalidateCheck(keepRows: false);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The module's interface or configuration changed: any check result is dropped and apply is disabled.</summary>
    /// <param name="reason">Shown in the overlay.</param>
    public void MarkStale(string reason)
    {
        if (_isApplying || _isDone)
        {
            return;
        }

        InvalidateCheck(keepRows: false);
        StaleText = reason;
    }

    private IReadOnlyList<OverlayNotice> BuildNotices()
    {
        var list = new List<OverlayNotice>();
        list.AddRange(_errors.Select(e => new OverlayNotice(OverlayNoticeLevel.Error, e, e)));
        string Detail(string key) => Warnings.FirstOrDefault(w => w.Contains(key, StringComparison.Ordinal)) ?? string.Empty;
        if (LeaseRisk)
        {
            list.Add(new OverlayNotice(OverlayNoticeLevel.Warning, "DHCP lease · Reservation recommended",
                "Freezing does not reserve this address on the DHCP server: it may later lease it to another device (conflict). Reserve it on the DHCP server, or use an address outside the pool. " + Detail("leased")));
        }

        if (_required.Contains(Ipv4Acknowledgement.DefaultRouteChange))
        {
            list.Add(new OverlayNotice(OverlayNoticeLevel.Warning, "Default gateway changes", Detail("default route")));
        }

        if (_required.Contains(Ipv4Acknowledgement.ReturnToDhcp))
        {
            list.Add(new OverlayNotice(OverlayNoticeLevel.Info, "New lease from the DHCP server · not instantaneous", Detail("Return to DHCP")));
        }

        return list;
    }

    private static string Mode(Ipv4Mode mode) => mode switch
    {
        Ipv4Mode.Automatic => "DHCP",
        Ipv4Mode.Static => "Static",
        _ => "Unknown",
    };

    /// <summary>What the read-back shows — never claims a lease that is not there.</summary>
    public static string Describe(Ipv4Snapshot? after)
    {
        if (after is null)
        {
            return "Applied (no read-back yet).";
        }

        var primary = after.PrimaryAddress;
        return after.AddressMode switch
        {
            Ipv4Mode.Automatic => primary is null ? "DHCP on · no lease yet" : $"DHCP · {primary.Address}",
            Ipv4Mode.Static => primary is null ? "Static" : string.Create(CultureInfo.InvariantCulture, $"Static · {primary.Address}/{primary.PrefixLength}"),
            _ => "Applied.",
        };
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(RequiresForce));
        OnPropertyChanged(nameof(ShowsApply));
        OnPropertyChanged(nameof(ShowsForce));
        CheckCommand?.RaiseCanExecuteChanged();
        ApplyCommand?.RaiseCanExecuteChanged();
        ForceApplyCommand?.RaiseCanExecuteChanged();
        CancelCommand?.RaiseCanExecuteChanged();
    }
}
