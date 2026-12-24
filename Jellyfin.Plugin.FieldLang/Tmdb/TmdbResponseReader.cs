using System.Text.Json;

namespace Jellyfin.Plugin.FieldLang.Tmdb;

/// <summary>The localized values of a season and of the episodes in it.</summary>
/// <param name="Fields">The season's own values.</param>
/// <param name="Episodes">The episode values by episode number.</param>
internal sealed record SeasonFields(LocalizedFields Fields, IReadOnlyDictionary<int, LocalizedFields> Episodes);

/// <summary>Reads the parts of TMDb v3 responses this plugin uses.</summary>
internal static class TmdbResponseReader
{
    /// <summary>Reads a movie or series.</summary>
    /// <param name="root">The response, with translations when TMDb supplied them.</param>
    /// <param name="series">Whether this is a series.</param>
    /// <param name="language">The requested language.</param>
    /// <returns>The localized values.</returns>
    public static LocalizedFields ReadTitle(JsonElement root, bool series, string language)
    {
        var fields = ReadFields(root);
        fields.Name = LocalizedName(root, fields, series, language);
        return fields;
    }

    /// <summary>Reads a season with its episodes.</summary>
    /// <param name="root">The response.</param>
    /// <returns>The localized values.</returns>
    public static SeasonFields ReadSeason(JsonElement root)
    {
        var episodes = new Dictionary<int, LocalizedFields>();
        if (root.TryGetProperty("episodes", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var episode in list.EnumerateArray())
            {
                if (episode.TryGetProperty("episode_number", out var number) && number.TryGetInt32(out var value))
                {
                    episodes[value] = ReadFields(episode);
                }
            }
        }

        return new SeasonFields(ReadFields(root), episodes);
    }

    /// <summary>Gets the usable titles in one language, the preferred region first.</summary>
    /// <param name="root">A response of the translations endpoint.</param>
    /// <param name="series">Whether this is a series.</param>
    /// <param name="target">The normalized language and optional region.</param>
    /// <returns>The titles.</returns>
    public static IEnumerable<string> ReadTranslatedTitles(JsonElement root, bool series, string[] target)
    {
        if (!root.TryGetProperty("translations", out var translations) || translations.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var region = target.Length == 2 ? target[1].ToUpperInvariant()
            : target[0] == "en" ? "GB" : target[0].ToUpperInvariant();
        return translations.EnumerateArray()
            .Where(t => ReadString(t, "iso_639_1") == target[0])
            .OrderBy(t => ReadString(t, "iso_3166_1") == region ? 0
                : target[0] == "en" && ReadString(t, "iso_3166_1") == "US" ? 1 : 2)
            .ThenBy(t => ReadString(t, "iso_3166_1"), StringComparer.Ordinal)
            .Select(t => t.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                ? ReadString(data, series ? "name" : "title") : null)
            .Where(OriginalTitlePolicy.IsValidTitle)
            .Select(title => title!);
    }

    /// <summary>Reads a text property. Blank text counts as missing.</summary>
    /// <param name="element">The object.</param>
    /// <param name="property">The property.</param>
    /// <returns>The text, or null.</returns>
    public static string? ReadString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var s = value.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    /// <summary>
    /// Finds the title that really is in the requested language. TMDb silently answers with the
    /// original title when a translation is missing, so its answer alone is not enough.
    /// </summary>
    private static string? LocalizedName(JsonElement root, LocalizedFields fields, bool series, string language)
    {
        if (!root.TryGetProperty("translations", out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("translations", out _))
        {
            return fields.Name;
        }

        var target = OriginalTitlePolicy.NormalizeLanguage(language).Split('-');
        var titles = ReadTranslatedTitles(container, series, target).ToList();
        if (titles.Contains(fields.Name, StringComparer.Ordinal))
        {
            return fields.Name;
        }

        return titles.FirstOrDefault()
            ?? (OriginalTitlePolicy.NormalizeLanguage(fields.OriginalLanguage) == target[0] ? fields.Name : null);
    }

    private static LocalizedFields ReadFields(JsonElement root)
    {
        var fields = new LocalizedFields
        {
            OriginalLanguage = ReadString(root, "original_language"),
            // Movies use "title", everything else uses "name".
            Name = ReadString(root, "title") ?? ReadString(root, "name"),
            Overview = ReadString(root, "overview"),
            Tagline = ReadString(root, "tagline"),
        };

        if (root.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
        {
            // Jellyfin stores each genre once. A repeated name would look like a change in every run.
            var names = genres.EnumerateArray()
                .Select(g => ReadString(g, "name"))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (names.Length > 0)
            {
                fields.Genres = names;
            }
        }

        return fields;
    }
}
