using System.Globalization;
using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>Where the editor was opened from.</summary>
public enum Ipv4EditorKind
{
    /// <summary>"Edit IP".</summary>
    Edit,

    /// <summary>"Return to DHCP".</summary>
    ReturnToDhcp,

    /// <summary>"Restore previous configuration".</summary>
    Restore,

    /// <summary>Applying a saved profile.</summary>
    Profile,
}

/// <summary>Editor steps: edit the draft, review the before / after, apply, see the read-back.</summary>
public enum Ipv4EditorStep
{
    Edit,
    Review,
    Applying,
    Done,
}

/// <summary>
/// The IPv4 editor dialog. The target interface is fixed when the dialog opens (GUID shown) and never changes.
/// Nothing is written before the Review step and an explicit Apply; risky changes need a ticked confirmation.
/// "Use current DHCP configuration" only fills the draft. IPv6 is never edited.
/// </summary>
public sealed class Ipv4EditViewModel : ObservableObject
{
    private readonly Ipv4Snapshot _current;
    private readonly Func<Ipv4ChangeRequest, Task<Ipv4ChangeResult>> _apply;
    private readonly IAddressConflictProbe? _probe;
    private readonly Func<string, Ipv4Target, string?>? _saveProfile;
    private bool _addressAutomatic;
    private bool _dnsAutomatic;
    private string _addressText = string.Empty;
    private string _prefixText = string.Empty;
    private string _gatewayText = string.Empty;
    private string _gatewayMetricText = string.Empty;
    private string _dnsText = string.Empty;
    private IReadOnlyList<string> _notes = [];
    private IReadOnlyList<string> _errors = [];
    private IReadOnlyList<string> _warnings = [];
    private IReadOnlyList<Ipv4DiffRow> _diff = [];
    private IReadOnlySet<Ipv4Acknowledgement> _required = new HashSet<Ipv4Acknowledgement>();
    private bool _leaseAck;
    private bool _routeAck;
    private bool _dhcpAck;
    private Ipv4EditorStep _step = Ipv4EditorStep.Edit;
    private Ipv4Target? _target;
    private string? _checkText;
    private string? _resultText;
    private Ipv4ChangeOutcome? _outcome;
    private string? _afterText;
    private string? _stepsText;
    private string _profileName = string.Empty;
    private string? _profileText;
    private bool _loading;
    private readonly Func<IPAddress, CancellationToken, Task<ConflictVerdict>>? _conflictCheck;
    private ConflictVerdict? _conflict;
    private bool _conflictRunning;
    private bool _conflictAck;
    private int _conflictVersion;

