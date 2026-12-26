using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using Shouldly;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Hosting.Api.Alpaca;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>What an Alpaca client asks of a mount of this node, and whose token goes with it.</summary>
public class AlpacaStopTests
{
    /// <summary>
    /// A client that asks for a stop and is gone by then has asked for it all the same. The driver got the token of its request, and one that hung up in the middle of an abort had
    /// RA stopped and Dec slewing on.
    /// </summary>
    [Fact]
    public async Task WhatStopsAMountIsNotGivenUpOnWithItsRequest()
    {
        var telescope = AlpacaMembers.For("telescope").ShouldNotBeNull();
        var mount = Substitute.For<IMountDriver>();
        var (gone, anyway) = (new CancellationToken(canceled: true), CancellationToken.None);

        await AskAsync("abortslew");
        await AskAsync("tracking", ("Tracking", "False"));
        await AskAsync("moveaxis", ("Axis", "0"), ("Rate", "0"));
        await AskAsync("moveaxis", ("Axis", "1"), ("Rate", "0.5"));

        await mount.Received(1).AbortSlewAsync(anyway);
        await mount.Received(1).SetTrackingAsync(false, anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Primary, 0, anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Seconary, 0.5, gone); // a start is

        async Task AskAsync(string member, params (string Name, string Value)[] form)
        {
            var write = telescope[member].Write.ShouldNotBeNull();
            await write(mount, new AlpacaParameters(new FormCollection(form.ToDictionary(static field => field.Name, static field => new StringValues(field.Value)))), gone);
        }
    }
}
