using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>Development Ship Update button: present only with the script; asks first; never while a network change runs.</summary>
public sealed class ShipUpdateTests
{
    [Fact]
    public async Task Without_the_script_there_is_no_button()
    {
        await using var h = new Harness();
        Assert.False(h.ViewModel.CanShipUpdate);
        Assert.False(h.ViewModel.ShipUpdateCommand.CanExecute(null));
    }

    [Fact]
    public async Task It_asks_first_and_only_a_confirmation_starts_it()
    {
        await using var h = new Harness(shipUpdateScript: @"C:\EvaPulse\Update-EvaPulse.ps1");
        var vm = h.ViewModel;
        var started = 0;
        vm.ShipUpdateRequested += (_, _) => started++;
        Assert.True(vm.CanShipUpdate);

        h.ConfirmAnswer = false;
        vm.ShipUpdateCommand.Execute(null);
        Assert.Equal(0, started);
        Assert.Contains("Ship Update", Assert.Single(h.ConfirmMessages), StringComparison.Ordinal);

        h.ConfirmAnswer = true;
        vm.ShipUpdateCommand.Execute(null);
        Assert.Equal(1, started);
    }
}
