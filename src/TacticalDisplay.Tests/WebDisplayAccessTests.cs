using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using TacticalDisplay.App.Services;
using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class WebDisplayAccessTests
{
    private static readonly IPAddress Tablet = IPAddress.Parse("192.168.1.20");
    private readonly WebDisplayAccess _access = new("ABCD2345");

    private static WebDisplayRequest Request(string target = "/", string host = "192.168.1.10:8787", string? cookie = null) =>
        WebDisplayRequest.Parse($"GET {target} HTTP/1.1\r\nHost: {host}\r\n" + (cookie is null ? string.Empty : $"Cookie: {cookie}\r\n"), string.Empty)!;

    [Fact]
    public void TabletNeedsTheCodeOnceAndThenItsCookie()
    {
        Assert.False(_access.IsAllowed(Tablet, Request(), out _));
        Assert.False(_access.IsAllowed(Tablet, Request("/?code=ABCD2346"), out _));
        Assert.False(_access.IsAllowed(Tablet, Request("/api/snapshot?code=ABCD2345"), out var usedElsewhere));
        Assert.False(usedElsewhere);
        Assert.True(_access.IsAllowed(Tablet, Request("/?code=abcd-2345"), out var usedCode));
        Assert.True(usedCode);

        var cookie = _access.CookieHeader.Split(';')[0];
        Assert.DoesNotContain("ABCD2345", _access.CookieHeader, StringComparison.OrdinalIgnoreCase);
        Assert.True(_access.IsAllowed(Tablet, Request("/api/snapshot", cookie: "other=1; " + cookie), out usedCode));
        Assert.False(usedCode);
        Assert.False(new WebDisplayAccess("ABCD2346").IsAllowed(Tablet, Request(cookie: cookie), out _));
    }

    [Theory]
    [InlineData("127.0.0.1", "localhost:8787", true)]
    [InlineData("::1", "[::1]:8787", true)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1:8787", true)]
    [InlineData("127.0.0.1", "attacker.example:8787", false)]
    [InlineData("192.168.1.20", "localhost:8787", false)]
    public void OnlyALocalVisitUnderALocalNameNeedsNoCode(string remote, string host, bool expected) =>
        Assert.Equal(expected, _access.IsAllowed(IPAddress.Parse(remote), Request(host: host), out _));

    [Fact]
    public void CodeAndCommandTokenSurviveARestartAndADamagedFileIsReplaced()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vtsd-tablet-{Guid.NewGuid():N}", "code.txt");
        try
        {
            var first = WebDisplayAccess.LoadOrCreate(path);
            var second = WebDisplayAccess.LoadOrCreate(path);
            Assert.Equal(first.DisplayCode, second.DisplayCode);
            Assert.True(second.IsValidCommandToken(first.CommandToken));
            Assert.False(second.IsValidCommandToken(null));

            File.WriteAllText(path, "damaged");
            Assert.NotEqual(first.DisplayCode, WebDisplayAccess.LoadOrCreate(path).DisplayCode);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    /// <summary>The pairing survives an update, so nothing else would make an open tablet load the new page.</summary>
    [Fact]
    public void PageFromBeforeAnUpdateIsLoadedAgainAndTheNewOneIsNot()
    {
        var page = WebDisplayServer.BuildIndexHtml("token");
        Assert.DoesNotContain("{{", page, StringComparison.Ordinal);
        var version = Regex.Match(page, @"`page=([0-9A-F]+)&").Groups[1].Value;
        Assert.NotEmpty(version);

        Assert.True(WebDisplayServer.IsCurrentPage(Request($"/api/snapshot?page={version}&atc=")));
        Assert.False(WebDisplayServer.IsCurrentPage(Request("/api/snapshot?page=0123456789ABCDEF&atc=")));
        Assert.False(WebDisplayServer.IsCurrentPage(Request("/api/snapshot?airspaces=&mission=&atc=")));
    }

    /// <summary>A wrong name leaves a column of the ATC list empty without an error.</summary>
    [Fact]
    public void AtcListOnThePageUsesTheNamesOfTheSnapshot()
    {
        var page = WebDisplayServer.BuildIndexHtml("token");
        var json = JsonSerializer.Serialize(new AtcListGroup("EFHK", [new AtcPosition("EFHK_TWR", "118.600") { PushNumber = 4 }]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var group = JsonDocument.Parse(json);
        Assert.Equal("EFHK", group.RootElement.GetProperty("title").GetString());
        var position = group.RootElement.GetProperty("positions")[0];
        var names = Regex.Match(page, @"for \(const \{ ([\w, ]+) \} of group\.positions\)").Groups[1].Value.Split(", ");
        Assert.Equal(["callsign", "pushNumber", "frequency"], names);
        Assert.All(names, name => Assert.True(position.TryGetProperty(name, out _)));
    }

    [Fact]
    public void QnhUnitIsChangedFromTheTablet()
    {
        var page = WebDisplayServer.BuildIndexHtml("token");
        Assert.Contains("handleButtonCommand('qnh-unit')", page);
        Assert.Contains("for (const { callsign, frequency } of snapshot.qnh.positions)", page);
    }

    [Theory]
    [InlineData("Accept-Encoding: gzip, deflate", true)]
    [InlineData("Accept-Encoding: br", false)]
    [InlineData("Accept: */*", false)]
    public void DataIsCompressedOnlyForBrowsersThatAcceptIt(string header, bool expected) =>
        Assert.Equal(expected, WebDisplayRequest.Parse($"GET / HTTP/1.1\r\n{header}\r\n", string.Empty)!.AcceptsGzip);
}
