using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.JellyDvrGuides.Guides;

/// <summary>
/// The pure XMLTV transform. Channels DVR's XMLTV feed bakes a movie's release year into
/// its <c>&lt;title&gt;</c> ("The Lord of the Rings: The Fellowship of the Ring (2001)")
/// even though the same programme also carries a proper <c>&lt;date&gt;20011219&lt;/date&gt;</c>.
/// Jellyfin reads that date as the production year and appends "(2001)" again when it
/// names the recording, giving "... (2001) (2001)" for both the title and the folder.
///
/// Fix: strip a trailing "(YYYY)" from a programme's title ONLY when YYYY equals the year
/// of that same programme's <c>&lt;date&gt;</c>. A title whose parenthesised year disagrees
/// with the date, or a programme with no date at all, is left untouched — the year might
/// genuinely be part of the name (e.g. a remake distinguished by year) and there's then
/// no year for Jellyfin to re-append anyway.
///
/// Second fix: Channels DVR gives each programme its Gracenote/TMS id as
/// <c>&lt;episode-num system="tms"&gt;EP000191100039&lt;/episode-num&gt;</c>, but Jellyfin's
/// XMLTV reader only understands the <c>dd_progid</c> system and drops "tms". Without it
/// Jellyfin falls back to a ShowId hashed from the episode number alone (its fallback does
/// <c>str = "-" + episode</c> where it means <c>+=</c>), so S1E5 and S3E5 of a show share a
/// ShowId and "skip episodes already in library" cancels one as a duplicate of the other.
/// Copying the tms id into a <c>dd_progid</c> entry gives Jellyfin the real, cross-channel
/// episode id — the same thing its Schedules Direct provider uses as ShowId.
///
/// Third fix, for guides with no ids at all (BroadcastHub's Plex live, FastChannels): a numbered
/// episode with no dd_progid gets a made-up one, "EPJD" + a hash of the show, season and episode
/// (plus the episode title when there's no season), so each episode has its own ShowId and the
/// same episode always gets the same id. The letters keep it from passing for a Gracenote id.
///
/// Streams the document: each <c>&lt;programme&gt;</c> is materialised on its own (the
/// date comes after the title, so it can't be done token by token) and everything else is
/// copied straight through, so a 14-day, ~30k-programme, ~28 MB guide never sits in memory
/// as one tree.
/// </summary>
public static class GuideCleaner
{
    private const int MaxSamples = 10;

