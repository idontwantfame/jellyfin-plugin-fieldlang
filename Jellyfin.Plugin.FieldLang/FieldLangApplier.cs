using System.Globalization;
using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>
/// Applies the configured per-field languages to a single item.
/// </summary>
public sealed class FieldLangApplier
{
    // Jellyfin can drop an item from its cache while TMDb answers. The second attempt then works on
    // the new object and finds the responses in the cache.
    private const int MaxAttempts = 2;

    private static readonly TimeSpan _previewContinuation = TimeSpan.FromMinutes(30);

    private readonly ILibraryManager _libraryManager;
    private readonly TmdbLocalizedClient _tmdb;
    private readonly ItemLookup _lookup;
    private readonly RuleResolver _rules;
    private readonly ILogger<FieldLangApplier> _logger;
    private DateTime? _unfinishedPreview;

    /// <summary>Initializes a new instance of the <see cref="FieldLangApplier"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="tmdb">TMDb reader.</param>
    /// <param name="logger">Logger.</param>
    public FieldLangApplier(ILibraryManager libraryManager, TmdbLocalizedClient tmdb, ILogger<FieldLangApplier> logger)
    {
        _libraryManager = libraryManager;
        _tmdb = tmdb;
        _lookup = new ItemLookup(tmdb);
        _rules = new RuleResolver(libraryManager);
        _logger = logger;
    }

    /// <summary>Starts a preview with fresh TMDb data.</summary>
    public void ClearCache() => _tmdb.ClearCache();

    /// <summary>Maps a Jellyfin item to a catalog item type.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The item type name, or null when unsupported.</returns>
    public static string? ResolveItemType(BaseItem item) => item switch
    {
        Movie => FieldCatalog.Movie,
        Series => FieldCatalog.Series,
        Season => FieldCatalog.Season,
        Episode => FieldCatalog.Episode,
        _ => null,
    };

    /// <summary>A non-mutating explanation of what the original-title rule would do.</summary>
    public sealed record OriginalTitlePreview(
        string ItemId,
        string ItemType,
        string CurrentTitle,
        string? ProposedTitle,
        string Reason,
        bool WouldChange)
    {
        /// <summary>Gets a value indicating whether title management stopped after a later edit.</summary>
        public bool Suspended { get; init; }

        /// <summary>Gets a value indicating whether TMDb did not answer for this item.</summary>
        public bool LookupFailed { get; init; }
    }

    /// <summary>
    /// Applies every matching rule to one item and saves it if anything actually changed.
    /// </summary>
    /// <param name="item">The item to process.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the item was modified and written back.</returns>
    /// <remarks>
    /// Writing only on a real difference keeps repeat sweeps cheap: a second run over an
    /// already-correct library issues no database writes at all.
    /// </remarks>
    public async Task<bool> ApplyAsync(BaseItem item, CancellationToken cancellationToken)
        => (await ApplySerializedAsync(() => item, false, cancellationToken).ConfigureAwait(false)).Updated;

    /// <summary>Applies only a reviewed original-title rule, leaving all other rules untouched.</summary>
    public async Task<bool> ApplyOriginalTitleOnlyAsync(BaseItem item, CancellationToken cancellationToken)
        => (await ApplySerializedAsync(() => item, true, cancellationToken).ConfigureAwait(false)).Updated;

    /// <summary>Applies the rules to the current state of an item.</summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="originalTitleOnly">Whether to apply only a reviewed display-title rule.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What happened.</returns>
    internal Task<ApplyOutcome> ApplyItemAsync(Guid itemId, bool originalTitleOnly, CancellationToken cancellationToken) =>
        ApplySerializedAsync(() => _libraryManager.GetItemById(itemId), originalTitleOnly, cancellationToken);

    /// <summary>
    /// Prepares the TMDb cache for a preview. A preview that was interrupted shortly before continues
    /// with the responses it already has; otherwise a large library could never be finished.
    /// </summary>
    internal void BeginPreview()
    {
        if (_unfinishedPreview is null || DateTime.UtcNow - _unfinishedPreview > _previewContinuation)
        {
            ClearCache();
        }

        RetryFailedLookups();
        _unfinishedPreview = DateTime.UtcNow;
    }

