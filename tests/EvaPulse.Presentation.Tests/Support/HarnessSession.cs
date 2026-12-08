using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Tests.Support;

/// <summary>
/// Phase 6.2.2: a fresh start opens no instrument (Pulse Dock only). Tests written for the former first-start state
/// (Workspace shown, Access Point docked, one IP instance for the connected physical adapter) open it explicitly here.
/// </summary>
internal static class HarnessSession
{
    public static IpInstanceViewModel OpenWorkspaceWithFirstInstance(this Harness h)
    {
        h.ViewModel.IsWorkspaceVisible = true;
        h.ViewModel.OpenAccessPoint();
        return h.ViewModel.AddIpInstance(null, null)!;
    }
}
