using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>
/// Recognizes the generic season and episode names TMDb returns when nobody has translated the real
/// one, such as "Episode 5", "5. Bölüm" or "第5話".
/// </summary>
internal static partial class PlaceholderTitle
{
    /// <summary>
    /// Whether a name consists of the item's own number and nothing but a word for season or episode.
    /// </summary>
    /// <remarks>
    /// This looks at the shape instead of a word list, so it works for every language. The rare real
    /// title of the same shape ("Apollo 13" as episode 13) is also treated as generic; the only effect
    /// is that it does not replace the current name.
    /// </remarks>
    /// <param name="name">The name.</param>
    /// <param name="number">The season or episode number.</param>
    /// <returns>True for a generic name.</returns>
    public static bool IsGeneric(string? name, int? number)
    {
        if (string.IsNullOrWhiteSpace(name) || number is null)
        {
            return false;
        }

        var numbers = Numbers().Matches(name);
        if (numbers.Count != 1
            || !int.TryParse(numbers[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value != number)
        {
            return false;
        }

        var words = Words().Matches(name);
        // Chinese and Japanese put one character on each side of the number.
        return words.Count <= 1 || (words.Count == 2 && words.All(word => word.Length == 1));
    }

    [GeneratedRegex("[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\p{L}[\p{L}\p{M}]*", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
}
