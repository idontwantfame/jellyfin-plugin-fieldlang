using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.FieldLang.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>A rule that applies to an item, and the library it belongs to.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Library">The library.</param>
internal sealed record ResolvedRule(FieldLanguageRule Rule, LibraryRuleSet Library)
{
    /// <summary>Gets a value indicating whether this is a display-title rule, which needs an approval.</summary>
    public bool IsDisplayTitle => IsDisplayTitleRule(Rule);

    /// <summary>Whether a rule is a display-title rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>True for display-title rules.</returns>
    public static bool IsDisplayTitleRule(FieldLanguageRule rule) => string.Equals(rule.Field, "OriginalTitle", StringComparison.Ordinal);

    /// <summary>Gets the identity under which this exact rule is approved.</summary>
    /// <param name="itemType">The item type.</param>
    /// <returns>The approval scope.</returns>
    public string ApprovalScope(string itemType) => Plugin.OriginalTitleScope(Library.LibraryId, itemType, Rule);
}

/// <summary>The rules for one item.</summary>
/// <param name="Rules">At most one rule for each field.</param>
/// <param name="IsInLibrary">Whether Jellyfin knows a library for the item.</param>
/// <param name="HasSeveralLibraries">Whether more than one library has rules for the item.</param>
internal sealed record ItemRules(IReadOnlyList<ResolvedRule> Rules, bool IsInLibrary, bool HasSeveralLibraries);

/// <summary>Decides which rules concern which items.</summary>
internal sealed class RuleResolver
{
    private static readonly Dictionary<string, BaseItemKind> _kinds = new(StringComparer.Ordinal)
    {
        [FieldCatalog.Movie] = BaseItemKind.Movie,
        [FieldCatalog.Series] = BaseItemKind.Series,
        [FieldCatalog.Season] = BaseItemKind.Season,
        [FieldCatalog.Episode] = BaseItemKind.Episode,
    };

    private readonly ILibraryManager _libraryManager;

    /// <summary>Initializes a new instance of the <see cref="RuleResolver"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    public RuleResolver(ILibraryManager libraryManager) => _libraryManager = libraryManager;

    /// <summary>Gets the item kinds that rules can change, for each configured library.</summary>
    /// <param name="config">The configuration.</param>
    /// <param name="include">Selects the rules that count.</param>
    /// <returns>A snapshot that stays valid while the configuration changes.</returns>
    public static IReadOnlyList<(string LibraryId, BaseItemKind[] Kinds)> GetScope(PluginConfiguration config, Func<FieldLanguageRule, bool> include) =>
        config.Libraries
            .Select(l => (l.LibraryId, Kinds: l.Rules
                .Where(r => (ResolvedRule.IsDisplayTitleRule(r) || !string.IsNullOrWhiteSpace(r.Language)) && include(r))
                .Where(r => _kinds.ContainsKey(r.ItemType))
                .Select(r => _kinds[r.ItemType])
                .Distinct()
                .ToArray()))
            .Where(l => l.Kinds.Length > 0)
            .ToList();

    /// <summary>Gets the rules for an item.</summary>
    /// <remarks>
    /// An item can be in several libraries. The first configured library with a rule for a field
    /// decides it; applying all of them would rewrite the item in every run. The Title and the
    /// display-title rule write the same field, so only one of them applies.
    /// </remarks>
    /// <param name="item">The item.</param>
    /// <param name="itemType">Its catalog type.</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The rules.</returns>
    public ItemRules Resolve(BaseItem item, string itemType, PluginConfiguration config)
    {
        // Match by library id, so renaming a library in Jellyfin does not orphan its rules.
        var libraryIds = _libraryManager.GetCollectionFolders(item)
            .Select(f => f.Id.ToString("N", CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = config.Libraries
            .Where(l => libraryIds.Contains(l.LibraryId.Replace("-", string.Empty, StringComparison.Ordinal)))
            .SelectMany(l => OriginalTitlePolicy.EffectiveRules(l.Rules, itemType).Select(r => new ResolvedRule(r, l)))
            .ToList();
        var rules = candidates
            .DistinctBy(r => r.IsDisplayTitle ? "Name" : r.Rule.Field, StringComparer.Ordinal)
            .ToList();
        return new ItemRules(rules, libraryIds.Count > 0, candidates.Select(r => r.Library).Distinct().Count() > 1);
    }

    /// <summary>
    /// Gets the ids of the items in the given libraries. Ids instead of items, because Jellyfin
    /// returns copies here that would be outdated when a long run reaches them.
    /// </summary>
    /// <param name="scope">The libraries and item kinds.</param>
    /// <returns>Each id once.</returns>
    public IReadOnlyList<Guid> FindItems(IEnumerable<(string LibraryId, BaseItemKind[] Kinds)> scope)
    {
        var ids = new List<Guid>();
        foreach (var (libraryId, kinds) in scope)
        {
            if (!Guid.TryParse(libraryId, out var id) || _libraryManager.GetItemById(id) is not { } library)
            {
                // The library was deleted; its rules stay in the settings but concern nothing.
                continue;
            }

            var query = new InternalItemsQuery { IncludeItemTypes = kinds, IsVirtualItem = false, Recursive = true };
            if (library is CollectionFolder { PhysicalFolderIds.Length: > 0 } folder)
            {
                query.TopParentIds = folder.PhysicalFolderIds;
            }

            ids.AddRange(_libraryManager.GetItemIds(query));
        }

        return ids.Distinct().ToList();
    }
}
