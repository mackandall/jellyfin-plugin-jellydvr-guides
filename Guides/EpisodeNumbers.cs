using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyDvrGuides.Guides;

/// <summary>
/// Episode numbers from TVmaze for programmes that have an episode title but no number.
/// TV Everywhere guides (FastChannels' Discovery TVE) give none, and Jellyfin then names a
/// recording by date only: two episodes recorded the same day became one episode with two
/// "versions", and the second was never scanned for commercials (Diners, Drive-Ins and Dives,
/// 2026-12-18). With a number Jellyfin records "Show S2026E07 Title" and lists each on its own.
///
/// A number is given only when exactly one of the show's episodes has that title (punctuation
/// and "&amp;"/"and" aside), which also guards against TVmaze picking the wrong show for a
/// name. Each show is looked up once a day (cached on disk, misses too), at most
/// <see cref="MaxLookupsPerRefresh"/> new ones per guide refresh, paced for TVmaze's limit of
/// 20 requests in 10 seconds. Seasons are TVmaze's: for some shows that is the year.
/// </summary>
public sealed partial class EpisodeNumbers
{
    /// <summary>Shows looked up on TVmaze in one refresh; the rest come in at the next ones.</summary>
    public const int MaxLookupsPerRefresh = 60;

    private static readonly TimeSpan Fresh = TimeSpan.FromDays(1);
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(600);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EpisodeNumbers> _logger;

    public EpisodeNumbers(IHttpClientFactory httpClientFactory, IApplicationPaths paths, ILogger<EpisodeNumbers> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        Directory = Path.Combine(paths.DataPath, Plugin.DataFolderName, "tvmaze");
    }

    /// <summary>Where the looked-up shows are kept.</summary>
    public string Directory { get; }

    /// <summary>A show's episode as TVmaze numbers it.</summary>
    public sealed record Episode(int Season, int Number, string Name);

    private sealed record Cached(bool Found, int TvMazeId, List<Episode> Episodes);

    [GeneratedRegex("[^a-z0-9]")]
    private static partial Regex NotLetterOrDigit();

    /// <summary>A title as compared: lower case, "&amp;" read as "and", letters and digits only.</summary>
    public static string Normalize(string text) =>
        NotLetterOrDigit().Replace(text.ToLowerInvariant().Replace("&", "and", StringComparison.Ordinal), string.Empty);

    /// <summary>The key of a show's episode in the numbers <see cref="LookupAsync"/> returns.</summary>
    public static string Key(string show, string episodeTitle) => Normalize(show) + "|" + Normalize(episodeTitle);

    /// <summary>
    /// The show and episode title of a programme that needs a number: it has both, and no episode
    /// number of its own (xmltv_ns or onscreen). Null otherwise.
    /// </summary>
    public static (string Show, string Title)? Wants(XElement programme)
    {
        var show = programme.Element("title")?.Value.Trim();
        var title = programme.Element("sub-title")?.Value.Trim();
        if (string.IsNullOrEmpty(show) || string.IsNullOrEmpty(title) || Normalize(title).Length == 0)
        {
            return null;
        }

        foreach (var num in programme.Elements("episode-num"))
        {
            var system = (string?)num.Attribute("system");
            if (system is "xmltv_ns" or "onscreen" && num.Value.Trim().Length > 0)
            {
                return null;
            }
        }

        return (show, title);
    }