    private static readonly Regex TrailingYear = new(
        @"^(?<name>.*\S)\s*\((?<year>\d{4})\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TmsProgramId = new(
        @"^(EP|MV|SH|SP)\d{8,}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public sealed record CleanResult(int Programmes, int TitlesCleaned, int ProgramIdsAdded, IReadOnlyList<string> Samples, int IdsMade = 0, int WithoutIds = 0)
    {
        /// <summary>Episodes given a number from TVmaze (see <see cref="EpisodeNumbers"/>).</summary>
        public int NumbersAdded { get; init; }

        /// <summary>
        /// Later-season episodes without an id that share an episode number with another season
        /// of the same show: the ones Jellyfin cancels as duplicates (counted before ids are made).
        /// </summary>
        public int Clashes { get; init; }

        /// <summary>The shows those are in (up to 12, by name).</summary>
        public IReadOnlyList<string> ClashShows { get; init; } = Array.Empty<string>();
    }

    /// <param name="stripYears">Remove a year already in a title (the first fix).</param>
    /// <param name="copyIds">Copy tms ids to dd_progid (the second fix). Both off: the guide passes
    /// through unchanged, only checked and counted.</param>
    /// <param name="makeIds">Make an id for a numbered episode that has none (the third fix).</param>
    /// <param name="numbers">Season and episode for programmes with an episode title but no number, by <see cref="EpisodeNumbers.Key"/>.</param>
    public static CleanResult Clean(Stream input, Stream output, CancellationToken cancellationToken, bool stripYears = true, bool copyIds = true, bool makeIds = false, IReadOnlyDictionary<string, (int Season, int Episode)>? numbers = null)
    {
        var readerSettings = new XmlReaderSettings
        {
            // The feed declares <!DOCTYPE tv SYSTEM "xmltv.dtd">; don't try to fetch or
            // process it. The DOCTYPE is dropped from the output, which Jellyfin's XMLTV
            // reader doesn't need.
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreWhitespace = true,
            IgnoreComments = false
        };
        var writerSettings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true
        };

        int programmes = 0;
        int cleaned = 0;
        int idsAdded = 0;
        int idsMade = 0;
        int withoutIds = 0;
        int numbersAdded = 0;
        var samples = new List<string>();
        var seasonsOf = new Dictionary<(string Show, string Episode), HashSet<string>>();
        var showNames = new Dictionary<string, string>();

        using var reader = XmlReader.Create(input, readerSettings);
        using var writer = XmlWriter.Create(output, writerSettings);

        writer.WriteStartDocument();
        reader.MoveToContent();
        if (reader.NodeType != XmlNodeType.Element)
        {
            throw new InvalidDataException("The guide has no root element.");
        }

        // Root (<tv>): copy the start tag and attributes by hand so its children can be
        // walked one at a time instead of copying the whole subtree in one go.
        writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
        writer.WriteAttributes(reader, true);
        bool rootIsEmpty = reader.IsEmptyElement;
        reader.Read();

        if (!rootIsEmpty)
        {
            while (!reader.EOF && reader.NodeType != XmlNodeType.EndElement)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "programme")
                {
                    // ReadFrom advances the reader past the element.
                    var programme = (XElement)XNode.ReadFrom(reader);
                    programmes++;
                    if (stripYears && CleanProgramme(programme, out var sample))
                    {
                        cleaned++;
                        if (samples.Count < MaxSamples && !samples.Contains(sample))
                        {
                            samples.Add(sample);
                        }
                    }

                    // Before the id is made, so the episode's id is built from its number.
                    if (numbers is { Count: > 0 } && EpisodeNumbers.Wants(programme) is { } wants
                        && numbers.TryGetValue(EpisodeNumbers.Key(wants.Show, wants.Title), out var number))
                    {
                        var at = programme.Element("episode-num");
                        var num = new XElement("episode-num", new XAttribute("system", "xmltv_ns"),
                            string.Create(CultureInfo.InvariantCulture, $"{number.Season - 1}.{number.Episode - 1}."));
                        if (at is null)
                        {
                            programme.Add(num);
                        }
                        else
                        {
                            at.AddBeforeSelf(num);
                        }

                        numbersAdded++;
                    }

                    if (copyIds && AddProgramId(programme))
                    {
                        idsAdded++;
                    }

                    if (!HasProgramId(programme) && EpisodeKey(programme) is { } key)
                    {
                        withoutIds++;
                        var parts = key.Split('|');
                        if (parts[1].Length > 0)
                        {
                            if (!seasonsOf.TryGetValue((parts[0], parts[2]), out var seasons))
                            {
                                seasonsOf[(parts[0], parts[2])] = seasons = new HashSet<string>();
                            }

                            seasons.Add(parts[1]);
                            showNames.TryAdd(parts[0], programme.Element("title")!.Value.Trim());
                        }
                        if (makeIds)
                        {
                            programme.Add(new XElement("episode-num", new XAttribute("system", "dd_progid"), MadeId(key)));
                            idsMade++;
                        }
                    }

                    programme.WriteTo(writer);
                }
                else
                {
                    // <channel> and anything else: copied verbatim (also advances).
                    writer.WriteNode(reader, true);
                }
            }
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
        writer.Flush();

