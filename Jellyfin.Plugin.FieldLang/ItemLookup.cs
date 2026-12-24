using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>The title a display-title rule chose, or the reason why there is none.</summary>
/// <param name="Title">The title, or null.</param>
/// <param name="Source">Where it comes from, or why the current title is kept.</param>
/// <param name="Status">How the lookup ended.</param>
internal readonly record struct TitleCandidate(string? Title, string Source, TmdbLookupStatus Status = TmdbLookupStatus.NoData);

/// <summary>Finds the TMDb data that belongs to a Jellyfin item.</summary>
internal sealed class ItemLookup
{
    // The display orders for which Jellyfin's own TMDb provider numbers episodes by an episode group.
    private static readonly HashSet<string> _groupedOrders = new(StringComparer.Ordinal)
    {
        "originalAirDate", "absolute", "dvd", "digital", "storyArc", "production", "tv",
    };

    private readonly TmdbLocalizedClient _tmdb;

    /// <summary>Initializes a new instance of the <see cref="ItemLookup"/> class.</summary>
    /// <param name="tmdb">TMDb reader.</param>
    public ItemLookup(TmdbLocalizedClient tmdb) => _tmdb = tmdb;

    /// <summary>
    /// Gets what a lookup depends on. Season and episode responses belong to a parent series and
    /// numbering, not to their own id.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The identity.</returns>
    public static (string? TmdbId, int? Season, int? Episode) Identity(BaseItem item) => item switch
    {
        Season season => (season.Series?.GetProviderId(MetadataProvider.Tmdb), season.IndexNumber, null),
        Episode episode => (episode.Series?.GetProviderId(MetadataProvider.Tmdb), episode.ParentIndexNumber, episode.IndexNumber),
        _ => (item.GetProviderId(MetadataProvider.Tmdb), null, null),
    };

    /// <summary>
    /// Whether the numbers of a season or episode do not identify one TMDb entry. TMDb's season
    /// endpoint uses the aired order, and a file with several episodes has no single description.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>True when a lookup by number would return the text of something else.</returns>
    public static bool HasOtherNumbering(BaseItem item) => item switch
    {
        Season season => IsGrouped(season.Series),
        Episode episode => IsGrouped(episode.Series) || episode.IndexNumberEnd > episode.IndexNumber,
        _ => false,
    };

    /// <summary>Looks up the localized fields of an item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="language">The language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The lookup. Items that cannot be identified have no data.</returns>
    public Task<TmdbLookup<LocalizedFields>> FetchAsync(BaseItem item, string language, CancellationToken cancellationToken)
    {
        var none = Task.FromResult(new TmdbLookup<LocalizedFields>(TmdbLookupStatus.NoData, null));
        var (id, season, episode) = Identity(item);
        if (string.IsNullOrEmpty(id) || HasOtherNumbering(item))
        {
            return none;
        }

        return item switch
        {
            // Seasons and episodes need the parent's id plus their own numbering -- a loose episode
            // without them cannot be looked up.
            Season => season is { } number ? _tmdb.LookupSeasonAsync(id, number, language, cancellationToken) : none,
            Episode => season is { } parent && episode is { } number
                ? _tmdb.LookupEpisodeAsync(id, parent, number, language, cancellationToken) : none,
            _ => _tmdb.LookupTitleAsync(id, item is Series, language, cancellationToken),
        };
    }

