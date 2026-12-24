using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyDvrGuides.Providers;
using Jellyfin.Plugin.JellyDvrGuides.SchedulesDirect;

namespace Jellyfin.Plugin.JellyDvrGuides.Guides;

/// <summary>
/// Where a channel the Schedules Direct lineup lacks gets its guide: a station (from any lineup
/// in the account), or a channel of another guide source here. One setting line each:
/// "557.2 = 115945", "557.1 = fastchannels: directv.3346".
/// </summary>
public sealed record ChannelFallback(string Number, string? Station, string? Source, string? ChannelId)
{
    /// <summary>The target as written back: the station, or "source:channel".</summary>
    public string Target => Station ?? Source + ":" + ChannelId;

    /// <summary>The setting's lines; a line that isn't "number = target" is skipped.</summary>
    public static List<ChannelFallback> Parse(string? text)
    {
        var list = new List<ChannelFallback>();
        foreach (var raw in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.Split('#')[0].Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var number = TunerChannels.Normalize(line[..eq]);
            var target = line[(eq + 1)..].Trim();
            if (number.Length == 0 || target.Length == 0)
            {
                continue;
            }

            var colon = target.IndexOf(':');
            if (colon > 0)
            {
                var source = target[..colon].Trim();
                var channel = target[(colon + 1)..].Trim();
                if (source.Length > 0 && channel.Length > 0)
                {
                    list.Add(new ChannelFallback(number, null, source, channel));
                }
            }
            else if (target.All(char.IsLetterOrDigit))
            {
                list.Add(new ChannelFallback(number, target, null, null));
            }
        }

        return list.DistinctBy(f => f.Number).ToList();
    }

    /// <summary>
    /// The fallbacks a guide uses: for each wanted number (<paramref name="numbers"/>; null:
    /// none, the whole lineup is written) that <paramref name="lineup"/> lacks, its line in
    /// <paramref name="source"/>'s setting, else (with FillFromOtherLineups) the station with that
    /// number in another lineup of the account's local copy.
    /// </summary>
    public static List<ChannelFallback> Resolve(SdUpdater cache, string lineup, ISet<string>? numbers, Configuration.GuideSource source)
    {
        if (numbers is null)
        {
            return new List<ChannelFallback>();
        }

        var own = NumbersOf(cache.LineupPath(lineup)).Keys.ToHashSet(StringComparer.Ordinal);
        var missing = numbers.Where(n => !own.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var result = Parse(source.ChannelFallbacks).Where(f => missing.Contains(f.Number)).ToList();
        if (source.FillFromOtherLineups)
        {
            foreach (var other in cache.CachedLineups()?.OfType<JsonObject>().Select(l => l["lineup"]?.ToString()).Where(l => l is not null && !string.Equals(l, lineup, StringComparison.OrdinalIgnoreCase)) ?? Enumerable.Empty<string?>())
            {
                foreach (var (number, station) in NumbersOf(cache.LineupPath(other!)))
                {
                    if (missing.Contains(number) && result.All(f => f.Number != number))
                    {
                        result.Add(new ChannelFallback(number, station, null, null));
                    }
                }
            }
        }

        return result.OrderBy(f => f.Number, StringComparer.Ordinal).ToList();
    }

    /// <summary>A lineup's (normalized) channel numbers and their stations, from its local copy.</summary>
    public static Dictionary<string, string> NumbersOf(string lineupPath)
    {
        var numbers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(lineupPath))
        {
            return numbers;
        }

        var map = JsonNode.Parse(File.ReadAllText(lineupPath));
        foreach (var e in (map?["map"]?.AsArray() ?? new JsonArray()).OfType<JsonObject>())
        {
            var station = e["stationID"]?.ToString();
            var number = e["atscMajor"] is { } major
                ? major + "." + (e["atscMinor"]?.ToString() ?? "0")
                : e["channel"]?.ToString() ?? e["logicalChannelNumber"]?.ToString();
            if (station is not null && !string.IsNullOrEmpty(number))
            {
                numbers.TryAdd(TunerChannels.Normalize(number), station);
            }
        }

        return numbers;
    }

    /// <summary>A station's details (callsign, name, logo) from whichever local lineup copy has it.</summary>
    public static JsonObject? StationInfo(SdUpdater cache, string station)
    {
        foreach (var l in cache.CachedLineups()?.OfType<JsonObject>().Select(l => l["lineup"]?.ToString()).Where(l => l is not null) ?? Enumerable.Empty<string?>())
        {
            var path = cache.LineupPath(l!);
            if (!File.Exists(path))
            {
                continue;
            }

            var hit = (JsonNode.Parse(File.ReadAllText(path))?["stations"]?.AsArray() ?? new JsonArray())
                .OfType<JsonObject>()
                .FirstOrDefault(s => s["stationID"]?.ToString() == station);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }
}
