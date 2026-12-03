using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

/// <summary>
/// Looks up movie jumpscare timestamps from WhenJumpScare.com using its public sitemap
/// (TMDB-ID keyed URLs) and embedded Schema.org JSON-LD ItemList metadata.
/// </summary>
public sealed partial class WhenJumpScareProvider : IJumpscareProvider
{
    private const string SitemapUrl = "https://www.whenjumpscare.com/sitemap.xml";
    private const string UserAgent = "Jellyfin-JumpscareWarnings/1.0";
    private static readonly TimeSpan IndexTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan MinRequestSpacing = TimeSpan.FromMilliseconds(1100);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WhenJumpScareProvider> _logger;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly SemaphoreSlim _rateLimitLock = new(1, 1);

    private DateTime _lastIndexLoadUtc = DateTime.MinValue;
    private DateTime _lastHttpRequestUtc = DateTime.MinValue;
    private Dictionary<string, string> _tmdbToUrl = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(string NormTitle, int Year), string> _titleYearToUrl = [];

    public WhenJumpScareProvider(IHttpClientFactory httpClientFactory, ILogger<WhenJumpScareProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public JumpscareSource Source => JumpscareSource.WhenJumpScare;

    public async Task<JumpscareLookupResult?> LookupAsync(MediaLookupQuery query, CancellationToken cancellationToken)
    {
        if (query.IsEpisode)
        {
            // WhenJumpScare sitemap indexes movies only; episodes fall through to CustomJson / FFmpeg audio analysis.
            return null;
        }

        await EnsureIndexLoadedAsync(cancellationToken).ConfigureAwait(false);

        string? movieUrl = ResolveUrl(query);
        if (string.IsNullOrWhiteSpace(movieUrl))
        {
            return null;
        }

        try
        {
            string html = await FetchPoliteAsync(movieUrl, cancellationToken).ConfigureAwait(false);
            JumpscareLookupResult? result = ParseMoviePageHtml(html, movieUrl);
            if (result is not null)
            {
                _logger.LogInformation(
                    "WhenJumpScare matched '{Title}' ({Year}) with {Count} jumpscares.",
                    query.Title,
                    query.Year,
                    result.Events.Count);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WhenJumpScare lookup failed for '{Title}' ({Url})", query.Title, movieUrl);
            return null;
        }
    }

    private string? ResolveUrl(MediaLookupQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.TmdbId) &&
            _tmdbToUrl.TryGetValue(query.TmdbId.Trim(), out string? byTmdb))
        {
            return byTmdb;
        }

        string normTitle = TitleNormalizer.Normalize(query.Title);
        if (string.IsNullOrEmpty(normTitle) || !query.Year.HasValue)
        {
            return null;
        }

        if (_titleYearToUrl.TryGetValue((normTitle, query.Year.Value), out string? exact))
        {
            return exact;
        }

        if (_titleYearToUrl.TryGetValue((normTitle, query.Year.Value - 1), out string? prevYear))
        {
            return prevYear;
        }

        if (_titleYearToUrl.TryGetValue((normTitle, query.Year.Value + 1), out string? nextYear))
        {
            return nextYear;
        }

        return null;
    }

    private async Task EnsureIndexLoadedAsync(CancellationToken cancellationToken)
    {
        if (_tmdbToUrl.Count > 0 && DateTime.UtcNow - _lastIndexLoadUtc < IndexTtl)
        {
            return;
        }

        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tmdbToUrl.Count > 0 && DateTime.UtcNow - _lastIndexLoadUtc < IndexTtl)
            {
                return;
            }

            string? cachePath = Plugin.Instance?.DataFolderPath is { Length: > 0 } dir
                ? Path.Combine(dir, "whenjumpscare-sitemap.xml")
                : null;

