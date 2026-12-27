using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace TianWen.Hosting;

/// <summary>Reads the node's grants as it starts, which ends those from before pairing (<see cref="NodeAccess.LoadAsync"/>).</summary>
internal sealed class NodeAccessStart(NodeAccess access) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => access.LoadAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
