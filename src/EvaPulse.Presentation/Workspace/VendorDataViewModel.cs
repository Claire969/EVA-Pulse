using System.Globalization;
using EvaPulse.Core.AccessPoints;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// First-run initialization of the MAC vendor database, shown as a non-blocking banner.
/// <list type="bullet">
/// <item>At start-up the installed listings are read in the background; nothing is downloaded automatically.</item>
/// <item>When they are missing or incomplete, the banner explains that the official IEEE public files will be
/// downloaded (no MAC address or BSSID is sent) and offers Download / Not now.</item>
/// <item>A failed download keeps the existing data, explains why, and offers Retry. Monitoring is never blocked.</item>
/// </list>
/// "Not now" hides the banner for this session; it is offered again at the next start while data is missing,
/// or on demand from the Access Point module menu.
/// </summary>
public sealed class VendorDataViewModel : ObservableObject
{
    /// <summary>What the download does, stated before anything is downloaded.</summary>
    public const string DownloadNotice =
        "EVA Pulse can download the official IEEE public manufacturer listings (4 CSV files, about 8 MB, from standards-oui.ieee.org) " +
        "to name access points by manufacturer. Only these public files are downloaded — no MAC address or BSSID is sent.";

    private readonly IMacVendorStore? _store;
    private readonly Action<MacVendorDatabase> _use;
    private CancellationTokenSource? _cancel;
    private VendorDataState _state = VendorDataState.NotChecked;
    private string _message = "Manufacturer database not checked yet.";
    private string? _progressText;
    private bool _dismissed;
    private int _usedCount = -1;

    /// <param name="store">Database on disk; null when unavailable (tests, no file system): nothing is offered.</param>
    /// <param name="use">Hands a loaded database to the access point directory (enriches unknown records, keeps aliases).</param>
    public VendorDataViewModel(IMacVendorStore? store, Action<MacVendorDatabase> use)
    {
        _store = store;
        _use = use ?? throw new ArgumentNullException(nameof(use));
        DownloadCommand = new AsyncRelayCommand(DownloadAsync, () => _store is not null && _state != VendorDataState.Downloading);
        DismissCommand = new RelayCommand(() => IsDismissed = true, () => _state != VendorDataState.Downloading);
        ShowCommand = new RelayCommand(() => IsDismissed = false);
    }

    public VendorDataState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsBannerVisible));
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanDownload));
                OnPropertyChanged(nameof(DownloadLabel));
                OnPropertyChanged(nameof(Title));
                DownloadCommand.RaiseCanExecuteChanged();
                DismissCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Status in plain English (also written to the event log by the caller).</summary>
    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    /// <summary>Current download step, or null.</summary>
    public string? ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }

    /// <summary>Banner title.</summary>
    public string Title => _state switch
    {
        VendorDataState.Downloading => "Downloading the manufacturer database…",
        VendorDataState.Failed => "Manufacturer database download failed",
        VendorDataState.Incomplete => "Manufacturer database incomplete",
        VendorDataState.Ready => "Manufacturer database ready",
        _ => "Manufacturer database not installed",
    };

    /// <summary>True while the banner should be shown.</summary>
    public bool IsBannerVisible => _store is not null && !_dismissed
        && _state is VendorDataState.Missing or VendorDataState.Incomplete or VendorDataState.Failed or VendorDataState.Downloading;

    public bool IsBusy => _state is VendorDataState.Loading or VendorDataState.Downloading;

    public bool CanDownload => _store is not null && _state is not (VendorDataState.Downloading or VendorDataState.Loading);

    /// <summary>"Download" first, "Retry" after a failure.</summary>
    public string DownloadLabel => _state == VendorDataState.Failed ? "_Retry" : "_Download";

    /// <summary>Hidden by "Not now" (this session only).</summary>
    public bool IsDismissed
    {
        get => _dismissed;
        set
        {
            if (SetProperty(ref _dismissed, value))
            {
                OnPropertyChanged(nameof(IsBannerVisible));
            }
        }
    }

    public AsyncRelayCommand DownloadCommand { get; }

    public RelayCommand DismissCommand { get; }

    /// <summary>Shows the banner again (Access Point module menu).</summary>
    public RelayCommand ShowCommand { get; }

    /// <summary>Raised with each status message, for the event log.</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>Reads the installed listings off the calling thread, then applies them. Never downloads.</summary>
    public async Task StartAsync()
    {
        if (_store is null)
        {
            return;
        }

        State = VendorDataState.Loading;
        Message = "Reading the manufacturer database…";
        var store = _store;
        var result = await Task.Run(() => store.Load()).ConfigureAwait(true);
        Apply(result);
    }

    /// <summary>Downloads the official listings (asked by the user). The UI and monitoring keep running.</summary>
    public async Task DownloadAsync()
    {
        if (_store is null || _state == VendorDataState.Downloading)
        {
            return;
        }

        _cancel?.Dispose();
        _cancel = new CancellationTokenSource();
        IsDismissed = false;
        State = VendorDataState.Downloading;
        Message = DownloadNotice;
        ProgressText = "Connecting…";
        var progress = new Progress<string>(text => ProgressText = text);
        var store = _store;
        var token = _cancel.Token;
        var result = await Task.Run(() => store.DownloadAsync(progress, token), CancellationToken.None).ConfigureAwait(true);
        ProgressText = null;
        Apply(result);
    }

    /// <summary>Application closing: stops a download in progress (temporary files are removed, existing data kept).</summary>
    public void Cancel() => _cancel?.Cancel();

    private void Apply(VendorDataResult result)
    {
        Message = result.State switch
        {
            VendorDataState.Missing => $"{result.Message} {DownloadNotice}",
            _ => result.Message,
        };
        State = result.State;
        StatusChanged?.Invoke(this, Message);

        // Hand the database over when it brings something new (first load, completed download).
        if (result.Database.Count != _usedCount)
        {
            _usedCount = result.Database.Count;
            OnPropertyChanged(nameof(Summary));
            _use(result.Database);
        }
    }

    /// <summary>Short status for tooltips ("12,345 prefixes").</summary>
    public string Summary => _usedCount > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{_usedCount:N0} manufacturer prefixes loaded")
        : "No manufacturer database";
}