    /// <param name="adapter">Target interface (fixed for the life of the dialog).</param>
    /// <param name="current">Its configuration when the dialog opened (the helper checks it is still the same).</param>
    /// <param name="kind">Entry point.</param>
    /// <param name="initial">Draft to start from (profile, previous configuration…); null: the current configuration.</param>
    /// <param name="apply">Sends the request to the elevated helper and returns the read-back result.</param>
    /// <param name="probe">Best-effort address check, or null.</param>
    /// <param name="saveProfile">Saves the draft as a profile (returns an error message or null), or null.</param>
    /// <param name="conflictCheck">Pre-write address check (local duplicates, on-link ICMP + ARP), or null.</param>
    /// <param name="startAtReview">Open directly on the review (draft edited in the module).</param>
    public Ipv4EditViewModel(NetworkAdapterInfo adapter, Ipv4Snapshot current, Ipv4EditorKind kind, Ipv4Target? initial,
        Func<Ipv4ChangeRequest, Task<Ipv4ChangeResult>> apply, IAddressConflictProbe? probe = null, Func<string, Ipv4Target, string?>? saveProfile = null,
        Func<IPAddress, CancellationToken, Task<ConflictVerdict>>? conflictCheck = null, bool startAtReview = false)
    {
        _conflictCheck = conflictCheck;
        ArgumentNullException.ThrowIfNull(adapter);
        Adapter = adapter;
        _current = current ?? throw new ArgumentNullException(nameof(current));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _probe = probe;
        _saveProfile = saveProfile;
        Kind = kind;

        UseCurrentCommand = new RelayCommand(UseCurrent, () => _step == Ipv4EditorStep.Edit);
        ReviewCommand = new RelayCommand(Review, () => _step == Ipv4EditorStep.Edit && _target is not null && _errors.Count == 0);
        BackCommand = new RelayCommand(() => Step = Ipv4EditorStep.Edit, () => _step == Ipv4EditorStep.Review);
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => _step == Ipv4EditorStep.Review && AllAcknowledged && ConflictAllowsApply);
        CheckAddressCommand = new AsyncRelayCommand(CheckAddressAsync, () => _probe is not null && !_addressAutomatic && Ipv4Math.TryParseAddress(_addressText, out _));
        SaveProfileCommand = new RelayCommand(SaveProfile, () => _saveProfile is not null && _target is not null && _errors.Count == 0);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty), () => _step != Ipv4EditorStep.Applying);

        _loading = true;
        try
        {
            if (kind == Ipv4EditorKind.ReturnToDhcp)
            {
                AddressAutomatic = true;
                DnsAutomatic = true;
            }
            else
            {
                Load(initial ?? Ipv4Target.FromSnapshot(current) ?? new Ipv4Target { AddressMode = current.AddressMode == Ipv4Mode.Static ? Ipv4Mode.Static : Ipv4Mode.Automatic });
            }
        }
        finally
        {
            _loading = false;
        }

        Validate();
        if (startAtReview)
        {
            Review();
        }
    }

    public NetworkAdapterInfo Adapter { get; }

    public Ipv4EditorKind Kind { get; }

    public string Title => Kind switch
    {
        Ipv4EditorKind.ReturnToDhcp => "Return to DHCP",
        Ipv4EditorKind.Restore => "Restore previous configuration",
        Ipv4EditorKind.Profile => "Apply IP profile",
        _ => "Edit IPv4 configuration",
    };

    /// <summary>"Wi-Fi — Intel(R) Wi-Fi 6E AX211" (the exact target).</summary>
    public string TargetText => $"{Adapter.Name} — {Adapter.Description}";

    public string TargetGuid => Adapter.Id;

    public string TargetState => Adapter.IsUp ? "Connected" : "Disconnected";

    /// <summary>Current configuration, in one line.</summary>
    public string CurrentText
    {
        get
        {
            var c = CultureInfo.InvariantCulture;
            var address = _current.Addresses.Count == 0 ? "no IPv4 address" : string.Join(", ", _current.Addresses);
            return string.Create(c,
                $"{Ipv4Diff.ModeText(_current.AddressMode)} — {address}; gateway {(_current.Gateways.Count == 0 ? "none" : string.Join(", ", _current.Gateways))}; DNS {Ipv4Diff.ModeText(_current.DnsMode).ToLowerInvariant()}: {(_current.DnsServers.Count == 0 ? "none" : string.Join(", ", _current.DnsServers))}");
        }
    }

    public string Ipv6Note => _current.IPv6Addresses.Count == 0
        ? "IPv6 is not changed."
        : $"IPv6 is not changed ({_current.IPv6Addresses.Count} address(es) stay as they are).";

    // ----- Draft -------------------------------------------------------------------------------------------

    /// <summary>Obtain the IPv4 address automatically (DHCP).</summary>
    public bool AddressAutomatic
    {
        get => _addressAutomatic;
        set
        {
            if (SetProperty(ref _addressAutomatic, value))
            {
                if (!value)
                {
                    DnsAutomatic = false; // Windows: a static address never gets DNS servers from DHCP
                }

                OnPropertyChanged(nameof(IsStatic));
                OnPropertyChanged(nameof(CanUseAutomaticDns));
                Changed();
            }
        }
    }

    public bool IsStatic => !_addressAutomatic;

    /// <summary>Automatic DNS is only possible with an automatic address.</summary>
    public bool CanUseAutomaticDns => _addressAutomatic;

    public bool DnsAutomatic
    {
        get => _dnsAutomatic;
        set
        {
            if (value && !_addressAutomatic)
            {
                value = false;
            }

            if (SetProperty(ref _dnsAutomatic, value))
            {
                OnPropertyChanged(nameof(IsDnsManual));
                Changed();
            }
        }
    }

    public bool IsDnsManual => !_dnsAutomatic;

    public string AddressText { get => _addressText; set { if (SetProperty(ref _addressText, value ?? string.Empty)) { Changed(); } } }

    /// <summary>"24", "/24" or "255.255.255.0".</summary>
    public string PrefixText { get => _prefixText; set { if (SetProperty(ref _prefixText, value ?? string.Empty)) { Changed(); } } }

    /// <summary>Empty: no gateway.</summary>
    public string GatewayText { get => _gatewayText; set { if (SetProperty(ref _gatewayText, value ?? string.Empty)) { Changed(); } } }

    /// <summary>Empty: automatic metric.</summary>
    public string GatewayMetricText { get => _gatewayMetricText; set { if (SetProperty(ref _gatewayMetricText, value ?? string.Empty)) { Changed(); } } }

    /// <summary>One DNS server per line (commas also accepted); empty: no DNS server.</summary>
    public string DnsText { get => _dnsText; set { if (SetProperty(ref _dnsText, value ?? string.Empty)) { Changed(); } } }

    /// <summary>Subnet details for the typed address and prefix ("Network 192.168.1.0/24 · broadcast 192.168.1.255").</summary>
    public string SubnetText
    {
        get
        {
            if (!Ipv4Math.TryParseAddress(_addressText, out var a) || !Ipv4Math.TryParsePrefix(_prefixText, out var p) || p < 1)
            {
                return string.Empty;
            }

            var c = CultureInfo.InvariantCulture;
            return p switch
            {
                32 => string.Create(c, $"Mask {Ipv4Math.Mask(p)} (/32): single host."),
                31 => string.Create(c, $"Mask {Ipv4Math.Mask(p)} (/31): point-to-point, {Ipv4Math.Network(a, p)} and {Ipv4Math.Broadcast(a, p)} both usable."),
                _ => string.Create(c, $"Mask {Ipv4Math.Mask(p)} (/{p}) · network {Ipv4Math.Network(a, p)} · broadcast {Ipv4Math.Broadcast(a, p)}"),
            };
        }
    }

    /// <summary>What "Use current DHCP configuration" left out, and why.</summary>
    public IReadOnlyList<string> Notes { get => _notes; private set => SetProperty(ref _notes, value); }

    public IReadOnlyList<string> Errors { get => _errors; private set => SetProperty(ref _errors, value); }

    public IReadOnlyList<string> Warnings { get => _warnings; private set => SetProperty(ref _warnings, value); }

    /// <summary>Raised after "Use current DHCP configuration": the view selects the last octet of the address.</summary>
    public event EventHandler? FocusLastOctetRequested;

    public RelayCommand UseCurrentCommand { get; }

    /// <summary>Copies the current address, mask, gateway and DNS into a static draft (nothing is written).</summary>
    public void UseCurrent()
    {
        var draft = Ipv4Target.StaticDraftFrom(_current, out var notes);
        _loading = true;
        try
        {
            Load(draft);
        }
        finally
        {
            _loading = false;
        }

        Notes = notes;
        Validate();
        FocusLastOctetRequested?.Invoke(this, EventArgs.Empty);
    }

    // ----- Address check ------------------------------------------------------------------------------------

    public string? CheckText { get => _checkText; private set => SetProperty(ref _checkText, value); }

    public AsyncRelayCommand CheckAddressCommand { get; }

    private async Task CheckAddressAsync()
    {
        if (_probe is null || !Ipv4Math.TryParseAddress(_addressText, out var address))
        {
            return;
        }

        CheckText = "Checking…";
        try
        {
            var result = await _probe.CheckAsync(Adapter.Id, address, CancellationToken.None).ConfigureAwait(true);
            CheckText = result.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            CheckText = "The check could not be made: " + ex.Message;
        }
    }

    // ----- Review -------------------------------------------------------------------------------------------

    public Ipv4EditorStep Step
    {
        get => _step;
        private set
        {
            if (SetProperty(ref _step, value))
            {
                OnPropertyChanged(nameof(IsEditing));
                OnPropertyChanged(nameof(IsReviewing));
                OnPropertyChanged(nameof(IsApplying));
                OnPropertyChanged(nameof(IsDone));
                RefreshCommands();
            }
        }
    }

    public bool IsEditing => _step == Ipv4EditorStep.Edit;

    public bool IsReviewing => _step == Ipv4EditorStep.Review;

    public bool IsApplying => _step == Ipv4EditorStep.Applying;

    public bool IsDone => _step == Ipv4EditorStep.Done;

    public IReadOnlyList<Ipv4DiffRow> Diff { get => _diff; private set => SetProperty(ref _diff, value); }

    public bool NeedsLeaseAck => _required.Contains(Ipv4Acknowledgement.LeaseAddressAsStatic);

    public bool NeedsRouteAck => _required.Contains(Ipv4Acknowledgement.DefaultRouteChange);

    public bool NeedsDhcpAck => _required.Contains(Ipv4Acknowledgement.ReturnToDhcp);

    public bool LeaseAck { get => _leaseAck; set { if (SetProperty(ref _leaseAck, value)) { RefreshCommands(); } } }

    public bool RouteAck { get => _routeAck; set { if (SetProperty(ref _routeAck, value)) { RefreshCommands(); } } }

    public bool DhcpAck { get => _dhcpAck; set { if (SetProperty(ref _dhcpAck, value)) { RefreshCommands(); } } }

    public bool AllAcknowledged => (!NeedsLeaseAck || _leaseAck) && (!NeedsRouteAck || _routeAck) && (!NeedsDhcpAck || _dhcpAck);

    public RelayCommand ReviewCommand { get; }

    public RelayCommand BackCommand { get; }

    public AsyncRelayCommand ApplyCommand { get; }

    public RelayCommand CloseCommand { get; }

    /// <summary>The view closes the dialog.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>The requested configuration, when the draft parses.</summary>
    public Ipv4Target? Target => _target;

    private void Review()
    {
        Validate();
        if (_target is null || _errors.Count > 0)
        {
            return;
        }

        Diff = Ipv4Diff.Compute(_current, _target);
        LeaseAck = RouteAck = DhcpAck = false;
        Step = Ipv4EditorStep.Review;
        _ = RunConflictCheckAsync(_target);
    }

    // ----- Pre-write conflict check ---------------------------------------------------------------------------

    /// <summary>Result of the pre-write check, or null (not needed, not run yet).</summary>
    public ConflictVerdict? Conflict { get => _conflict; private set { if (SetProperty(ref _conflict, value)) { RaiseConflict(); } } }

    public bool IsCheckingConflict { get => _conflictRunning; private set { if (SetProperty(ref _conflictRunning, value)) { RaiseConflict(); } } }

    /// <summary>"Checking 192.168.1.50 on this link…", the verdict, or null.</summary>
    public string? ConflictText => _conflictRunning ? "Checking the address on this interface's link (one ping, one ARP request)…" : _conflict?.Message;

    public bool ConflictBlocks => _conflict?.Blocks == true;

    public bool NeedsConflictAck => _conflict?.NeedsConfirmation == true;

    /// <summary>"Proceed without verification" when the address could not be checked.</summary>
    public bool ConflictAck { get => _conflictAck; set { if (SetProperty(ref _conflictAck, value)) { RaiseConflict(); } } }

    /// <summary>Apply is possible: no check needed, or checked without positive conflict (and confirmed when unverifiable).</summary>
    public bool ConflictAllowsApply =>
        _conflictCheck is null || _target is not { AddressMode: Ipv4Mode.Static }
        || (!_conflictRunning && _conflict is { } verdict && !verdict.Blocks && (!verdict.NeedsConfirmation || _conflictAck));

    private async Task RunConflictCheckAsync(Ipv4Target target)
    {
        var version = ++_conflictVersion;
        Conflict = null;
        ConflictAck = false;
        if (_conflictCheck is null || target.AddressMode != Ipv4Mode.Static || target.Address is not { } address)
        {
            return;
        }

        IsCheckingConflict = true;
        ConflictVerdict verdict;
        try
        {
            verdict = await _conflictCheck(address, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            verdict = new ConflictVerdict(ConflictOutcome.UnableToVerify, "Unable to verify: " + ex.Message);
        }

        if (version == _conflictVersion)
        {
            Conflict = verdict;
            IsCheckingConflict = false;
        }
    }

    private void RaiseConflict()
    {
        OnPropertyChanged(nameof(ConflictText));
        OnPropertyChanged(nameof(ConflictBlocks));
        OnPropertyChanged(nameof(NeedsConflictAck));
        OnPropertyChanged(nameof(ConflictAllowsApply));
        ApplyCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>The request Apply sends (exposed for tests); null when not ready.</summary>
    public Ipv4ChangeRequest? BuildRequest() => _target is null || _errors.Count > 0
        ? null
        : new Ipv4ChangeRequest
        {
            RequestId = Guid.NewGuid(),
            Operation = Kind == Ipv4EditorKind.Restore ? Ipv4Operation.Restore : Ipv4Operation.Apply,
            AdapterId = Adapter.Id,
            AdapterName = Adapter.Name,
            ExpectedFingerprint = _current.Fingerprint(),
            Target = _target,
            Acknowledgements = new HashSet<Ipv4Acknowledgement>(_required.Where(r => r switch
            {
                Ipv4Acknowledgement.LeaseAddressAsStatic => _leaseAck,
                Ipv4Acknowledgement.DefaultRouteChange => _routeAck,
                _ => _dhcpAck,
            })),
        };

    // ----- Apply and result ----------------------------------------------------------------------------------

    public string? ResultText { get => _resultText; private set => SetProperty(ref _resultText, value); }

    public Ipv4ChangeOutcome? Outcome { get => _outcome; private set => SetProperty(ref _outcome, value); }

    /// <summary>Configuration read back after the change.</summary>
    public string? AfterText { get => _afterText; private set => SetProperty(ref _afterText, value); }

    /// <summary>Steps executed by the helper, with their exit codes.</summary>
    public string? StepsText { get => _stepsText; private set => SetProperty(ref _stepsText, value); }

    private async Task ApplyAsync()
    {
        if (BuildRequest() is not { } request || !AllAcknowledged || !ConflictAllowsApply)
        {
            return;
        }

        Step = Ipv4EditorStep.Applying;
        ResultText = "Waiting for the administrator prompt and the change…";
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
        ResultText = result.Outcome switch
        {
            Ipv4ChangeOutcome.Applied => "✔ " + result.Message,
            Ipv4ChangeOutcome.Cancelled or Ipv4ChangeOutcome.Rejected or Ipv4ChangeOutcome.Unavailable => "Nothing was changed. " + result.Message,
            Ipv4ChangeOutcome.RolledBack => "The change failed and was undone. " + result.Message,
            Ipv4ChangeOutcome.RollbackFailed => "⚠ " + result.Message,
            _ => "⚠ " + result.Message,
        };
        AfterText = result.After is { } after
            ? string.Create(CultureInfo.InvariantCulture,
                $"{Ipv4Diff.ModeText(after.AddressMode)} — {(after.Addresses.Count == 0 ? "no IPv4 address yet" : string.Join(", ", after.Addresses))}; gateway {(after.Gateways.Count == 0 ? "none" : string.Join(", ", after.Gateways))}; DNS {(after.DnsServers.Count == 0 ? "none" : string.Join(", ", after.DnsServers))}")
            : null;
        StepsText = result.Steps.Count + result.RollbackSteps.Count == 0 ? null : string.Join("\n",
            result.Steps.Select(s => Line(s, string.Empty)).Concat(result.RollbackSteps.Select(s => Line(s, "Rollback: "))));
        Step = Ipv4EditorStep.Done;
    }

    private static string Line(Ipv4StepRecord step, string prefix) =>
        string.Create(CultureInfo.InvariantCulture, $"{prefix}{step.Description} — {(step.Succeeded ? "OK" : $"failed (exit code {step.ExitCode}) {step.Output}")}");

    // ----- Save as profile -----------------------------------------------------------------------------------

    public string ProfileName { get => _profileName; set => SetProperty(ref _profileName, value ?? string.Empty); }

    public string? ProfileText { get => _profileText; private set => SetProperty(ref _profileText, value); }

    public RelayCommand SaveProfileCommand { get; }

    public bool CanSaveProfile => _saveProfile is not null;

    private void SaveProfile()
    {
        if (_saveProfile is null || _target is null)
        {
            return;
        }

        var error = _saveProfile(_profileName, _target);
        ProfileText = error ?? $"Saved as profile \"{_profileName.Trim()}\" (nothing applied).";
    }

    // ----- Parsing and validation -----------------------------------------------------------------------------

    private void Load(Ipv4Target target)
    {
        var c = CultureInfo.InvariantCulture;
        AddressAutomatic = target.AddressMode != Ipv4Mode.Static;
        DnsAutomatic = target.DnsMode == Ipv4Mode.Automatic && AddressAutomatic;
        AddressText = target.Address?.ToString() ?? string.Empty;
        PrefixText = target.AddressMode == Ipv4Mode.Static && target.PrefixLength > 0 ? Ipv4Math.Mask(target.PrefixLength).ToString() : string.Empty;
        GatewayText = target.Gateway?.ToString() ?? string.Empty;
        GatewayMetricText = target.GatewayMetric?.ToString(c) ?? string.Empty;
        DnsText = string.Join(Environment.NewLine, target.DnsServers);
    }

    private void Changed()
    {
        if (_loading)
        {
            return;
        }

        OnPropertyChanged(nameof(SubnetText));
        CheckText = null;
        ProfileText = null;
        Validate();
    }

    /// <summary>Parses the draft and validates it against the current configuration.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        var target = new Ipv4Target
        {
            AddressMode = _addressAutomatic ? Ipv4Mode.Automatic : Ipv4Mode.Static,
            DnsMode = _dnsAutomatic ? Ipv4Mode.Automatic : Ipv4Mode.Static,
        };

        if (!_addressAutomatic)
        {
            IPAddress? address = null;
            if (!Ipv4Math.TryParseAddress(_addressText, out var a))
            {
                errors.Add("IPv4 address: enter four numbers from 0 to 255 separated by dots (for example 192.168.1.50).");
            }
            else
            {
                address = a;
            }

            var prefix = 0;
            if (!Ipv4Math.TryParsePrefix(_prefixText, out var p))
            {
                errors.Add("Subnet mask: enter a mask such as 255.255.255.0 (contiguous) or a prefix such as /24.");
            }
            else
            {
                prefix = p;
            }

            IPAddress? gateway = null;
            if (!string.IsNullOrWhiteSpace(_gatewayText))
            {
                if (Ipv4Math.TryParseAddress(_gatewayText, out var g))
                {
                    gateway = g;
                }
                else
                {
                    errors.Add("Gateway: enter an IPv4 address, or leave it empty for no gateway.");
                }
            }

            int? metric = null;
            if (!string.IsNullOrWhiteSpace(_gatewayMetricText))
            {
                if (int.TryParse(_gatewayMetricText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var m))
                {
                    metric = m;
                }
                else
                {
                    errors.Add("Gateway metric: enter a whole number from 1 to 9999, or leave it empty for automatic.");
                }
            }

            target = target with { Address = address, PrefixLength = prefix, Gateway = gateway, GatewayMetric = metric };
        }

        if (!_dnsAutomatic)
        {
            var dns = new List<IPAddress>();
            foreach (var token in _dnsText.Split(new[] { '\r', '\n', ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Ipv4Math.TryParseAddress(token, out var d))
                {
                    dns.Add(d);
                }
                else
                {
                    errors.Add($"DNS server \"{token}\" is not an IPv4 address.");
                }
            }

            target = target with { DnsServers = dns };
        }

        var warnings = new List<string>();
        var required = new HashSet<Ipv4Acknowledgement>();
        if (errors.Count == 0)
        {
            var validation = Ipv4Validator.Validate(target, _current);
            errors.AddRange(validation.Errors);
            warnings.AddRange(validation.Warnings);
            required.UnionWith(validation.Required);
        }

        _target = errors.Count == 0 ? target : null;
        _required = required;
        Errors = errors;
        Warnings = warnings;
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(NeedsLeaseAck));
        OnPropertyChanged(nameof(NeedsRouteAck));
        OnPropertyChanged(nameof(NeedsDhcpAck));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(AllAcknowledged));
        UseCurrentCommand?.RaiseCanExecuteChanged();
        ReviewCommand?.RaiseCanExecuteChanged();
        BackCommand?.RaiseCanExecuteChanged();
        ApplyCommand?.RaiseCanExecuteChanged();
        CheckAddressCommand?.RaiseCanExecuteChanged();
        SaveProfileCommand?.RaiseCanExecuteChanged();
        CloseCommand?.RaiseCanExecuteChanged();
    }
}