            string? xml = null;
            if (cachePath is not null && File.Exists(cachePath) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < IndexTtl)
            {
                xml = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    xml = await FetchPoliteAsync(SitemapUrl, cancellationToken).ConfigureAwait(false);
                    if (cachePath is not null && !string.IsNullOrWhiteSpace(xml))
                    {
                        await File.WriteAllTextAsync(cachePath, xml, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not refresh WhenJumpScare sitemap; falling back to disk cache if present.");
                    if (cachePath is not null && File.Exists(cachePath))
                    {
                        xml = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(xml))
            {
                (Dictionary<string, string> tmdbMap, Dictionary<(string, int), string> titleYearMap) = ParseSitemapXml(xml);
                _tmdbToUrl = tmdbMap;
                _titleYearToUrl = titleYearMap;
                _lastIndexLoadUtc = DateTime.UtcNow;
                _logger.LogInformation("Loaded {Count} movie URLs from WhenJumpScare sitemap.", _tmdbToUrl.Count);
            }
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private async Task<string> FetchPoliteAsync(string url, CancellationToken cancellationToken)
    {
        await _rateLimitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TimeSpan elapsed = DateTime.UtcNow - _lastHttpRequestUtc;
            if (elapsed < MinRequestSpacing)
            {
                await Task.Delay(MinRequestSpacing - elapsed, cancellationToken).ConfigureAwait(false);
            }

            using HttpClient client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            _lastHttpRequestUtc = DateTime.UtcNow;
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _rateLimitLock.Release();
        }
    }

    public static (Dictionary<string, string> TmdbToUrl, Dictionary<(string NormTitle, int Year), string> TitleYearToUrl) ParseSitemapXml(string xml)
    {
        var tmdbMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var titleYearMap = new Dictionary<(string, int), string>();

        foreach (Match match in SitemapMovieLocRegex().Matches(xml))
        {
            string url = match.Groups["url"].Value;
            string tmdbId = match.Groups["tmdb"].Value;
            string slug = match.Groups["slug"].Value;

            tmdbMap[tmdbId] = url;

            Match yearMatch = TrailingYearSlugRegex().Match(slug);
            if (yearMatch.Success &&
                int.TryParse(yearMatch.Groups["year"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year))
            {
                string titleSlug = yearMatch.Groups["title"].Value.Replace('-', ' ');
                string normTitle = TitleNormalizer.Normalize(titleSlug);
                if (!string.IsNullOrEmpty(normTitle))
                {
                    titleYearMap.TryAdd((normTitle, year), url);
                }
            }
        }

        return (tmdbMap, titleYearMap);
    }

    public static JumpscareLookupResult? ParseMoviePageHtml(string html, string? sourceUrl = null)
    {
        var events = new List<JumpscareEvent>();
        int? runtimeMinutes = null;

        foreach (Match scriptMatch in JsonLdScriptRegex().Matches(html))
        {
            string json = scriptMatch.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(json))
            {
                continue;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("@type", out JsonElement typeProp))
                {
                    continue;
                }

                string? schemaType = typeProp.GetString();
                if (string.Equals(schemaType, "Movie", StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("duration", out JsonElement durProp))
                {
                    runtimeMinutes ??= ParseIsoDurationMinutes(durProp.GetString());
                }
                else if (string.Equals(schemaType, "ItemList", StringComparison.OrdinalIgnoreCase) &&
                         root.TryGetProperty("itemListElement", out JsonElement listProp) &&
                         listProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in listProp.EnumerateArray())
                    {
                        if (!item.TryGetProperty("name", out JsonElement nameProp))
                        {
                            continue;
                        }

                        string? entryName = nameProp.GetString();
                        if (string.IsNullOrWhiteSpace(entryName))
                        {
                            continue;
                        }

                        Match scareMatch = JsonLdScareItemRegex().Match(entryName);
                        if (scareMatch.Success &&
                            TitleNormalizer.TryParseTimestamp(scareMatch.Groups["time"].Value, out TimeSpan ts))
                        {
                            bool isMajor = string.Equals(scareMatch.Groups["sev"].Value, "major", StringComparison.OrdinalIgnoreCase);
                            events.Add(new JumpscareEvent
                            {
                                Timestamp = ts,
                                Severity = isMajor ? JumpscareSeverity.Major : JumpscareSeverity.Minor
                            });
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore unrelated or malformed JSON-LD blocks.
            }
        }

        if (events.Count == 0)
        {
            return null;
        }

        // Deduplicate & sort chronologically
        var deduped = events
            .GroupBy(e => (long)Math.Round(e.Timestamp.TotalSeconds))
            .Select(g => g.OrderByDescending(x => x.Severity).First())
            .OrderBy(e => e.Timestamp)
            .ToList();

        return new JumpscareLookupResult
        {
            Source = JumpscareSource.WhenJumpScare,
            Events = deduped,
            ExpectedRuntimeMinutes = runtimeMinutes,
            SourceUrl = sourceUrl
        };
    }

    public static int? ParseIsoDurationMinutes(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
        {
            return null;
        }

        Match m = IsoDurationRegex().Match(iso);
        if (!m.Success)
        {
            return null;
        }

        int hours = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture) : 0;
        int mins = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        int total = (hours * 60) + mins;
        return total > 0 ? total : null;
    }

    [GeneratedRegex(@"<loc>(?<url>https?://(?:www\.)?whenjumpscare\.com/movie/(?<tmdb>\d+)-(?<slug>[^<]+))</loc>", RegexOptions.IgnoreCase)]
    private static partial Regex SitemapMovieLocRegex();

    [GeneratedRegex(@"^(?<title>.+)-(?<year>(?:19|20)\d{2})$")]
    private static partial Regex TrailingYearSlugRegex();

    [GeneratedRegex(@"<script[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdScriptRegex();

    [GeneratedRegex(@"(?<sev>Major|Minor)\s+jumpscare\s+at\s+(?<time>\d{1,2}:\d{2}(?::\d{2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex JsonLdScareItemRegex();

    [GeneratedRegex(@"^PT(?:(?<h>\d+)H)?(?:(?<m>\d+)M)?", RegexOptions.IgnoreCase)]
    private static partial Regex IsoDurationRegex();
}
