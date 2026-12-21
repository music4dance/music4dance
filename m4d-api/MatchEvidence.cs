using System.Globalization;
using System.Text;

namespace m4dApi;

public record Evidence(string TitleMatch, string ArtistMatch, int? LengthDeltaSeconds, string Confidence);

/// <summary>
/// Compares a recognized title and artist with a title/artist search hit. Pure strings in,
/// evidence out, so the rules can be tuned (or moved) without touching the search code.
/// </summary>
public static class MatchEvidence
{
    // Two lengths this close are the same recording or a version close enough to dance the same
    // (a remaster, a regional release). A copy of SharedIdMatcher.LengthTolerance, since m4d-api
    // doesn't reference m4dModels: change the two together
    public const int LengthTolerance = 15;

    public static Evidence Build(
        string requestedTitle, string requestedArtist, int? requestedSeconds,
        string title, string artist, int? lengthSeconds)
    {
        var titleMatch = TextMatch(requestedTitle, title);
        var artistMatch = ArtistMatch(requestedArtist, artist);
        int? delta = requestedSeconds.HasValue && lengthSeconds.HasValue
            ? Math.Abs(requestedSeconds.Value - lengthSeconds.Value)
            : null;

        // A partial title ("Blue Bayou" vs "Blue Bayou (Remix)") or an unrelated artist is low,
        // since the text alone can't tell a same-tempo version from a different arrangement. The
        // same title and artist is high within LengthTolerance (or with no length to compare);
        // further apart it's medium: a live take or an extended mix may still dance the same,
        // but it needs a person to say so
        var confidence = titleMatch is "partial" or "none" || artistMatch == "none"
            ? "low"
            : SameSong(titleMatch, artistMatch, delta) ? "high" : "medium";

        return new Evidence(titleMatch, artistMatch, delta, confidence);
    }

    /// <summary>
    /// The same song for music4dance's purposes: a title and an artist that are each exact or
    /// normalized, and lengths within LengthTolerance (or no length to compare), whatever the
    /// ISRCs. The review page attaches these without a per-row check.
    /// </summary>
    public static bool SameSong(Evidence evidence) =>
        SameSong(evidence.TitleMatch, evidence.ArtistMatch, evidence.LengthDeltaSeconds);

    private static bool SameSong(string titleMatch, string artistMatch, int? delta) =>
        titleMatch is "exact" or "normalized" && artistMatch is "exact" or "normalized"
        && (delta == null || delta <= LengthTolerance);

    /// <summary>
    /// A title/artist hit that isn't the requested song at all, only one that shares a word with
    /// it: a title that doesn't match ("Spanish Rice" for "Rice Rice Baby"), or one that matches
    /// only in part by an unrelated artist ("Ice" by Pablo Nouvelle for "Ice Ice Baby" by Vanilla
    /// Ice). The resolver leaves these out rather than return them as low-confidence candidates,
    /// so a track the catalog doesn't have comes back as none instead of fuzzy. An exact title by
    /// a different artist (a cover) and a partial title by the same artist (a live version or a
    /// remaster) stay, as low or medium. Matching errs on the liberal side: an artist that shares
    /// a name with the requested one ("Bruno Mars &amp; Mark Ronson" for "Mark Ronson, Bruno Mars")
    /// counts as partial, not none, so a remaster by a differently credited act is kept.
    /// </summary>
    public static bool Unrelated(Evidence evidence) =>
        evidence.TitleMatch == "none" || (evidence.TitleMatch == "partial" && evidence.ArtistMatch == "none");

    /// <summary>
    /// exact (ignoring case and surrounding space), normalized (same letters and digits once
    /// accents, apostrophes, punctuation and joining words such as "and" and "feat." are
    /// dropped), partial (one contains the other), or none.
    /// </summary>
    public static string TextMatch(string requested, string found)
    {
        if (string.Equals(requested?.Trim(), found?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return "exact";
        }
        var a = Normalize(requested);
        var b = Normalize(found);
        if (a.Length == 0 || b.Length == 0)
        {
            return "none";
        }
        return a == b ? "normalized" : a.Contains(b) || b.Contains(a) ? "partial" : "none";
    }

    /// <summary>
    /// TextMatch, except that two artists that would be none but share a name ("Simon &amp;
    /// Garfunkel" and "Paul Simon", "Bruno Mars &amp; Mark Ronson" and "Mark Ronson, Bruno Mars")
    /// are partial. Filler words ("the", "band", "orchestra") don't count as a shared name.
    /// </summary>
    public static string ArtistMatch(string requested, string found)
    {
        var match = TextMatch(requested, found);
        if (match != "none")
        {
            return match;
        }
        var requestedWords = Words(requested);
        return Words(found).Any(requestedWords.Contains) ? "partial" : "none";
    }

    private static HashSet<string> Words(string s) =>
        [.. Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !ArtistFiller.Contains(w))];

    private static readonly HashSet<string> ArtistFiller =
    [
        "the", "a", "an", "of", "his", "her", "their", "band", "orchestra", "dj", "mc", "lil",
        "el", "la", "las", "le", "les", "los", "de", "y"
    ];

    // Joining words that catalogs spell differently ("&" or "and", "feat." or a comma) and that
    // carry no meaning for a match; dropped from both sides
    private static readonly HashSet<string> Connectors = ["and", "feat", "ft", "featuring"];

    private static string Normalize(string s)
    {
        var decomposed = (s ?? string.Empty).Normalize(NormalizationForm.FormD);
        var kept = decomposed
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            // An apostrophe joins rather than splits, so "Don't" matches "Dont"
            .Where(c => c is not ('\'' or '\u2019' or '\u2018' or '\u02BC' or '`'))
            .Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')
            .ToArray();
        var words = new string(kept)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !Connectors.Contains(w));
        return string.Join(' ', words);
    }
}
