using System.Text.RegularExpressions;

namespace Showlist2026.Services;

public static class EpisodeNameParser
{
    // S01E02, S01E02E03, S01E02E03E04, SE01E02 (SHERLOCK-style), and the separated forms
    // S01.E02 / S01 E02 / S01_E02 / S01-E02 / S01 - E02. Without the optional separator those fell through
    // to the season-less "E02" fallback and were read as SEASON 1 - marking the wrong episode.
    private static readonly Regex SeMultiRegex = new(@"[Ss][Ee]?(?<season>\d{1,4})[ ._-]{0,3}[Ee](?<episode>\d{1,4})(?:[Ee](?<extra>\d{1,4}))*");
    // S01E01-E10 range (also S01.E01-E10)
    private static readonly Regex SeRangeRegex = new(@"[Ss][Ee]?(?<season>\d{1,4})[ ._-]{0,3}[Ee](?<epStart>\d{1,4})\s*-\s*[Ee](?<epEnd>\d{1,4})");
    // "Season 3 Episode 2" / "Season.3.Episode.02"
    private static readonly Regex SeasonEpisodeWordsRegex = new(@"Season[ ._-]*(?<season>\d{1,4})[ ._-]*Episode[ ._-]*(?<episode>\d{1,4})", RegexOptions.IgnoreCase);
    // 01x02. Bounded by non-digits and capped at 2/3 digits so a resolution such as 1920x1080
    // or 1280x720 is not read as season 1920 episode 1080 (which also blocked the E02/Part
    // fallbacks below from ever running for that file).
    private static readonly Regex XRegex = new(@"(?<!\d)(?<season>\d{1,2})[xX](?<episode>\d{1,3})(?!\d)");
    // Bare format: 102 = S1E02, 1202 = S12E02, delimited by . _ - or space. Not the number of a
    // codec tag written "H.264" / "x 265", which was read as season 2 episode 64/65.
    private static readonly Regex BareRegex = new(@"(?<![\.\-_ ][HhXx][\.\-_ ](?=26[456]))(?<=[\.\-_ ])(?<season>\d{1,2})(?<episode>\d{2})(?=[\.\-_ ])");
    // No-season patterns: E02, E2. Must start a word: "Se7en" is not episode 7.
    private static readonly Regex BareEpisodeRegex = new(@"(?<![A-Za-z0-9])[Ee](?<episode>\d{1,4})");
    // Part 2, Part 02
    private static readonly Regex PartRegex = new(@"(?:^|[\.\-_ ])Part[\s\.\-_]*(?<episode>\d{1,4})(?:$|[\.\-_ ])", RegexOptions.IgnoreCase);

    /// <summary>
    /// Parses season and episode numbers from a filename.
    /// Returns a list of (season, episode) tuples for multi-episode files.
    /// Returns null if no pattern matches.
    /// </summary>
    public static IReadOnlyList<(long season, long episode)>? Parse(string fileName)
    {
        // Try range first (S01E01-E10) since it's more specific than multi
        var rangeMatch = SeRangeRegex.Match(fileName);
        if (rangeMatch.Success)
        {
            var season = long.Parse(rangeMatch.Groups["season"].Value);
            var epStart = long.Parse(rangeMatch.Groups["epStart"].Value);
            var epEnd = long.Parse(rangeMatch.Groups["epEnd"].Value);
            if (epEnd >= epStart)
            {
                var results = new List<(long, long)>();
                for (long ep = epStart; ep <= epEnd; ep++)
                    results.Add((season, ep));
                return results;
            }
        }

        // Try S01E02E03E04 multi-episode
        var seMatch = SeMultiRegex.Match(fileName);
        if (seMatch.Success)
        {
            var season = long.Parse(seMatch.Groups["season"].Value);
            var results = new List<(long, long)>
            {
                (season, long.Parse(seMatch.Groups["episode"].Value))
            };
            foreach (Capture capture in seMatch.Groups["extra"].Captures)
            {
                results.Add((season, long.Parse(capture.Value)));
            }
            return results;
        }

        // Try "Season 3 Episode 2"
        var wordsMatch = SeasonEpisodeWordsRegex.Match(fileName);
        if (wordsMatch.Success)
        {
            return new[] { (long.Parse(wordsMatch.Groups["season"].Value), long.Parse(wordsMatch.Groups["episode"].Value)) };
        }

        // Try 01x02
        var xMatch = XRegex.Match(fileName);
        if (xMatch.Success)
        {
            return new[] { (long.Parse(xMatch.Groups["season"].Value), long.Parse(xMatch.Groups["episode"].Value)) };
        }

        // Try bare format (102, 1202) with year exclusion
        var bareMatch = BareRegex.Match(fileName);
        while (bareMatch.Success)
        {
            if (int.TryParse(bareMatch.Value, out var num) && num >= 1900 && num <= 2099)
            {
                bareMatch = bareMatch.NextMatch();
                continue;
            }
            return new[] { (long.Parse(bareMatch.Groups["season"].Value), long.Parse(bareMatch.Groups["episode"].Value)) };
        }

        // Try E02 / E2 (no season, assume season 1)
        var bareEpMatch = BareEpisodeRegex.Match(fileName);
        if (bareEpMatch.Success)
        {
            return new[] { (1L, long.Parse(bareEpMatch.Groups["episode"].Value)) };
        }

        // Try Part 2 / Part 02 (no season, assume season 1)
        var partMatch = PartRegex.Match(fileName);
        if (partMatch.Success)
        {
            return new[] { (1L, long.Parse(partMatch.Groups["episode"].Value)) };
        }

        return null;
    }

    /// <summary>
    /// Convenience method: returns just the first (season, episode) or null.
    /// Use this when only a single episode match is needed.
    /// </summary>
    public static (long season, long episode)? ParseFirst(string fileName)
    {
        var results = Parse(fileName);
        return results is { Count: > 0 } ? results[0] : null;
    }
}