    /// <summary>The shows and titles in a guide that need numbers (read once, nothing kept but those).</summary>
    public static Dictionary<string, HashSet<string>> Wanted(Stream guide, CancellationToken ct)
    {
        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(guide, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true });
        reader.MoveToContent();
        while (!reader.EOF)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "programme")
            {
                var programme = (XElement)XNode.ReadFrom(reader);
                if (Wants(programme) is { } w)
                {
                    if (!wanted.TryGetValue(w.Show, out var titles))
                    {
                        wanted[w.Show] = titles = new HashSet<string>(StringComparer.Ordinal);
                    }

                    titles.Add(w.Title);
                }
            }
            else
            {
                reader.Read();
            }
        }

        return wanted;
    }

    /// <summary>
    /// Each title of <paramref name="wanted"/> one episode of its show has, numbered (by
    /// <see cref="Key"/>). A title two episodes share is left out: it can't be told which.
    /// </summary>
    public static Dictionary<string, (int Season, int Episode)> Match(string show, IEnumerable<string> wanted, IEnumerable<Episode> episodes)
    {
        var byTitle = episodes
            .Where(e => e.Season > 0 && e.Number > 0)
            .GroupBy(e => Normalize(e.Name))
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var title in wanted)
        {
            if (byTitle.TryGetValue(Normalize(title), out var found) && found.Count == 1)
            {
                result[Key(show, title)] = (found[0].Season, found[0].Number);
            }
        }

        return result;
    }

    /// <summary>The numbers TVmaze gives the wanted titles, by <see cref="Key"/>; looks up shows not looked up today.</summary>
    public async Task<Dictionary<string, (int Season, int Episode)>> LookupAsync(Dictionary<string, HashSet<string>> wanted, CancellationToken ct)
    {
        var numbers = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        System.IO.Directory.CreateDirectory(Directory);
        var lookups = 0;
        foreach (var (show, titles) in wanted.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var cached = Read(show);
            if (cached is null)
            {
                if (lookups >= MaxLookupsPerRefresh)
                {
                    continue;
                }

                if (lookups > 0)
                {
                    await Task.Delay(Pace, ct).ConfigureAwait(false);
                }

                lookups++;
                cached = await FetchAsync(show, ct).ConfigureAwait(false);
                if (cached is null)
                {
                    continue; // TVmaze unreachable: try again next time
                }

                Write(show, cached);
            }

            if (cached.Found)
            {
                foreach (var kv in Match(show, titles, cached.Episodes))
                {
                    numbers[kv.Key] = kv.Value;
                }
            }
        }

        if (lookups > 0)
        {
            _logger.LogInformation("Looked up {Count} show(s) on TVmaze for episode numbers", lookups);
        }

        return numbers;
    }

    private async Task<Cached?> FetchAsync(string show, CancellationToken ct)
    {
        var url = "https://api.tvmaze.com/singlesearch/shows?embed=episodes&q=" + Uri.EscapeDataString(show);
        try
        {
            using var response = await _httpClientFactory.CreateClient().GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new Cached(false, 0, new List<Episode>());
            }

            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            // TVmaze matches loosely ("Task" finds "Taskmaster"): the name must be the same, else no numbers.
            var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            if (Normalize(name) != Normalize(show))
            {
                return new Cached(false, 0, new List<Episode>());
            }

            var episodes = new List<Episode>();
            if (root.TryGetProperty("_embedded", out var embedded) && embedded.TryGetProperty("episodes", out var list))
            {
                foreach (var e in list.EnumerateArray())
                {
                    if (e.TryGetProperty("season", out var s) && s.ValueKind == JsonValueKind.Number
                        && e.TryGetProperty("number", out var num) && num.ValueKind == JsonValueKind.Number
                        && e.TryGetProperty("name", out var title) && title.GetString() is { } t)
                    {
                        episodes.Add(new Episode(s.GetInt32(), num.GetInt32(), t));
                    }
                }
            }

            return new Cached(true, root.TryGetProperty("id", out var id) ? id.GetInt32() : 0, episodes);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("TVmaze lookup of {Show} failed: {Error}", show, ex.Message);
            return null;
        }
    }

    private string PathOf(string show) =>
        Path.Combine(Directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(show))))[..16].ToLowerInvariant() + ".json");

    private Cached? Read(string show)
    {
        var path = PathOf(show);
        try
        {
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - Fresh)
            {
                return null;
            }

            return JsonSerializer.Deserialize<Cached>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(string show, Cached cached)
    {
        try
        {
            File.WriteAllText(PathOf(show), JsonSerializer.Serialize(cached));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not keep the TVmaze lookup of {Show}: {Error}", show, ex.Message);
        }
    }
}
