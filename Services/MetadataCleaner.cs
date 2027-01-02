using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AppleMusicCompanion.Services;

public static partial class MetadataCleaner
{
    private static readonly HashSet<string> CommaProtectedArtists = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tyler, The Creator",
        "Black Country, New Road",
        "Earth, Wind & Fire",
        "Crosby, Stills, Nash & Young",
        "Crosby, Stills & Nash",
        "Blood, Sweat & Tears",
        "Peter, Bjorn and John",
        "Emerson, Lake & Palmer",
        "Peter, Paul and Mary",
        "Me First and the Gimme Gimmes"
    };

    private static readonly HashSet<string> SlashProtectedArtists = new(StringComparer.OrdinalIgnoreCase)
    {
        "AC/DC",
        "K/DA",
        "D/R/U/G/S",
        "A/T/O/S"
    };

    [GeneratedRegex(@"\s*[\(\[]\s*(?:explicit|clean|显式|净版)\s*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExplicitCleanBracketRegex();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:super\s+|special\s+|limited\s+|target\s+|apple\s+music\s+|japan\s+|international\s+|platinum\s+|complete\s+|deluxe\s+)?(?:deluxe|expanded|extended|collector'?s|anniversary|remaster(?:ed)?|reissue|bonus\s+track(?:s)?|explicit|clean|standard|complete|tour|platinum|digital|spatial\s+audio|dolby\s+atmos|from\s+the\s+vault|a\s+message\s+from[^\)\]]*|spilled|\+\s*videos?|bonus\s+videos?|mono|stereo|live|acoustic|soundtrack|edition|version)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EditionBracketRegex();

    [GeneratedRegex(@"taylor['’`]?s\s+version|\bre-?recorded\b|\bre-?recording\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ReRecordingRegex();

    /// <summary>
    /// True when a title denotes an artist re-recording (e.g. "Style (Taylor's Version)").
    /// Re-recordings are distinct releases with their own chart runs and must never share data with the original.
    /// </summary>
    public static bool IsReRecording(string? title)
    {
        return !string.IsNullOrWhiteSpace(title) && ReRecordingRegex().IsMatch(title);
    }

    [GeneratedRegex(@"\s*[-–—]\s*(?:Single|EP|Deluxe(?:\s+Edition)?|Expanded(?:\s+Edition)?|Remastered(?:\s+\d{4})?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TrailingReleaseTagRegex();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+[^\)\]]+[\)\]]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FeaturedBracketRegex();

    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FeaturedTrailingRegex();

    [GeneratedRegex(@"[^\p{L}\p{Nd}\s]", RegexOptions.Compiled)]
    private static partial Regex NonAlphaNumRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    public static (string Artist, string Album) SplitCompositeArtistAlbum(string rawArtist, string rawAlbum)
    {
        var artist = (rawArtist ?? string.Empty).Trim();
        var album = (rawAlbum ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(album))
        {
            var separators = new[] { " — ", " – ", " - " };
            foreach (var sep in separators)
            {
                var idx = artist.IndexOf(sep, StringComparison.Ordinal);
                if (idx > 0 && idx + sep.Length < artist.Length)
                {
                    album = artist[(idx + sep.Length)..].Trim();
                    artist = artist[..idx].Trim();
                    break;
                }
            }
        }

        return (artist, album);
    }

    private static readonly (Regex Pattern, string Replacement)[] ProfanityRules =
    [
        // Motherfuck* variants (must come before fuck* variants)
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:motherf\*{5}g|m\*{4}rf\*{5}g|m\*{11}g)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfucking"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:motherf\*{3}in|m\*{4}rf\*{3}in)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfuckin"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:motherf\*{4}r|m\*{10}r)s(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfuckers"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:motherf\*{4}r|m\*{10}r)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfucker"),
        (new Regex(@"(?<![\p{L}\p{Nd}])motherf\*{3}as(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfuckas"),
        (new Regex(@"(?<![\p{L}\p{Nd}])motherf\*{3}a(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "motherfucka"),

        // Fuck* variants
        (new Regex(@"(?<![\p{L}\p{Nd}])f\*+(?:ck|c)?(?:ing|ng|g)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fucking"),
        (new Regex(@"(?<![\p{L}\p{Nd}])f(?:\*{4}n|\*{3}in|\*{2}kin|\*ckin)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fuckin"),
        (new Regex(@"(?<![\p{L}\p{Nd}])f(?:\*{4}r|\*{3}er|\*cker)s(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fuckers"),
        (new Regex(@"(?<![\p{L}\p{Nd}])f(?:\*{4}r|\*{3}er|\*cker)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fucker"),
        (new Regex(@"(?<![\p{L}\p{Nd}])f(?:\*{4}d|\*{3}ed|\*cked)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fucked"),
        (new Regex(@"(?<![\p{L}\p{Nd}])f(?:\*{1,2}c?k|\*{3})(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "fuck"),

        // Shit* variants
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:s\*{4}y|s\*{2}tty|sh\*tty)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "shitty"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:s\*{2}t|sh\*t)s(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "shits"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:s\*{2}t|sh\*t|s\*{3})(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "shit"),

        // Bastard* variants (check longer wildcard counts before Bitch*)
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:b\*{6}s|b\*{5}ds|b\*stards)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "bastards"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:b\*{5}d|b\*stard)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "bastard"),

        // Bitch* variants
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:b\*{5}s|b\*{2}ches|b\*tches)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "bitches"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:b\*{3}h|b\*{2}ch|b\*tch|b\*{4})(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "bitch"),

        // N-word variants
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:n\*{4}z|n\*{3}az|n\*ggaz)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "niggaz"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:n\*{4}s|n\*{3}as|n\*ggas)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "niggas"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:n\*{3}a|n\*{2}ga|n\*gga|n\*{4})(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nigga"),

        // Other common storefront-censored words
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:p\*{3}y|p\*{2}sy|p\*ssy)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "pussy"),
        (new Regex(@"(?<![\p{L}\p{Nd}])c(?:\*{2}t|\*nt)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "cunt"),
        (new Regex(@"(?<![\p{L}\p{Nd}])c(?:\*{2}k|\*ck)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "cock"),
        (new Regex(@"(?<![\p{L}\p{Nd}])d(?:\*{2}k|\*ck)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "dick"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:a\*{6}s|a\*{2}holes)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "assholes"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:a\*{5}e|a\*{2}hole)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "asshole"),
        (new Regex(@"(?<![\p{L}\p{Nd}])a\*{2}(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ass"),
        (new Regex(@"(?<![\p{L}\p{Nd}])(?:w\*{3}e|w\*{2}re|wh\*re)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "whore"),
        (new Regex(@"(?<![\p{L}\p{Nd}])h(?:\*{2}s|\*es)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "hoes"),
        (new Regex(@"(?<![\p{L}\p{Nd}])d(?:\*{2}n|\*mn)(?![\p{L}\p{Nd}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "damn")
    ];

    private static string ApplyCaseTemplate(string original, string lowerReplacement)
    {
        int letterCount = 0;
        bool allUpper = true;
        foreach (var ch in original)
        {
            if (char.IsLetter(ch))
            {
                letterCount++;
                if (!char.IsUpper(ch)) allUpper = false;
            }
        }

        if (letterCount >= 2 && allUpper)
        {
            return lowerReplacement.ToUpperInvariant();
        }
        if (original.Length > 0 && char.IsUpper(original[0]))
        {
            return char.ToUpperInvariant(lowerReplacement[0]) + lowerReplacement[1..];
        }
        return lowerReplacement;
    }

    public static string UncensorProfanity(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || !input.Contains('*'))
        {
            return input ?? string.Empty;
        }

        var result = input;
        foreach (var (pattern, replacement) in ProfanityRules)
        {
            if (!result.Contains('*')) break;
            result = pattern.Replace(result, m => ApplyCaseTemplate(m.Value, replacement));
        }

        return result;
    }

    public static string CleanAlbumTitle(string? rawAlbum)
    {
        if (string.IsNullOrWhiteSpace(rawAlbum))
        {
            return string.Empty;
        }

        var cleaned = UncensorProfanity(rawAlbum.Trim());
        for (int i = 0; i < 4; i++)
        {
            var next = EditionBracketRegex().Replace(cleaned, string.Empty).Trim();
            next = TrailingReleaseTagRegex().Replace(next, string.Empty).Trim();
            // Strip empty leftover brackets
            next = Regex.Replace(next, @"\s*[\(\[]\s*[\)\]]", string.Empty).Trim();
            if (next == cleaned) break;
            cleaned = next;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? rawAlbum.Trim() : cleaned;
    }

    public static string StripExplicitCleanTag(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        var cleaned = ExplicitCleanBracketRegex().Replace(rawTitle.Trim(), string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? rawTitle.Trim() : cleaned;
    }

    public static string CleanTrackTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        var cleaned = StripExplicitCleanTag(rawTitle);
        cleaned = FeaturedBracketRegex().Replace(cleaned, string.Empty).Trim();
        cleaned = FeaturedTrailingRegex().Replace(cleaned, string.Empty).Trim();
        cleaned = StripExplicitCleanTag(cleaned);
        return string.IsNullOrWhiteSpace(cleaned) ? rawTitle.Trim() : cleaned;
    }

    public static string ExtractPrimaryArtist(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist))
        {
            return string.Empty;
        }

        var artist = rawArtist.Trim();
        artist = FeaturedBracketRegex().Replace(artist, string.Empty).Trim();
        artist = FeaturedTrailingRegex().Replace(artist, string.Empty).Trim();

        // Protect artist/band names that inherently contain slashes (e.g., "AC/DC", "K/DA")
        foreach (var protectedSlash in SlashProtectedArtists)
        {
            if (artist.Equals(protectedSlash, StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedSlash + " /", StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedSlash + ",", StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedSlash + " &", StringComparison.OrdinalIgnoreCase))
            {
                return protectedSlash;
            }
        }

        // QQ Music / NetEase commonly join collaborating artists with "/" or " / "
        if (artist.Contains('/'))
        {
            var slashParts = artist.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (slashParts.Length >= 2 && slashParts[0].Length >= 2)
            {
                artist = slashParts[0];
            }
        }

        // Protect artist/band names that inherently contain commas (e.g., "Tyler, The Creator", "Black Country, New Road")
        foreach (var protectedName in CommaProtectedArtists)
        {
            if (artist.Equals(protectedName, StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedName + ",", StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedName + "、", StringComparison.OrdinalIgnoreCase)
                || artist.StartsWith(protectedName + " &", StringComparison.OrdinalIgnoreCase))
            {
                return protectedName;
            }
        }

        if (artist.Contains(", "))
        {
            // Only split if the segment after comma does not start with "The " or "New " (typical band names)
            var parts = artist.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && !parts[1].StartsWith("The ", StringComparison.OrdinalIgnoreCase)
                && !parts[1].StartsWith("New ", StringComparison.OrdinalIgnoreCase))
            {
                artist = parts[0].Trim();
            }
        }

        // Chinese enumeration comma "、" used by KuGou / KuWo / SodaMusic / NetEase for collaborating artists
        if (artist.Contains('、'))
        {
            var enumParts = artist.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (enumParts.Length >= 2 && enumParts[0].Length >= 2)
            {
                artist = enumParts[0];
            }
        }

        return artist;
    }

    public static string StripWikipediaDisambiguation(string? wikiTitle)
    {
        if (string.IsNullOrWhiteSpace(wikiTitle)) return string.Empty;
        return Regex.Replace(wikiTitle, @"\s*\([^)]*album[^)]*\)\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
    }

    public static string NormalizeForMatch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var formD = UncensorProfanity(input).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        var asciiLike = sb.ToString()
            .Normalize(NormalizationForm.FormC)
            .ToLowerInvariant()
            .Replace("•", "")
            .Replace("·", "")
            .Replace("∙", "")
            .Replace("&", " and ")
            .Replace("’", "'")
            .Replace("‘", "'");

        asciiLike = NonAlphaNumRegex().Replace(asciiLike, " ");
        asciiLike = MultiSpaceRegex().Replace(asciiLike, " ").Trim();

        if (asciiLike.StartsWith("the ", StringComparison.Ordinal) && asciiLike.Length > 4)
        {
            asciiLike = asciiLike[4..];
        }

        return asciiLike;
    }

    public static string BuildTrackKey(string artist, string title)
    {
        return $"{NormalizeForMatch(ExtractPrimaryArtist(artist))}::{NormalizeForMatch(CleanTrackTitle(title))}";
    }

    public static string BuildAlbumKey(string artist, string album)
    {
        var cleanAlbum = CleanAlbumTitle(album);
        return $"{NormalizeForMatch(ExtractPrimaryArtist(artist))}::{NormalizeForMatch(cleanAlbum)}";
    }

    public static string BuildArtistKey(string artist)
    {
        return NormalizeForMatch(ExtractPrimaryArtist(artist));
    }
}
