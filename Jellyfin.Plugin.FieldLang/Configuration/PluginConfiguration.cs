using System.Text.Json.Serialization;
using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.FieldLang.Configuration;

/// <summary>
/// One field pinned to one language, within a library.
/// </summary>
public class FieldLanguageRule
{
    /// <summary>Gets or sets the item type (see <see cref="FieldCatalog"/>).</summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>Gets or sets the field name (see <see cref="FieldCatalog"/>).</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the language, ISO 639-1 and optionally region-qualified ("pt-BR").
    /// Empty leaves the field alone. The OriginalTitle field does not use a language; its enabled
    /// rule is represented by that field name with an empty language.
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this field is pinned against provider writes.
    /// Ignored for fields Jellyfin cannot lock, such as Tagline.
    /// </summary>
    /// <remarks>
    /// Defaults to true, which is also what configs written before this field existed deserialize
    /// to, since XmlSerializer leaves an absent element at its initialized value.
    /// </remarks>
    public bool Lock { get; set; } = true;

    /// <summary>Gets or sets whether original-title changes are conditional on source language.</summary>
    public bool UseLanguageRules { get; set; }

    /// <summary>Gets or sets the action for known original languages without an explicit rule.</summary>
    public bool DefaultUpdateDisplayTitle { get; set; }

    /// <summary>Gets or sets a target title language for unlisted known source languages.</summary>
    public string DefaultTitleLanguage { get; set; } = string.Empty;

    /// <summary>Gets or sets original-language decisions for the display title.</summary>
    public List<OriginalLanguageRule> LanguageRules { get; set; } = new();
}

/// <summary>An original-language condition for an original-title field rule.</summary>
public class OriginalLanguageRule
{
    /// <summary>Gets or sets the ISO 639-1 source language, such as pl or ja.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets whether matching items should use their original display title.</summary>
    public bool UpdateDisplayTitle { get; set; }

    /// <summary>Gets or sets a target title language, such as en, pl or pt-BR. Empty keeps the current title.</summary>
    public string TitleLanguage { get; set; } = string.Empty;
}

/// <summary>
/// The title that Field Language replaced for one item, retained for safe rollback and to detect
/// a title subsequently changed by a person.
/// </summary>
public class OriginalTitleBackup
{
    /// <summary>Gets or sets the Jellyfin item id.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the display title before Field Language first changed it.</summary>
    public string OriginalName { get; set; } = string.Empty;

    /// <summary>Gets or sets the explicitly configured sort title before the change, if any.</summary>
    public string? OriginalForcedSortName { get; set; }

    /// <summary>Gets or sets the title most recently written by Field Language.</summary>
    public string LastAppliedName { get; set; } = string.Empty;

    /// <summary>Gets or sets whether a later non-plugin edit was detected.</summary>
    public bool ManualOverrideDetected { get; set; }

    /// <summary>
    /// Gets or sets whether the backup was committed before its matching Jellyfin write finished.
    /// This makes an interrupted task recoverable instead of losing the prior title.
    /// </summary>
    public bool PendingWrite { get; set; }

    /// <summary>Gets or sets the title immediately before a pending write.</summary>
    public string? PendingPreviousName { get; set; }

    /// <summary>Gets or sets whether the title was not locked before a pending write.</summary>
    public bool PendingAddsLock { get; set; }

    /// <summary>Gets or sets whether Field Language added the title lock.</summary>
    public bool AddedNameLock { get; set; }

    /// <summary>Gets or sets whether lock ownership was recorded by the safe implementation.</summary>
    public bool LockOwnershipRecorded { get; set; }

    /// <summary>Gets or sets the provider identity used when the backup was created.</summary>
    public string? TmdbId { get; set; }

    /// <summary>Gets or sets whether a journaled rollback needs to finish after interruption.</summary>
    public bool PendingRollback { get; set; }