    /// <summary>Finds the title a display-title rule asks for.</summary>
    /// <param name="item">The movie or series.</param>
    /// <param name="itemType">Its catalog type.</param>
    /// <param name="rule">The rule.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The title or a reason.</returns>
    public async Task<TitleCandidate> GetDisplayTitleAsync(BaseItem item, string itemType, FieldLanguageRule rule, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (itemType is not (FieldCatalog.Movie or FieldCatalog.Series))
        {
            return new(null, "original titles are not supported for this item type");
        }

        var source = string.Empty;
        if (rule.UseLanguageRules)
        {
            var (decided, language) = await ApplyLanguageRulesAsync(item, rule, cancellationToken).ConfigureAwait(false);
            if (decided is { } candidate)
            {
                return candidate;
            }

            source = $"; original language {language}: use original title";
        }

        // Jellyfin's provider may already have captured this. It is preferable because it is
        // exactly the server's own metadata and does not require a network request.
        if (OriginalTitlePolicy.IsValidTitle(item.OriginalTitle))
        {
            return new(item.OriginalTitle, "Jellyfin OriginalTitle" + source, TmdbLookupStatus.Found);
        }

        var id = item.GetProviderId(MetadataProvider.Tmdb);
        if (string.IsNullOrWhiteSpace(id))
        {
            return new(null, "no TMDb provider id");
        }

        var originalBefore = item.OriginalTitle;
        var isSeries = itemType == FieldCatalog.Series;
        var lookup = await _tmdb.LookupOriginalTitleAsync(id, isSeries, cancellationToken).ConfigureAwait(false);
        if (id != item.GetProviderId(MetadataProvider.Tmdb) || originalBefore != item.OriginalTitle)
        {
            return new(null, "original-title metadata changed during lookup; run another dry-run");
        }

        return OriginalTitlePolicy.IsValidTitle(lookup.Value)
            ? new(lookup.Value, (isSeries ? "TMDb original_name" : "TMDb original_title") + source, lookup.Status)
            : new(null, FailureReason(lookup.Status) ?? "no valid original title", lookup.Status);
    }

    /// <summary>Evaluates the source-language conditions. No decision means "use the original title".</summary>
    private async Task<(TitleCandidate? Decided, string Language)> ApplyLanguageRulesAsync(BaseItem item, FieldLanguageRule rule, CancellationToken cancellationToken)
    {
        var identity = Identity(item);
        var originalBefore = item.OriginalTitle;
        var fields = await FetchAsync(item, "en", cancellationToken).ConfigureAwait(false);
        if (Identity(item) != identity || item.OriginalTitle != originalBefore)
        {
            return (new(null, "source metadata changed during language lookup; run another dry-run"), string.Empty);
        }

        var language = OriginalTitlePolicy.NormalizeLanguage(fields.Value?.OriginalLanguage);
        var decision = OriginalTitlePolicy.GetDisplayTitleDecision(rule, language);
        if (decision.Action == DisplayTitleAction.Original)
        {
            return (null, language);
        }

        if (decision.Action == DisplayTitleAction.Keep)
        {
            var reason = language.Length > 0
                ? $"original language {language}: keep current title"
                : FailureReason(fields.Status) ?? "original language unavailable; keeping current title";
            return (new(null, reason, fields.Status), language);
        }

        // A known original language means that the item has a TMDb id.
        var translated = await _tmdb.LookupTranslatedTitleAsync(
            identity.TmdbId!, item is Series, decision.Language, cancellationToken).ConfigureAwait(false);
        if (Identity(item) != identity || item.OriginalTitle != originalBefore)
        {
            return (new(null, "source metadata changed during translated-title lookup; run another dry-run"), language);
        }

        var result = translated.Value is { } title
            ? new TitleCandidate(title, $"original language {language}: use {decision.Language} title (TMDb translation)", translated.Status)
            : new TitleCandidate(
                null,
                FailureReason(translated.Status) ?? $"original language {language}: {decision.Language} title unavailable; keeping current title",
                translated.Status);
        return (result, language);
    }

    private static string? FailureReason(TmdbLookupStatus status) => status switch
    {
        TmdbLookupStatus.Failed => "TMDb lookup failed; run another dry-run",
        TmdbLookupStatus.MissingApiKey => "no TMDb API key is configured",
        _ => null,
    };

    private static bool IsGrouped(Series? series) => series?.DisplayOrder is { } order && _groupedOrders.Contains(order);
}
