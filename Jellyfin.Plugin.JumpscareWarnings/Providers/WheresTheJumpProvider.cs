using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JumpscareWarnings.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

/// <summary>
/// Fallback lookup against WheresTheJump.com's full movie index and timestamp pages.
/// </summary>
public sealed partial class WheresTheJumpProvider : IJumpscareProvider
{
    private const string MovieListUrl = "https://wheresthejump.com/full-movie-list/";
    private const string UserAgent = "Jellyfin-JumpscareWarnings/1.0";
    private static readonly TimeSpan IndexTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan MinRequestSpacing = TimeSpan.FromMilliseconds(1200);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WheresTheJumpProvider> _logger;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly SemaphoreSlim _rateLimitLock = new(1, 1);

    private DateTime _lastIndexLoadUtc = DateTime.MinValue;
    private DateTime _lastHttpRequestUtc = DateTime.MinValue;
    private Dictionary<(string NormTitle, int Year), string> _titleYearToUrl = [];

    public WheresTheJumpProvider(IHttpClientFactory httpClientFactory, ILogger<WheresTheJumpProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public JumpscareSource Source => JumpscareSource.WheresTheJump;

    public async Task<JumpscareLookupResult?> LookupAsync(MediaLookupQuery query, CancellationToken cancellationToken)
    {
        if (query.IsEpisode || !query.Year.HasValue)
        {
            return null;
        }

        await EnsureIndexLoadedAsync(cancellationToken).ConfigureAwait(false);

        string normTitle = TitleNormalizer.Normalize(query.Title);
        if (string.IsNullOrEmpty(normTitle))
        {
            return null;
        }

        string? movieUrl = null;
        if (!_titleYearToUrl.TryGetValue((normTitle, query.Year.Value), out movieUrl) &&
            !_titleYearToUrl.TryGetValue((normTitle, query.Year.Value - 1), out movieUrl))
        {
            _titleYearToUrl.TryGetValue((normTitle, query.Year.Value + 1), out movieUrl);
        }

        if (string.IsNullOrWhiteSpace(movieUrl))
        {
            return null;
        }

        try
        {
            string html = await FetchPoliteAsync(movieUrl, cancellationToken).ConfigureAwait(false);
            JumpscareLookupResult? result = ParseMoviePageHtml(html, movieUrl, query.ImdbId);
            if (result is not null)
            {
                _logger.LogInformation(
                    "WheresTheJump matched '{Title}' ({Year}) with {Count} jumpscares.",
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
            _logger.LogWarning(ex, "WheresTheJump lookup failed for '{Title}' ({Url})", query.Title, movieUrl);
            return null;
        }
    }

    private async Task EnsureIndexLoadedAsync(CancellationToken cancellationToken)
    {
        if (_titleYearToUrl.Count > 0 && DateTime.UtcNow - _lastIndexLoadUtc < IndexTtl)
        {
            return;
        }

        await _indexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_titleYearToUrl.Count > 0 && DateTime.UtcNow - _lastIndexLoadUtc < IndexTtl)
            {
                return;
            }

            string? cachePath = Plugin.Instance?.DataFolderPath is { Length: > 0 } dir
                ? Path.Combine(dir, "wheresthejump-index.html")
                : null;

            string? html = null;
            if (cachePath is not null && File.Exists(cachePath) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < IndexTtl)
            {
                html = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    html = await FetchPoliteAsync(MovieListUrl, cancellationToken).ConfigureAwait(false);
                    if (cachePath is not null && !string.IsNullOrWhiteSpace(html))
                    {
                        await File.WriteAllTextAsync(cachePath, html, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not refresh WheresTheJump movie index; falling back to disk cache if present.");
                    if (cachePath is not null && File.Exists(cachePath))
                    {
                        html = await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(html))
            {
                _titleYearToUrl = ParseMovieListHtml(html);
                _lastIndexLoadUtc = DateTime.UtcNow;
                _logger.LogInformation("Loaded {Count} movies from WheresTheJump index.", _titleYearToUrl.Count);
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

    public static Dictionary<(string NormTitle, int Year), string> ParseMovieListHtml(string html)
    {
        var map = new Dictionary<(string, int), string>();

        foreach (Match row in TableRowRegex().Matches(html))
        {
            string url = row.Groups["url"].Value.Trim();
            string rawTitle = WebUtility.HtmlDecode(HtmlTagRegex().Replace(row.Groups["title"].Value, string.Empty));
            if (!int.TryParse(row.Groups["year"].Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int year))
            {
                continue;
            }

            string normTitle = TitleNormalizer.Normalize(rawTitle);
            if (!string.IsNullOrEmpty(normTitle) && !string.IsNullOrEmpty(url))
            {
                map.TryAdd((normTitle, year), url);
            }
        }

        return map;
    }

    public static JumpscareLookupResult? ParseMoviePageHtml(string html, string? sourceUrl = null, string? expectedImdbId = null)
    {
        // If both the page and Jellyfin know the IMDb ID, verify they don't disagree (prevents same-name collisions).
        if (!string.IsNullOrWhiteSpace(expectedImdbId))
        {
            Match imdbMatch = ImdbLinkRegex().Match(html);
            if (imdbMatch.Success &&
                !string.Equals(imdbMatch.Groups[1].Value, expectedImdbId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        int? runtimeMinutes = null;
        Match runtimeMatch = RuntimeRegex().Match(html);
        if (runtimeMatch.Success &&
            int.TryParse(runtimeMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins))
        {
            runtimeMinutes = mins;
        }

        // Narrow search starting from the "Jump Scare Times" heading if present
        string section = html;
        Match headerMatch = JumpScareTimesHeadingRegex().Match(html);
        if (headerMatch.Success)
        {
            section = html[headerMatch.Index..];
        }

        var events = new List<JumpscareEvent>();
        foreach (Match pMatch in ScareParagraphRegex().Matches(section))
        {
            string inner = pMatch.Groups[1].Value.Trim();
            bool isMajor = inner.StartsWith("<strong>", StringComparison.OrdinalIgnoreCase) ||
                           inner.StartsWith("<b>", StringComparison.OrdinalIgnoreCase);

            string plain = WebUtility.HtmlDecode(HtmlTagRegex().Replace(inner, string.Empty)).Trim();
            Match lineMatch = TimestampLineRegex().Match(plain);
            if (!lineMatch.Success)
            {
                continue;
            }

            if (!TitleNormalizer.TryParseTimestamp(lineMatch.Groups["time"].Value, out TimeSpan ts))
            {
                continue;
            }

            string? desc = lineMatch.Groups["desc"].Success ? lineMatch.Groups["desc"].Value.Trim() : null;
            if (string.IsNullOrWhiteSpace(desc))
            {
                desc = null;
            }

            events.Add(new JumpscareEvent
            {
                Timestamp = ts,
                Severity = isMajor ? JumpscareSeverity.Major : JumpscareSeverity.Minor,
                Description = desc
            });
        }

        if (events.Count == 0)
        {
            return null;
        }

        var deduped = events
            .GroupBy(e => (long)Math.Round(e.Timestamp.TotalSeconds))
            .Select(g => g.OrderByDescending(x => x.Severity).First())
            .OrderBy(e => e.Timestamp)
            .ToList();

        return new JumpscareLookupResult
        {
            Source = JumpscareSource.WheresTheJump,
            Events = deduped,
            ExpectedRuntimeMinutes = runtimeMinutes,
            SourceUrl = sourceUrl
        };
    }

    [GeneratedRegex(@"<tr[^>]*>\s*<td[^>]*>\s*<a[^>]*href=[""'](?<url>https?://wheresthejump\.com/[^""']+)[""'][^>]*>(?<title>.*?)</a>\s*</td>\s*<td[^>]*>.*?</td>\s*<td[^>]*>(?<year>\d{4})</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"imdb\.com/title/(tt\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ImdbLinkRegex();

    [GeneratedRegex(@"Runtime:?\s*</strong>\s*(\d+)\s*minutes", RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeRegex();

    [GeneratedRegex(@"Jump\s+Scare\s+Times", RegexOptions.IgnoreCase)]
    private static partial Regex JumpScareTimesHeadingRegex();

    [GeneratedRegex(@"<p[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScareParagraphRegex();

    [GeneratedRegex(@"^(?<time>\d{1,2}:\d{2}(?::\d{2})?)\s*(?:[\u2013\u2014\-:]\s*(?<desc>.+))?$")]
    private static partial Regex TimestampLineRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
