using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace OSDP.Net.Tests.IntegrationTests;

/// <summary>
/// Taking a device off a connection while the panel is waiting for that device's reply.
/// </summary>
[TestFixture]
[Category("Integration")]
public class DeviceRemovalTests : IntegrationTestFixtureBase
{
    [Test]
    public async Task RemovingSecureDeviceWhileItsReplyIsAwaited_LeavesThePanelPolling()
    {
        var armed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The panel's polling loop is the only caller, so the device is removed once
        await InitTestTargets(ConfigureSecureDevice, panel => panel.OnGetNextCommand = (_, _) =>
        {
            if (!armed.Task.IsCompleted || removed.Task.IsCompleted) return;

            RemoveDeviceFromPanel();
            removed.TrySetResult(true);
        });
        AddDeviceToPanel(IntegrationConsts.NonDefaultSCBK);
        await WaitForDeviceOnlineStatus();

        // The PD stops answering, and the device is taken off as the panel sends it its next command. That
        // command times out while the secure channel session is still up.
        await TargetDevice.StopListening();
        armed.TrySetResult(true);
        await AssertCompletes(removed.Task, "The panel sent no command to take the device off on");
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        // A device put back on the connection comes online only if the panel is still polling it
        TargetDevice.Dispose();
        await InitTestTargetDevice(ConfigureSecureDevice);
        AddDeviceToPanel(IntegrationConsts.NonDefaultSCBK);
        await WaitForDeviceOnlineStatus();
    }

    private static void ConfigureSecureDevice(DeviceConfiguration configuration)
    {
        configuration.RequireSecurity = true;
        configuration.SecurityKey = IntegrationConsts.NonDefaultSCBK;
    }
}
