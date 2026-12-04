using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.JumpscareWarnings.Models;

namespace Jellyfin.Plugin.JumpscareWarnings.Providers;

public sealed record MediaLookupQuery(
    string Title,
    int? Year,
    string? TmdbId,
    string? ImdbId,
    bool IsEpisode,
    string? SeriesName = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null);

public interface IJumpscareProvider
{
    JumpscareSource Source { get; }

    Task<JumpscareLookupResult?> LookupAsync(MediaLookupQuery query, CancellationToken cancellationToken);
}

public static partial class TitleNormalizer
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
            }
        }

        string collapsed = WhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        return collapsed;
    }

    public static bool TryParseTimestamp(string raw, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        string[] parts = trimmed.Split(':');
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
            double.TryParse(parts[2].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
            h >= 0 && m >= 0 && m < 60 && s >= 0 && s < 60)
        {
            result = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(s);
            return result >= TimeSpan.Zero;
        }

        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m2) &&
            double.TryParse(parts[1].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double s2) &&
            m2 >= 0 && s2 >= 0 && s2 < 60)
        {
            result = TimeSpan.FromMinutes(m2) + TimeSpan.FromSeconds(s2);
            return result >= TimeSpan.Zero;
        }

        if (parts.Length == 1 &&
            double.TryParse(trimmed.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double totalSeconds) &&
            !double.IsNaN(totalSeconds) && !double.IsInfinity(totalSeconds) && totalSeconds >= 0)
        {
            result = TimeSpan.FromSeconds(totalSeconds);
            return true;
        }

        return false;
    }

    public static string FormatTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        int totalHours = (int)ts.TotalHours;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{totalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
