using System.Net.NetworkInformation;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Network;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// State of the selected adapter, refreshed when Windows reports an address or availability change
/// (debounced), plus a slow safety refresh. Raises <see cref="StateChanged"/> only when something
/// relevant to monitoring changed. Read-only.
/// </summary>
public sealed class WindowsNetworkStateSource : IAdapterNetworkStateSource, IDisposable
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SafetyRefresh = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly INetworkAdapterService _adapters;
    private readonly TimeSpan _debounce;
    private readonly Timer _debounceTimer;
    private readonly Timer _safetyTimer;
    private string _adapterId;
    private NetworkState _current;
    private bool _disposed;

    public WindowsNetworkStateSource(INetworkAdapterService adapters, string adapterId, TimeSpan? debounce = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterId);
        _adapters = adapters;
        _adapterId = adapterId;
        _debounce = debounce ?? DefaultDebounce;
        _current = Compute(adapterId);

        _debounceTimer = new Timer(_ => Refresh(), null, Timeout.Infinite, Timeout.Infinite);
        _safetyTimer = new Timer(_ => Refresh(), null, SafetyRefresh, SafetyRefresh);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public event EventHandler<NetworkState>? StateChanged;

    public NetworkState Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public string AdapterId
    {
        get
        {
            lock (_gate)
            {
                return _adapterId;
            }
        }
    }

    /// <summary>Switches to another adapter and notifies immediately.</summary>
    public void SelectAdapter(string adapterId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterId);
        lock (_gate)
        {
            _adapterId = adapterId;
        }

        Refresh();
    }

    /// <summary>Re-reads the adapter state and raises <see cref="StateChanged"/> if it changed.</summary>
    public void Refresh()
    {
        string adapterId;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            adapterId = _adapterId;
        }

        NetworkState next;
        try
        {
            next = Compute(adapterId);
        }
        catch (NetworkInformationException)
        {
            return; // transient; the next notification or safety refresh will retry
        }

        bool changed;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            changed = !NetworkStateMapper.SameNetwork(_current, next);
            if (changed)
            {
                _current = next;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, next);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _debounceTimer.Dispose();
        _safetyTimer.Dispose();
    }

    private NetworkState Compute(string adapterId)
    {
        var adapter = _adapters.GetAdapters().FirstOrDefault(a => a.Id == adapterId);
        return adapter is null
            ? NetworkState.Disconnected(adapterId, "Adapter not found")
            : NetworkStateMapper.ToNetworkState(adapter, _adapters.GetIpConfiguration(adapterId));
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => ScheduleRefresh();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => ScheduleRefresh();

    /// <summary>Windows often raises several notifications in a row: wait until they settle.</summary>
    private void ScheduleRefresh()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _debounceTimer.Change(_debounce, Timeout.InfiniteTimeSpan);
            }
        }
    }
}