    /// <summary>Asks TMDb again for everything that failed, because a person repeated the request.</summary>
    internal void RetryFailedLookups() => _tmdb.ForgetFailures();

    /// <summary>Makes the next preview start with fresh TMDb data.</summary>
    internal void CompletePreview() => _unfinishedPreview = null;

    /// <summary>Gets the item id in the format used in the configuration.</summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>The key.</returns>
    internal static string ItemKey(Guid itemId) => itemId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Previews an active original-title rule without writing Jellyfin metadata.</summary>
    public async Task<OriginalTitlePreview?> PreviewOriginalTitleAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin || ResolveItemType(item) is not { } itemType)
        {
            return null;
        }

        var applicable = _rules.Resolve(item, itemType, plugin.Configuration);
        if (applicable.Rules.FirstOrDefault(r => r.IsDisplayTitle) is not { } rule)
        {
            return null;
        }

        var backup = plugin.GetTitleBackup(ItemKey(item.Id));
        OriginalTitlePreview Keep(string reason, bool failed = false) => new(ItemKey(item.Id), itemType, item.Name, null, reason, false)
        {
            Suspended = backup is not null && OriginalTitlePolicy.CanResume(
                item.Name, IsNameLocked(item), item.IsLocked, item.GetProviderId(MetadataProvider.Tmdb), backup),
            LookupFailed = failed,
        };
        if (PreservationReason(plugin, item, backup) is { } preservationReason)
        {
            return Keep(preservationReason);
        }

        var nameBeforeLookup = item.Name;
        var candidate = await _lookup.GetDisplayTitleAsync(item, itemType, rule.Rule, cancellationToken).ConfigureAwait(false);
        // Preview must use the same preservation checks as application after a remote await.
        if (PreservationReason(plugin, item, backup) is { } reasonAfterLookup)
        {
            return Keep(reasonAfterLookup);
        }

        if (item.Name != nameBeforeLookup)
        {
            return Keep("title changed during lookup; run another dry-run");
        }

        if (candidate.Title is null)
        {
            return Keep(candidate.Source, candidate.Status == TmdbLookupStatus.Failed);
        }

        var source = applicable.HasSeveralLibraries ? $"{candidate.Source}; rule of library {rule.Library.LibraryName}" : candidate.Source;
        var isCurrent = string.Equals(item.Name, candidate.Title, StringComparison.Ordinal);
        var explanation = !isCurrent ? source
            : backup is null ? $"already the requested title ({source}); will record ownership and lock title"
            : $"already the requested title ({source})";
        return new(ItemKey(item.Id), itemType, item.Name, candidate.Title, explanation, backup is null || backup.PendingWrite || !isCurrent);
    }

    /// <summary>Gets the approval identity of the display-title rule that applies to an item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="itemType">Its catalog type.</param>
    /// <param name="config">The configuration.</param>
    /// <returns>The scope, or null without such a rule.</returns>
    internal string? GetOriginalTitleScope(BaseItem item, string itemType, PluginConfiguration config) =>
        _rules.Resolve(item, itemType, config).Rules.FirstOrDefault(r => r.IsDisplayTitle)?.ApprovalScope(itemType);

    private async Task<ApplyOutcome> ApplySerializedAsync(Func<BaseItem?> getItem, bool originalTitleOnly, CancellationToken cancellationToken)
    {
        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Plugin.Instance is not { } plugin)
            {
                return ApplyOutcome.Nothing;
            }

            for (var attempt = 1; ; attempt++)
            {
                // Read after waiting: an edit or a rollback may have run in the meantime.
                if (getItem() is not { } item)
                {
                    return new ApplyOutcome { Missing = true };
                }

                var outcome = await ApplyCoreAsync(plugin, item, originalTitleOnly, () => ReferenceEquals(getItem(), item), cancellationToken).ConfigureAwait(false);
                if (!outcome.Replaced || attempt == MaxAttempts)
                {
                    return outcome;
                }
            }
        }
        finally
        {
            Plugin.MutationGate.Release();
        }
    }

    private async Task<ApplyOutcome> ApplyCoreAsync(
        Plugin plugin,
        BaseItem item,
        bool originalTitleOnly,
        Func<bool> isCurrentItem,
        CancellationToken cancellationToken)
    {
        if (ResolveItemType(item) is not { } itemType)
        {
            return ApplyOutcome.Nothing;
        }

        if (item.IsLocked)
        {
            return new ApplyOutcome { ItemLocked = true };
        }

        var recorded = plugin.GetFieldLocks(ItemKey(item.Id));
        var applicable = _rules.Resolve(item, itemType, plugin.Configuration);
        var rules = applicable.Rules.Where(r => r.IsDisplayTitle || !originalTitleOnly).ToList();
        // Locks of removed rules are released, but not while Jellyfin cannot say where the item belongs.
        var releasesLocks = !originalTitleOnly && recorded is not null && applicable.IsInLibrary;
        if (rules.Count == 0 && !releasesLocks)
        {
            return ApplyOutcome.Nothing;
        }

        // Finish remote lookups before modifying the shared BaseItem. A user can lock metadata
        // while a request is in flight; no earlier rule should leave a partial in-memory edit.
        var identity = ItemLookup.Identity(item);
        ApplyOutcome? Superseded() => !isCurrentItem() ? new ApplyOutcome { Replaced = true }
            : item.IsLocked ? new ApplyOutcome { ItemLocked = true }
            : ItemLookup.Identity(item) != identity ? ApplyOutcome.Nothing
            : null;
        var lookups = new List<(FieldLanguageRule Rule, TmdbLookup<LocalizedFields> Lookup)>();
        foreach (var group in rules.Where(r => !r.IsDisplayTitle).GroupBy(r => r.Rule.Language, StringComparer.OrdinalIgnoreCase))
        {
            var lookup = await _lookup.FetchAsync(item, group.Key, cancellationToken).ConfigureAwait(false);
            if (Superseded() is { } stop)
            {
                return stop;
            }

            lookups.AddRange(group.Select(r => (r.Rule, lookup)));
        }

        var title = rules.FirstOrDefault(r => r.IsDisplayTitle) is { } titleRule
            ? await PlanTitleAsync(plugin, item, itemType, titleRule, cancellationToken).ConfigureAwait(false)
            : default;
        if (Superseded() is { } stopAfterTitle)
        {
            return stopAfterTitle;
        }

        // Locks are read after all lookups. Unrelated locks added while awaiting TMDb are preserved
        // rather than overwritten with an outdated list.
        var plan = new FieldPlan(item, recorded, plugin.MayHaveUnrecordedLocks(ItemKey(item.Id)));
        var endsTitleJournal = PlanFields(plugin, item, itemType, lookups, plan);
        var otherNumbering = ItemLookup.HasOtherNumbering(item);
        if (releasesLocks)
        {
            plan.ReleaseUncovered(otherNumbering ? [] : rules
                .Select(r => FieldCatalog.Find(itemType, r.Rule.Field)?.LockField).OfType<MetadataField>());
        }

        var updated = await CommitAsync(plugin, item, plan, title.Change, endsTitleJournal, cancellationToken).ConfigureAwait(false);
        return new ApplyOutcome
        {
            Updated = updated,
            LockedFields = plan.LockedFields,
            FieldsWithoutData = otherNumbering ? 0 : plan.FieldsWithoutData,
            OtherNumbering = otherNumbering,
            LookupFailed = title.Status == TmdbLookupStatus.Failed || lookups.Any(l => l.Lookup.Status == TmdbLookupStatus.Failed),
            MissingApiKey = title.Status == TmdbLookupStatus.MissingApiKey || lookups.Any(l => l.Lookup.Status == TmdbLookupStatus.MissingApiKey),
        };
    }

    /// <summary>Plans the ordinary rules.</summary>
    /// <returns>True when a Title rule replaces the display-title rule that managed the title so far.</returns>
    private static bool PlanFields(
        Plugin plugin,
        BaseItem item,
        string itemType,
        IEnumerable<(FieldLanguageRule Rule, TmdbLookup<LocalizedFields> Lookup)> lookups,
        FieldPlan plan)
    {
        var endsTitleJournal = false;
        foreach (var (rule, lookup) in lookups)
        {
            // Without an answer nothing is known about the field, so its value and lock stay as they are.
            if (lookup.IsInconclusive || FieldCatalog.Find(itemType, rule.Field) is not { } field)
            {
                continue;
            }

            var state = Compare(field, lookup.Value, item);
            var backup = field.LockField == MetadataField.Name ? plugin.GetTitleBackup(ItemKey(item.Id)) : null;
            if (backup is { PendingRollback: true })
            {
                // The interrupted rollback has to finish first; it still needs the title it knows.
                continue;
            }

            if (state != LocalizedValueState.NoData && backup is not null && OwnsTitle(item, backup))
            {
                plan.Owned.Add(MetadataField.Name);
            }

            endsTitleJournal |= plan.Add(rule, field, state, lookup.Value) && backup is not null;
        }

        return endsTitleJournal;
    }

    private static LocalizedValueState Compare(LocalizableField field, LocalizedFields? values, BaseItem item)
    {
        if (values is null)
        {
            return LocalizedValueState.NoData;
        }

        // TMDb names untranslated seasons and episodes "Episode 5" in the requested language.
        return field.LockField == MetadataField.Name
            && item is Season or Episode
            && PlaceholderTitle.IsGeneric(values.Name, item.IndexNumber)
            && !PlaceholderTitle.IsGeneric(item.Name, item.IndexNumber)
            ? LocalizedValueState.NoData
            : field.Compare(values, item);
    }

    private async Task<(TitleChange? Change, TmdbLookupStatus Status)> PlanTitleAsync(
        Plugin plugin,
        BaseItem item,
        string itemType,
        ResolvedRule rule,
        CancellationToken cancellationToken)
    {
        var key = ItemKey(item.Id);
        var scope = rule.ApprovalScope(itemType);
        var isLibraryApproved = plugin.Configuration.OriginalTitleApprovedScopes.Contains(scope, StringComparer.Ordinal);
        var sample = plugin.Configuration.OriginalTitleApprovals.FirstOrDefault(a => a.ItemId == key
            && (a.RuleScopes.Count == 0 || a.RuleScopes.Contains(scope, StringComparer.Ordinal)));
        if (!isLibraryApproved && sample is null)
        {
            return default;
        }

        var backup = plugin.GetTitleBackup(key);
        if (PreservationReason(plugin, item, backup) is { } preservationReason)
        {
            var isNew = backup is not null && Suspend(plugin, item, backup);
            // Once is enough: a suspended title would otherwise be reported again every day.
            _logger.Log(isNew ? LogLevel.Information : LogLevel.Debug, "FieldLang: preserving the title of {Item}: {Reason}", key, preservationReason);
            return default;
        }

        var nameBeforeLookup = item.Name;
        var candidate = await _lookup.GetDisplayTitleAsync(item, itemType, rule.Rule, cancellationToken).ConfigureAwait(false);
        if (candidate.Title is null)
        {
            return (null, candidate.Status);
        }

        // A TMDb lookup can yield while metadata is being edited elsewhere in Jellyfin.
        if (item.Name != nameBeforeLookup || PreservationReason(plugin, item, backup) is not null)
        {
            return default;
        }

        // A sample approval covers the title that was reviewed, not whatever TMDb says later.
        if (!isLibraryApproved && (sample!.ProposedTitle != candidate.Title || (backup is null && sample.CurrentTitle != item.Name)))
        {
            return default;
        }

        // Already-correct titles are tracked and locked too, so later manual edits receive the same
        // protection as titles changed by this rule.
        return backup is { PendingWrite: false } && item.Name == candidate.Title && IsNameLocked(item)
            ? (null, TmdbLookupStatus.Found)
            : (new TitleChange(candidate.Title, candidate.Source, backup), TmdbLookupStatus.Found);
    }

    /// <summary>Records that a title is no longer managed, and whether its lock still is this plugin's.</summary>
    /// <returns>True when the title was managed until now.</returns>
    private static bool Suspend(Plugin plugin, BaseItem item, OriginalTitleBackup backup)
    {
        var isNew = backup is { ManualOverrideDetected: false, PendingRollback: false };
        // Once this plugin's lock is gone, a lock that appears later is a person's.
        var ownsLock = OriginalTitlePolicy.OwnsNameLock(item.Name, IsNameLocked(item), backup);
        if (isNew || (backup.AddedNameLock && !ownsLock))
        {
            backup.ManualOverrideDetected |= isNew;
            backup.AddedNameLock = ownsLock;
            plugin.RecordItem(backup.ItemId);
        }

        return isNew;
    }

    /// <summary>Records and writes the planned changes.</summary>
    /// <returns>True when the item was written.</returns>
    private async Task<bool> CommitAsync(
        Plugin plugin,
        BaseItem item,
        FieldPlan plan,
        TitleChange? title,
        bool endsTitleJournal,
        CancellationToken cancellationToken)
    {
        var key = ItemKey(item.Id);
        var addsTitleLock = title is not null && plan.TakeTitle();
        var before = plugin.GetFieldLocks(key);
        var planned = CopyOf(item);
        WriteChanges(planned, plan, title);
        var after = FieldLockOwnership.Record(planned, plan.Owned);
        if (title is null && plan.Changes.Count == 0 && plan.Locked.SetEquals(item.LockedFields ?? []))
        {
            // Only the knowledge about the locks changed. It can be found again, so it is saved at
            // the end of the run instead of for every item.
            plugin.SetFieldLocks(key, after);
            if (endsTitleJournal)
            {
                plugin.SetTitleBackup(key, null);
            }

            return false;
        }

        // The journal is durable before the server metadata changes. If the process is interrupted
        // between these two operations, the next run can safely retry the pending write, and a
        // rollback still has the title from before the change.
        var isRecorded = title is not null || endsTitleJournal || !FieldLockOwnership.AreEqual(before, after);
        var backup = title is null ? null : StageTitle(plugin, item, title, addsTitleLock);
        if (isRecorded)
        {
            plugin.SetFieldLocks(key, FieldLockOwnership.Combine(before, after));
            plugin.RecordItem(key);
        }

        var previous = CopyOf(item);
        WriteChanges(item, plan, title);
        try
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The item is Jellyfin's shared object. Left as it is, the next run would find the new
            // values there and never write them to the database.
            CopyManagedFields(previous, item);
            if (isRecorded)
            {
                RecordFailedWrite(plugin, item, before, backup);
            }

            throw;
        }

        if (backup is not null)
        {
            backup.PendingWrite = false;
        }

        if (endsTitleJournal)
        {
            plugin.SetTitleBackup(key, null);
        }

        plugin.SetFieldLocks(key, after);
        if (isRecorded)
        {
            plugin.RecordItem(key);
        }

        LogChanges(key, plan, title, previous, item);
        return true;
    }

    /// <summary>
    /// Takes back what was recorded for a write that failed. Jellyfin stores an item in one
    /// transaction, so the database still holds the old values. Otherwise a lock that a person adds
    /// before the next run would look like the one this write was to add.
    /// </summary>
    private void RecordFailedWrite(Plugin plugin, BaseItem item, ItemFieldLocks? locks, OriginalTitleBackup? backup)
    {
        var key = ItemKey(item.Id);
        plugin.SetFieldLocks(key, locks);
        if (backup is { PendingAddsLock: true } && string.Equals(backup.LastAppliedName, item.Name, StringComparison.Ordinal))
        {
            // The title was right already, so only this tells the two locks apart.
            backup.LastAppliedName = string.Empty;
        }

        try
        {
            plugin.RecordItem(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The caller reports the failed write. This one is repeated with the next save.
            _logger.LogError(ex, "FieldLang: cannot record the failed write of {Item}", key);
        }
    }

    private static OriginalTitleBackup StageTitle(Plugin plugin, BaseItem item, TitleChange title, bool addsLock)
    {
        var backup = title.Backup;
        if (backup is null)
        {
            backup = new OriginalTitleBackup
            {
                ItemId = ItemKey(item.Id),
                OriginalName = item.Name,
                // ForcedSortName is a deliberate user setting. Never replace it; backing it up makes
                // rollback complete even if a later Jellyfin version changes that behavior.
                OriginalForcedSortName = item.ForcedSortName,
                AddedNameLock = addsLock,
                LockOwnershipRecorded = true,
                TmdbId = item.GetProviderId(MetadataProvider.Tmdb),
            };
            plugin.SetTitleBackup(backup.ItemId, backup);
        }

        if (!backup.PendingWrite)
        {
            // Preserve the last committed title across retries, even if upstream changes its candidate.
            backup.PendingPreviousName = item.Name;
        }

        backup.PendingAddsLock = !IsNameLocked(item);
        backup.LastAppliedName = title.Title;
        backup.PendingWrite = true;
        return backup;
    }

    private static void WriteChanges(BaseItem item, FieldPlan plan, TitleChange? title)
    {
        foreach (var change in plan.Changes)
        {
            change.Field.Apply(change.Values, item);
        }

        if (title is not null)
        {
            item.Name = title.Title;
        }

        if (!plan.Locked.SetEquals(item.LockedFields ?? []))
        {
            item.LockedFields = plan.Locked.ToArray();
        }
    }

    // A plain movie object is enough to hold the fields this plugin manages, whatever the item type.
    private static Movie CopyOf(BaseItem item)
    {
        var copy = new Movie { Id = item.Id };
        CopyManagedFields(item, copy);
        return copy;
    }

    private static void CopyManagedFields(BaseItem from, BaseItem to)
    {
        to.Name = from.Name;
        to.Overview = from.Overview;
        to.Tagline = from.Tagline;
        to.Genres = from.Genres;
        to.LockedFields = from.LockedFields;
    }

    private void LogChanges(string key, FieldPlan plan, TitleChange? title, BaseItem before, BaseItem after)
    {
        foreach (var change in plan.Changes)
        {
            _logger.LogInformation("FieldLang: {Item} {Field} -> {Language}", key, change.Field.Name, change.Language);
        }

        if (title is not null)
        {
            _logger.LogInformation("FieldLang: {Item} display title -> {Source}", key, title.Source);
        }

        var added = (after.LockedFields ?? []).Except(before.LockedFields ?? []).ToList();
        var released = (before.LockedFields ?? []).Except(after.LockedFields ?? []).ToList();
        if (added.Count + released.Count > 0)
        {
            _logger.LogInformation("FieldLang: {Item} locked: {Added}; released: {Released}", key, string.Join(", ", added), string.Join(", ", released));
        }
    }

    private static bool IsNameLocked(BaseItem item) => (item.LockedFields ?? []).Contains(MetadataField.Name);

    /// <summary>Whether the title and its lock are still exactly what a display-title rule left behind.</summary>
    private static bool OwnsTitle(BaseItem item, OriginalTitleBackup backup) =>
        backup is { AddedNameLock: true, LockOwnershipRecorded: true, ManualOverrideDetected: false }
        && string.Equals(item.Name, backup.LastAppliedName, StringComparison.Ordinal);

    private static string? PreservationReason(Plugin plugin, BaseItem item, OriginalTitleBackup? backup)
    {
        // A title that this plugin's own Title rule locked may be taken over by the rule that replaces it.
        var nameLocked = IsNameLocked(item)
            && !(backup is null && FieldLockOwnership.Owned(plugin.GetFieldLocks(ItemKey(item.Id)), item).Contains(MetadataField.Name));
        return OriginalTitlePolicy.PreservationReason(item.Name, nameLocked, item.IsLocked, item.GetProviderId(MetadataProvider.Tmdb), backup)
            ?? (backup is null && !(OriginalTitlePolicy.IsStorable(item.Name) && OriginalTitlePolicy.IsStorable(item.ForcedSortName))
                ? "the current title contains characters that cannot be backed up"
                : null);
    }

    /// <summary>A display title to write.</summary>
    /// <param name="Title">The new title.</param>
    /// <param name="Source">Where it comes from.</param>
    /// <param name="Backup">The existing journal entry, if any.</param>
    private sealed record TitleChange(string Title, string Source, OriginalTitleBackup? Backup);
}
