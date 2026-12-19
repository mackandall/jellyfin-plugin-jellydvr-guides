using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jellyfin.Plugin.JellyDvrGuides.Guides;
using Xunit;

namespace Jellyfin.Plugin.JellyDvrGuides.Tests;

public class EpisodeNumbersTests
{
    private static string Prog(string title, string? sub, string? ns = null) =>
        $"<programme start=\"20261219023000 +0000\" stop=\"20261219030000 +0000\" channel=\"discovery_tve.162\"><title>{title}</title>"
        + (sub is null ? "" : $"<sub-title>{sub}</sub-title>")
        + (ns is null ? "" : $"<episode-num system=\"xmltv_ns\">{ns}</episode-num>")
        + "</programme>";

    // TVmaze's Diners, Drive-Ins and Dives (show 2459), a few of its episodes.
    private static readonly EpisodeNumbers.Episode[] Diners =
    {
        new(2026, 2, "Southern, Sweets and Spam"),
        new(2026, 7, "Buns, Burgers, and Bolognese"),
        new(2025, 3, "Triple D Nation"),
        new(2026, 9, "Triple D Nation"),
    };

    [Fact]
    public void Titles_match_whatever_the_punctuation()
    {
        var m = EpisodeNumbers.Match("Diners, Drive-Ins, and Dives", new[] { "Southern, Sweets, and Spam", "Buns, Burgers & Bolognese" }, Diners);
        Assert.Equal((2026, 2), m[EpisodeNumbers.Key("Diners, Drive-Ins, and Dives", "Southern, Sweets, and Spam")]);
        Assert.Equal((2026, 7), m[EpisodeNumbers.Key("Diners, Drive-Ins, and Dives", "Buns, Burgers & Bolognese")]);
    }

    [Fact]
    public void A_title_two_episodes_share_gets_no_number()
    {
        var m = EpisodeNumbers.Match("Diners, Drive-Ins, and Dives", new[] { "Triple D Nation", "Not an episode" }, Diners);
        Assert.Empty(m);
    }

    [Fact]
    public void Only_titled_episodes_without_a_number_are_wanted()
    {
        Assert.NotNull(EpisodeNumbers.Wants(XElement.Parse(Prog("Diners, Drive-Ins, and Dives", "Hand to Mouth"))));
        Assert.Null(EpisodeNumbers.Wants(XElement.Parse(Prog("Diners, Drive-Ins, and Dives", "Hand to Mouth", "40.6."))));
        Assert.Null(EpisodeNumbers.Wants(XElement.Parse(Prog("The Golden Compass", null))));
    }

    [Fact]
    public void The_guide_gets_the_number_and_an_id_built_from_it()
    {
        var guide = "<tv>" + Prog("Diners, Drive-Ins, and Dives", "Southern, Sweets, and Spam") + Prog("Diners, Drive-Ins, and Dives", "Hand to Mouth") + "</tv>";
        using var scan = new MemoryStream(Encoding.UTF8.GetBytes(guide));
        var wanted = EpisodeNumbers.Wanted(scan, CancellationToken.None);
        Assert.Equal(2, wanted["Diners, Drive-Ins, and Dives"].Count);

        var numbers = EpisodeNumbers.Match("Diners, Drive-Ins, and Dives", wanted["Diners, Drive-Ins, and Dives"], Diners);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(guide));
        using var output = new MemoryStream();
        var result = GuideCleaner.Clean(input, output, CancellationToken.None, true, true, true, numbers);
        var xml = Encoding.UTF8.GetString(output.ToArray());

        Assert.Equal(1, result.NumbersAdded);
        Assert.Contains("<episode-num system=\"xmltv_ns\">2025.1.</episode-num>", xml);
        Assert.Equal(1, result.IdsMade);
        Assert.Single(Regex.Matches(xml, "dd_progid"));
    }
}