        var clashing = seasonsOf.Where(kv => kv.Value.Count > 1).ToList();
        return new CleanResult(programmes, cleaned, idsAdded, samples, idsMade, withoutIds)
        {
            NumbersAdded = numbersAdded,
            Clashes = clashing.Sum(kv => kv.Value.Count - 1),
            ClashShows = clashing.Select(kv => showNames[kv.Key.Show]).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(12).ToList()
        };
    }

    private static bool HasProgramId(XElement programme)
    {
        foreach (var num in programme.Elements("episode-num"))
        {
            if ((string?)num.Attribute("system") == "dd_progid" && num.Value.Trim().Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What makes the episode the episode: show, season and episode number (from xmltv_ns, else
    /// onscreen "S01E02"), plus the episode title when there's no season. Null when it has no
    /// episode number: Jellyfin's own fallback handles those fine (title + episode title).
    /// </summary>
    internal static string? EpisodeKey(XElement programme)
    {
        var title = programme.Element("title")?.Value.Trim();
        if (string.IsNullOrEmpty(title))
        {
            return null;
        }

        int? season = null, episode = null;
        foreach (var num in programme.Elements("episode-num"))
        {
            var system = (string?)num.Attribute("system");
            var text = num.Value.Trim();
            if (system == "xmltv_ns")
            {
                var parts = text.Split('.');
                if (parts.Length >= 2)
                {
                    if (TryNumber(parts[0], out var s))
                    {
                        season = s + 1;
                    }

                    if (TryNumber(parts[1], out var e))
                    {
                        episode = e + 1;
                    }
                }
            }
            else if (system == "onscreen" && episode is null)
            {
                var m = OnScreen.Match(text);
                if (m.Success)
                {
                    if (m.Groups["s"].Success)
                    {
                        season ??= int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
                    }

                    episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
                }
            }
        }

        if (episode is null or <= 0)
        {
            return null;
        }

        var key = Normalize(title) + "|" + (season?.ToString(CultureInfo.InvariantCulture) ?? string.Empty) + "|" + episode.Value.ToString(CultureInfo.InvariantCulture);
        if (season is null)
        {
            key += "|" + Normalize(programme.Element("sub-title")?.Value ?? string.Empty);
        }

        return key;
    }

    /// <summary>"EPJD" + 16 hex characters; never ends in 0000 (Jellyfin reads that as a whole show).</summary>
    internal static string MadeId(string key)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        if (hex.EndsWith("0000", StringComparison.Ordinal))
        {
            hex = hex[..15] + "1";
        }

        return "EPJD" + hex;
    }

    // "0" or "0/12" (number of total), as xmltv_ns writes them.
    private static bool TryNumber(string part, out int value)
    {
        var text = part.Split('/')[0].Trim();
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static string Normalize(string text) =>
        Regex.Replace(text.Trim().ToLowerInvariant(), @"\s+", " ");

    private static readonly Regex OnScreen = new(
        @"^\s*(?:S(?<s>\d+)\s*)?E(?<e>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool AddProgramId(XElement programme)
    {
        XElement? tms = null;
        foreach (var num in programme.Elements("episode-num"))
        {
            var system = (string?)num.Attribute("system");
            if (system == "dd_progid")
            {
                return false;
            }

            if (system == "tms" && tms is null && TmsProgramId.IsMatch(num.Value.Trim()))
            {
                tms = num;
            }
        }

        if (tms is null)
        {
            return false;
        }

        tms.AddAfterSelf(new XElement("episode-num", new XAttribute("system", "dd_progid"), tms.Value.Trim()));
        return true;
    }

    private static bool CleanProgramme(XElement programme, out string sample)
    {
        sample = string.Empty;

        var date = programme.Element("date")?.Value.Trim();
        if (date is null || date.Length < 4)
        {
            return false;
        }

        var dateYear = date[..4];
        bool changed = false;

        // A programme may carry several <title lang="..."> variants; clean each one.
        foreach (var title in programme.Elements("title"))
        {
            var match = TrailingYear.Match(title.Value.Trim());
            if (!match.Success || match.Groups["year"].Value != dateYear)
            {
                continue;
            }

            if (!changed)
            {
                sample = title.Value.Trim() + " -> " + match.Groups["name"].Value;
            }

            title.Value = match.Groups["name"].Value;
            changed = true;
        }

        return changed;
    }
}
