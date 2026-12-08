using System.Globalization;
using EvaPulse.Core.Configuration;

namespace EvaPulse.Presentation;

/// <summary>
/// Editable copy of the settings for the Settings window. Text boxes are strings so the user can type
/// freely; <see cref="TryBuild"/> parses and validates everything and lists every problem at once.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    private int _icmpIntervalMs;
    private string _dnsIntervalMs = string.Empty;
    private string _timeoutMs = string.Empty;
    private int _chartHistorySeconds;
    private string _internetTarget = string.Empty;
    private string _gatewayOverride = string.Empty;
    private string _dnsServerOverride = string.Empty;
    private string _dnsQueryName = string.Empty;
    private string _failureThreshold = string.Empty;
    private string _degradedPercent = string.Empty;
    private string _degradedMinimumSamples = string.Empty;
    private bool _gatewayProbe;
    private bool _internetProbe;
    private bool _dnsProbe;
    private bool _audibleAlert;
    private bool _publicIp;
    private IReadOnlyList<string> _errors = [];

    public SettingsViewModel(MonitoringSettings current, string locationText)
    {
        ArgumentNullException.ThrowIfNull(current);
        Original = current;
        LocationText = locationText;
        Load(current);
        ResetCommand = new RelayCommand(() => Load(new MonitoringSettings
        {
            SelectedAdapterId = Original.SelectedAdapterId,
            SelectedAdapterName = Original.SelectedAdapterName,
        }));
    }

    public MonitoringSettings Original { get; }

    /// <summary>Where the settings file is and why (shown at the bottom of the window).</summary>
    public string LocationText { get; }

    public IReadOnlyList<int> IcmpIntervalOptions { get; } = [100, 200, 500, 1000];

    public IReadOnlyList<int> ChartHistoryOptions { get; } = [30, 60, 300, 900];

    public RelayCommand ResetCommand { get; }

    public int IcmpIntervalMs { get => _icmpIntervalMs; set => SetProperty(ref _icmpIntervalMs, value); }

    public string DnsIntervalMs { get => _dnsIntervalMs; set => SetProperty(ref _dnsIntervalMs, value); }

    public string TimeoutMs { get => _timeoutMs; set => SetProperty(ref _timeoutMs, value); }

    public int ChartHistorySeconds { get => _chartHistorySeconds; set => SetProperty(ref _chartHistorySeconds, value); }

    public string InternetTarget { get => _internetTarget; set => SetProperty(ref _internetTarget, value); }

    public string GatewayOverride { get => _gatewayOverride; set => SetProperty(ref _gatewayOverride, value); }

    public string DnsServerOverride { get => _dnsServerOverride; set => SetProperty(ref _dnsServerOverride, value); }

    public string DnsQueryName { get => _dnsQueryName; set => SetProperty(ref _dnsQueryName, value); }

    public string FailureThreshold { get => _failureThreshold; set => SetProperty(ref _failureThreshold, value); }

    public string DegradedPercent { get => _degradedPercent; set => SetProperty(ref _degradedPercent, value); }

    public string DegradedMinimumSamples { get => _degradedMinimumSamples; set => SetProperty(ref _degradedMinimumSamples, value); }

    public bool GatewayProbe { get => _gatewayProbe; set => SetProperty(ref _gatewayProbe, value); }

    public bool InternetProbe { get => _internetProbe; set => SetProperty(ref _internetProbe, value); }

    public bool DnsProbe { get => _dnsProbe; set => SetProperty(ref _dnsProbe, value); }

    public bool AudibleAlert { get => _audibleAlert; set => SetProperty(ref _audibleAlert, value); }

    /// <summary>Opt-in HTTPS request to api.ipify.org; off by default.</summary>
    public bool PublicIp { get => _publicIp; set => SetProperty(ref _publicIp, value); }

    /// <summary>Every problem found by the last <see cref="TryBuild"/>.</summary>
    public IReadOnlyList<string> Errors
    {
        get => _errors;
        private set
        {
            if (SetProperty(ref _errors, value))
            {
                OnPropertyChanged(nameof(HasErrors));
            }
        }
    }

    public bool HasErrors => Errors.Count > 0;

    /// <summary>Parses and validates. On success <paramref name="settings"/> keeps the adapter choice unchanged.</summary>
    public bool TryBuild(out MonitoringSettings settings)
    {
        var errors = new List<string>();
        settings = Original;

        var dnsInterval = Number(DnsIntervalMs, "DNS interval", errors);
        var timeout = Number(TimeoutMs, "Probe timeout", errors);
        var threshold = Number(FailureThreshold, "Consecutive failure threshold", errors);
        var minimumSamples = Number(DegradedMinimumSamples, "Degraded minimum samples", errors);
        double? degraded = double.TryParse(DegradedPercent?.Replace(',', '.'), NumberStyles.Float, C, out var d) ? d : null;
        if (degraded is null)
        {
            errors.Add("Degraded threshold: enter a number (for example 5).");
        }

        if (errors.Count > 0)
        {
            Errors = errors;
            return false;
        }

        var candidate = Original with
        {
            IcmpInterval = TimeSpan.FromMilliseconds(IcmpIntervalMs),
            DnsInterval = TimeSpan.FromMilliseconds(dnsInterval!.Value),
            ProbeTimeout = TimeSpan.FromMilliseconds(timeout!.Value),
            ChartHistory = TimeSpan.FromSeconds(ChartHistorySeconds),
            InternetTarget = InternetTarget.Trim(),
            GatewayTargetOverride = Blank(GatewayOverride),
            DnsServerOverride = Blank(DnsServerOverride),
            DnsQueryHostname = DnsQueryName.Trim(),
            ConsecutiveFailureThreshold = threshold!.Value,
            DegradedFailurePercent = degraded!.Value,
            DegradedMinimumSamples = minimumSamples!.Value,
            GatewayProbeEnabled = GatewayProbe,
            InternetProbeEnabled = InternetProbe,
            DnsProbeEnabled = DnsProbe,
            AudibleAlertEnabled = AudibleAlert,
            PublicIpLookupEnabled = PublicIp,
        };

        var validation = candidate.Validate();
        Errors = validation;
        if (validation.Count > 0)
        {
            return false;
        }

        settings = candidate;
        return true;
    }

    private void Load(MonitoringSettings s)
    {
        IcmpIntervalMs = (int)s.IcmpInterval.TotalMilliseconds;
        DnsIntervalMs = ((int)s.DnsInterval.TotalMilliseconds).ToString(C);
        TimeoutMs = ((int)s.ProbeTimeout.TotalMilliseconds).ToString(C);
        ChartHistorySeconds = (int)s.ChartHistory.TotalSeconds;
        InternetTarget = s.InternetTarget;
        GatewayOverride = s.GatewayTargetOverride ?? string.Empty;
        DnsServerOverride = s.DnsServerOverride ?? string.Empty;
        DnsQueryName = s.DnsQueryHostname;
        FailureThreshold = s.ConsecutiveFailureThreshold.ToString(C);
        DegradedPercent = s.DegradedFailurePercent.ToString("0.##", C);
        DegradedMinimumSamples = s.DegradedMinimumSamples.ToString(C);
        GatewayProbe = s.GatewayProbeEnabled;
        InternetProbe = s.InternetProbeEnabled;
        DnsProbe = s.DnsProbeEnabled;
        AudibleAlert = s.AudibleAlertEnabled;
        PublicIp = s.PublicIpLookupEnabled;
        Errors = [];
    }

    private static int? Number(string? text, string name, List<string> errors)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.Integer, C, out var value))
        {
            return value;
        }

        errors.Add($"{name}: enter a whole number.");
        return null;
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