    /// <summary>Gets or sets when the item was first missing from the library, if it is.</summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>Keeps the element out of the file unless it has a value.</summary>
    /// <returns>True when there is something to store.</returns>
    public bool ShouldSerializeMissingSince() => MissingSince.HasValue;
}

/// <summary>
/// The field locks this plugin set on one item. Jellyfin does not store who locked a field.
/// </summary>
public class ItemFieldLocks
{
    /// <summary>Gets or sets the Jellyfin item id.</summary>
    [XmlAttribute]
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets each locked field with a fingerprint of the value that was locked.</summary>
    [XmlAttribute]
    public string[] Fields { get; set; } = Array.Empty<string>();

    /// <summary>Gets or sets when the item was first missing from the library, if it is.</summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>Keeps the element out of the file unless it has a value.</summary>
    /// <returns>True when there is something to store.</returns>
    public bool ShouldSerializeMissingSince() => MissingSince.HasValue;
}

/// <summary>
/// Everything the plugin remembers about one item. It is written to its own file while a run is in
/// progress; missing parts mean that the plugin no longer manages them.
/// </summary>
public class PendingItemState
{
    /// <summary>Gets or sets the Jellyfin item id.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the title journal entry.</summary>
    public OriginalTitleBackup? Title { get; set; }

    /// <summary>Gets or sets the locks this plugin set.</summary>
    public ItemFieldLocks? Locks { get; set; }
}

/// <summary>An individually reviewed title, approved through a dry-run.</summary>
public class OriginalTitleApproval
{
    /// <summary>Gets or sets the item id.</summary>
    public string ItemId { get; set; } = string.Empty;
    /// <summary>Gets or sets the reviewed display title.</summary>
    public string CurrentTitle { get; set; } = string.Empty;
    /// <summary>Gets or sets the reviewed original title.</summary>
    public string ProposedTitle { get; set; } = string.Empty;
    /// <summary>Gets or sets the library/type rules under which this sample was approved.</summary>
    public List<string> RuleScopes { get; set; } = new();
}

/// <summary>
/// The rules that apply to one library.
/// </summary>
public class LibraryRuleSet
{
    /// <summary>Gets or sets the virtual folder id these rules apply to.</summary>
    public string LibraryId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library name, for display only. Matching is by id, so renaming a library
    /// does not break its rules.
    /// </summary>
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>Gets or sets the per-field rules for this library.</summary>
    public List<FieldLanguageRule> Rules { get; set; } = new();
}

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the TMDb API key (v3). Required -- the server's built-in key is compiled into
    /// the core assembly and is not reachable from a plugin.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the per-library rule sets.</summary>
    public List<LibraryRuleSet> Libraries { get; set; } = new();

    /// <summary>
    /// Gets or sets original-title backups. These are plugin metadata only: no media files or
    /// Jellyfin provider data are changed by keeping this journal.
    /// </summary>
    public List<OriginalTitleBackup> OriginalTitleBackups { get; set; } = new();

    /// <summary>Gets or sets individually reviewed original-title approvals.</summary>
    public List<OriginalTitleApproval> OriginalTitleApprovals { get; set; } = new();

    /// <summary>Gets or sets reviewed library/type scopes, including future imports.</summary>
    public List<string> OriginalTitleApprovedScopes { get; set; } = new();

    /// <summary>
    /// Gets or sets the field locks this plugin set. Server-owned, so the settings page neither
    /// receives nor returns them.
    /// </summary>
    [JsonIgnore]
    public List<ItemFieldLocks> FieldLocks { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="FieldLocks"/> is complete. It is false after
    /// an update from a version that did not record locks, until one full run has finished.
    /// </summary>
    [JsonIgnore]
    public bool FieldLockOwnershipTracked { get; set; }

    /// <summary>
    /// Gets or sets the items that this first run could not check, because they or their lookup
    /// failed. Only their locks may still come from the earlier version.
    /// </summary>
    [JsonIgnore]
    public List<string> UncheckedLockItems { get; set; } = new();
}
