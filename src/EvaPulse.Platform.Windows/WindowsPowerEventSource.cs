using System.Runtime.InteropServices;
using EvaPulse.Core.Abstractions;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Native suspend / resume notifications (PowerRegisterSuspendResumeNotification, no window needed,
/// no admin rights). This is the real OS signal, as opposed to a schedule gap.
/// </summary>
/// <remarks>
/// On Modern Standby (S0 low-power idle) laptops, Windows may not send these notifications for every
/// screen-off period; see the manual validation checklist.
/// </remarks>
public sealed class WindowsPowerEventSource : IPowerEventSource, IDisposable
{
    private static readonly TimeSpan ResumeDeduplication = TimeSpan.FromSeconds(5);

    private readonly NativeMethods.DeviceNotifyCallbackRoutine _callback; // kept alive while registered
    private readonly IntPtr _parameters;
    private readonly Lock _gate = new();
    private IntPtr _registration;
    private long _lastResumeTimestamp;
    private bool _disposed;

    public WindowsPowerEventSource()
    {
        _callback = OnPowerNotification;
        _parameters = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.DeviceNotifySubscribeParameters>());
        Marshal.StructureToPtr(
            new NativeMethods.DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_callback),
                Context = IntPtr.Zero,
            },
            _parameters,
            fDeleteOld: false);

        var result = NativeMethods.PowerRegisterSuspendResumeNotification(NativeMethods.DeviceNotifyCallback, _parameters, out _registration);
        IsAvailable = result == NativeMethods.ErrorSuccess;
        if (!IsAvailable)
        {
            _registration = IntPtr.Zero;
        }
    }

    public event EventHandler<PowerEvent>? PowerChanged;

    /// <summary>False if Windows refused the registration (the engine then relies on schedule gaps only).</summary>
    public bool IsAvailable { get; }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_registration != IntPtr.Zero)
            {
                NativeMethods.PowerUnregisterSuspendResumeNotification(_registration);
                _registration = IntPtr.Zero;
            }

            // After unregistration no callback can arrive; the parameter block can be released.
            Marshal.FreeHGlobal(_parameters);
        }

        GC.KeepAlive(_callback);
    }

    private uint OnPowerNotification(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            switch (type)
            {
                case NativeMethods.PbtApmSuspend:
                    PowerChanged?.Invoke(this, PowerEvent.Suspending);
                    break;

                case NativeMethods.PbtApmResumeSuspend:
                case NativeMethods.PbtApmResumeAutomatic:
                    // Windows usually sends both "automatic" and "suspend" resume: report one.
                    var now = System.Diagnostics.Stopwatch.GetTimestamp();
                    var last = Interlocked.Exchange(ref _lastResumeTimestamp, now);
                    if (last == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(last, now) > ResumeDeduplication)
                    {
                        PowerChanged?.Invoke(this, PowerEvent.Resumed);
                    }

                    break;
            }
        }
        catch (Exception)
        {
            // Never let an exception cross back into native code.
        }

        return 0;
    }
}
