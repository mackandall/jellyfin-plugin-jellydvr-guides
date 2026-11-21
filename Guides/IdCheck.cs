using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyDvrGuides.Guides;

/// <summary>
/// Looks at the XMLTV guides Jellyfin reads directly (not through this plugin) for numbered
/// episodes without ids, which make Jellyfin skip later seasons as duplicates (see
/// <see cref="GuideCleaner"/>). Each guide is read at most every half hour.
/// </summary>
public sealed class IdCheck
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactory _http;
    private readonly IConfigurationManager _config;
    private readonly ILogger<IdCheck> _logger;
    private readonly Dictionary<string, (DateTime At, Finding Finding)> _seen = new(StringComparer.OrdinalIgnoreCase);

    public IdCheck(IHttpClientFactory http, IConfigurationManager config, ILogger<IdCheck> logger)
    {
        _http = http;
        _config = config;
        _logger = logger;
    }

    /// <summary>One guide provider reading a guide whose episodes have no ids.</summary>
    public sealed record Finding(string ProviderId, string Path, string[] Tuners, int Programmes, int WithoutIds, int Clashes, IReadOnlyList<string> Shows, string? Error);

    /// <summary>Jellyfin's XMLTV providers that read a guide directly, each checked (only those with episodes lacking ids).</summary>
    public async Task<List<Finding>> FindAsync(CancellationToken cancellationToken)
    {
        var found = new List<Finding>();
        foreach (var p in Direct())
        {
            var f = await CheckAsync(p, cancellationToken).ConfigureAwait(false);
            if (f.WithoutIds > 0)
            {
                found.Add(f);
            }
        }

        return found;
    }

    /// <summary>The provider if it reads a guide directly over http(s).</summary>
    public ListingsProviderInfo? Provider(string providerId) => Direct().FirstOrDefault(p => p.Id == providerId);

    private IEnumerable<ListingsProviderInfo> Direct() =>
        _config.GetConfiguration<LiveTvOptions>("livetv").ListingProviders
            .Where(p => p.Type == "xmltv" && p.Path is { } path
                && path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && path.IndexOf("/JellyDvrGuides/", StringComparison.OrdinalIgnoreCase) < 0
                && path.IndexOf("/XmltvCleaner/", StringComparison.OrdinalIgnoreCase) < 0);

    private async Task<Finding> CheckAsync(ListingsProviderInfo p, CancellationToken cancellationToken)
    {
        var tuners = p.EnableAllTuners ? Array.Empty<string>() : p.EnabledTuners;
        lock (_seen)
        {
            if (_seen.TryGetValue(p.Path, out var hit) && DateTime.UtcNow - hit.At < KeepFor)
            {
                return hit.Finding with { ProviderId = p.Id, Tuners = tuners };
            }
        }

        Finding finding;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var response = await _http.CreateClient().GetAsync(p.Path, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                var r = await Task.Run(() => GuideCleaner.Clean(input, Stream.Null, timeout.Token, false, false, false), timeout.Token).ConfigureAwait(false);
                finding = new Finding(p.Id, p.Path, tuners, r.Programmes, r.WithoutIds, r.Clashes, r.ClashShows, null);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Couldn't check the guide at {Path} for episode ids: {Error}", p.Path, ex.Message);
            finding = new Finding(p.Id, p.Path, tuners, 0, 0, 0, Array.Empty<string>(), ex.Message);
        }

        lock (_seen)
        {
            _seen[p.Path] = (DateTime.UtcNow, finding);
        }

        return finding;
    }
}
