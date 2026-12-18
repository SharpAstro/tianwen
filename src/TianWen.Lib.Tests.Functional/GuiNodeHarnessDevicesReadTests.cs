using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// What <see cref="GuiNodeHarness.UntilDevicesReadAsync"/> promises the Equipment tab tests: it ends once the view holds what
/// the node holds of the rig's devices, however the view learned it. CI run 50236778699 waited out a click test's 30 s in it,
/// asking for read after read: the node's pushes had told the view everything first, so each read found nothing new and
/// answered false, which the wait took for no answer (#2828).
/// </summary>
[Collection("NodeProcesses")]
public class GuiNodeHarnessDevicesReadTests(ITestOutputHelper output)
{
    [Fact(Timeout = 30_000)]
    public async Task DevicesTheViewAlreadyHoldsAreNotWaitedForAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await GuiNodeHarness.StartAsync(output, ct);
        // Leased, as OffOnALeasedDeviceIsRefused's mount is: the node no longer reads a device a run holds, so the mount's
        // reading stops moving, and the camera's and focuser's are compared at the resolution they are shown.
        h.Hub.TryAcquireLease(h.MountUri, "the imaging session", out var lease).ShouldBeTrue();
        using var _ = lease;

        // The state the node's pushes can leave the view in before any read of the test's: it holds the rig as the node does,
        // and a read finds nothing new in it.
        await NodeWait.UntilAsync("a read to find nothing new in a view that holds the rig as the node does", async token =>
        {
            var changed = await h.Local.RefreshDevicesNowAsync(token);
            var wrong = h.DevicesTheViewHasWrong();
            return (!changed && wrong.Count == 0, changed ? "the read changed what the view shows" : string.Join("; ", wrong));
        }, ct);

        await h.UntilDevicesReadAsync(ct);
    }
}
