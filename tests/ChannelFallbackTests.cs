using System.Text;
using Jellyfin.Plugin.JellyDvrGuides.Configuration;
using Jellyfin.Plugin.JellyDvrGuides.Guides;
using Jellyfin.Plugin.JellyDvrGuides.SchedulesDirect;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyDvrGuides.Tests;

public sealed class ChannelFallbackTests : IDisposable
{
    private const string Main = "USA-DTVNOW-X";
    private const string Satellite = "USA-DITV650-X";
    private readonly TestPaths _paths = new();
    private readonly SdUpdater _cache;
    private readonly string _today = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");

    public ChannelFallbackTests()
    {
        _cache = new SdUpdater(new SdClient(NullLogger<SdClient>.Instance), _paths.Paths, NullLogger<SdUpdater>.Instance);
        foreach (var dir in new[] { "lineups", "schedules", "programs" })
        {
            Directory.CreateDirectory(Path.Combine(_cache.Root, dir));
        }

        File.WriteAllText(Path.Combine(_cache.Root, "lineups.json"), $$"""[{"lineup":"{{Main}}"},{"lineup":"{{Satellite}}"}]""");
        File.WriteAllText(_cache.LineupPath(Main), """
            {"map":[{"stationID":"10021","channel":"254"}],"stations":[{"stationID":"10021","callsign":"AMC"}]}
            """);
        File.WriteAllText(_cache.LineupPath(Satellite), """
            {"map":[{"stationID":"10021","channel":"254"},{"stationID":"114759","channel":"557"}],
             "stations":[{"stationID":"10021","callsign":"AMC"},{"stationID":"114759","callsign":"AMCPLUS","name":"AMC+"},{"stationID":"115945","callsign":"TWDC"}]}
            """);
        File.WriteAllText(_cache.SchedulePath("114759", _today), $$"""{"programs":[{"programID":"EP000000010001","airDateTime":"{{_today}}T01:00:00Z","duration":3600}]}""");
        File.WriteAllText(_cache.ProgramPath("EP000000010001"), """{"titles":[{"title120":"Talamasca"}],"entityType":"Episode"}""");
    }

    public void Dispose() => _paths.Dispose();

    [Fact]
    public void Lines_are_stations_or_other_guides_channels()
    {
        var list = ChannelFallback.Parse("557.2 = 115945\n557-1=fastchannels: directv.3346  # Shudder\nnonsense\n= 5\n");
        Assert.Equal(2, list.Count);
        Assert.Equal(("557.2", "115945"), (list[0].Number, list[0].Station));
        Assert.Equal(("557.1", "fastchannels", "directv.3346"), (list[1].Number, list[1].Source, list[1].ChannelId));
    }

    [Fact]
    public void A_missing_number_comes_from_another_lineup_and_the_setting()
    {
        var source = new GuideSource { Type = GuideSource.SchedulesDirect, Lineup = Main, ChannelFallbacks = "557.2 = 115945" };
        var numbers = new HashSet<string> { "254", "557", "557.2", "999" };
        var found = ChannelFallback.Resolve(_cache, Main, numbers, source);
        Assert.Equal(new[] { ("557", "114759"), ("557.2", "115945") }, found.Select(f => (f.Number, f.Station!)).ToArray());

        source.FillFromOtherLineups = false;
        Assert.Single(ChannelFallback.Resolve(_cache, Main, numbers, source));
    }

    [Fact]
    public void The_guide_gets_the_fallback_channels()
    {
        var other = Path.Combine(_cache.Root, "other.xml");
        File.WriteAllText(other, """
            <tv><channel id="directv.3346"><display-name>Shudder TV</display-name></channel>
            <channel id="x"><display-name>X</display-name></channel>
            <programme start="20261224040000 +0000" stop="20261224050000 +0000" channel="directv.3346"><title>Creepshow</title></programme>
            <programme start="20261224040000 +0000" stop="20261224050000 +0000" channel="x"><title>Other</title></programme></tv>
            """);
        var source = new GuideSource { Type = GuideSource.SchedulesDirect, Lineup = Main, ChannelFallbacks = "557.1 = fc: directv.3346" };
        var numbers = new HashSet<string> { "254", "557", "557.1" };
        var fallbacks = ChannelFallback.Resolve(_cache, Main, numbers, source);
        using var output = new MemoryStream();
        var r = SdGuideWriter.Write(_cache, Main, 14, "http://server:8096/", output, CancellationToken.None, numbers, false, fallbacks, id => id == "fc" ? other : null);
        var xml = Encoding.UTF8.GetString(output.ToArray());
        Assert.Equal(3, r.Channels);
        Assert.Contains("<channel id=\"557\">", xml);
        Assert.Contains("AMCPLUS", xml);
        Assert.Contains("Talamasca", xml);
        Assert.Contains("<channel id=\"557.1\">", xml);
        Assert.Contains("<display-name>Shudder TV</display-name>", xml);
        Assert.Contains("channel=\"557.1\"", xml);
        Assert.Contains("Creepshow", xml);
        Assert.DoesNotContain("Other", xml);
    }
}
