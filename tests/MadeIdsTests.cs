using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JellyDvrGuides.Guides;
using Xunit;

namespace Jellyfin.Plugin.JellyDvrGuides.Tests;

public class MadeIdsTests
{
    private static string Prog(string title, string ns, string? sub = null, string? id = null, string? onscreen = null) =>
        $"<programme start=\"20261123120000 +0000\" stop=\"20261123130000 +0000\" channel=\"1\"><title>{title}</title>"
        + (sub is null ? "" : $"<sub-title>{sub}</sub-title>")
        + (ns.Length == 0 ? "" : $"<episode-num system=\"xmltv_ns\">{ns}</episode-num>")
        + (onscreen is null ? "" : $"<episode-num system=\"onscreen\">{onscreen}</episode-num>")
        + (id is null ? "" : $"<episode-num system=\"dd_progid\">{id}</episode-num>")
        + "</programme>";

    private static (GuideCleaner.CleanResult Result, List<string> Ids) Clean(bool make, params string[] programmes)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("<tv>" + string.Join("", programmes) + "</tv>"));
        using var output = new MemoryStream();
        var result = GuideCleaner.Clean(input, output, CancellationToken.None, true, true, make);
        var xml = Encoding.UTF8.GetString(output.ToArray());
        var ids = Regex.Matches(xml, "system=\"dd_progid\">([^<]*)<").Select(m => m.Groups[1].Value).ToList();
        return (result, ids);
    }

    [Fact]
    public void Each_season_gets_its_own_id_and_repeats_share_one()
    {
        var (r, ids) = Clean(true,
            Prog("Into the Badlands", "0.0."),
            Prog("Into the Badlands", "1.0."),
            Prog("Into the Badlands", "2.0."),
            Prog("Into the Badlands", "0.0."),
            Prog("Breaking Bad", "0.0."));
        Assert.Equal(5, r.IdsMade);
        Assert.Equal(5, ids.Count);
        Assert.Equal(4, ids.Distinct().Count());
        Assert.Equal(ids[0], ids[3]);
        Assert.All(ids, id => Assert.Matches("^EPJD[0-9A-F]{16}$", id));
        Assert.Equal(2, r.Clashes);
        Assert.Equal(new[] { "Into the Badlands" }, r.ClashShows);
    }

    [Fact]
    public void Leaves_guide_ids_alone_and_skips_unnumbered_programmes()
    {
        var (r, ids) = Clean(true,
            Prog("Show", "0.4.", id: "EP012345670005"),
            Prog("News at 10", ""),
            Prog("Movie", ""));
        Assert.Equal(0, r.IdsMade);
        Assert.Equal(new[] { "EP012345670005" }, ids);
    }

    [Fact]
    public void Reads_onscreen_numbers_and_uses_the_title_when_there_is_no_season()
    {
        var (r, ids) = Clean(true,
            Prog("Samurai Jack", "", onscreen: "S02E05"),
            Prog("Samurai Jack", "", onscreen: "S03E05"),
            Prog("Cartoon", ".4.", sub: "One"),
            Prog("Cartoon", ".4.", sub: "Two"));
        Assert.Equal(4, r.IdsMade);
        Assert.Equal(4, ids.Distinct().Count());
        Assert.Equal(1, r.Clashes);
    }

    [Fact]
    public void Off_counts_but_changes_nothing()
    {
        var (r, ids) = Clean(false, Prog("A", "0.0."), Prog("A", "1.0."));
        Assert.Equal(0, r.IdsMade);
        Assert.Equal(2, r.WithoutIds);
        Assert.Equal(1, r.Clashes);
        Assert.Empty(ids);
    }
}
