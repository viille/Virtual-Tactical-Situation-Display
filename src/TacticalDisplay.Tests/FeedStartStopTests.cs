using System.Net;
using System.Net.Http;
using TacticalDisplay.App.Data;
using TacticalDisplay.Core.Models;
using TacticalDisplay.Core.Services;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class FeedStartStopTests
{
    [Fact]
    public async Task AFeedCanBeStoppedBeforeItsLoopHasBegun()
    {
        using var http = new HttpClient(new NoSimulator());
        await using var xPlane = new XPlane12WebApiTrafficFeed(new TacticalDisplaySettings(), http);
        await using var demo = new DemoTrafficFeed();
        foreach (var feed in (ITrafficDataFeed[])[xPlane, demo])
        {
            for (var i = 0; i < 300; i++)
            {
                await feed.StartAsync(CancellationToken.None);
                await feed.StopAsync();
            }
        }
    }

    private sealed class NoSimulator : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
