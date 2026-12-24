using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>What happened to one item, for the run summary.</summary>
internal sealed record ApplyOutcome
{
    /// <summary>Gets the outcome of an item without anything to do.</summary>
    public static ApplyOutcome Nothing { get; } = new();

    /// <summary>Gets a value indicating whether the item was written.</summary>
    public bool Updated { get; init; }

    /// <summary>Gets a value indicating whether the item no longer exists.</summary>
    public bool Missing { get; init; }

    /// <summary>Gets a value indicating whether Jellyfin replaced its item object during the lookups.</summary>
    public bool Replaced { get; init; }

    /// <summary>Gets a value indicating whether the whole item is locked.</summary>
    public bool ItemLocked { get; init; }

    /// <summary>Gets a value indicating whether a TMDb request failed.</summary>
    public bool LookupFailed { get; init; }

    /// <summary>Gets a value indicating whether TMDb could not be asked without an API key.</summary>
    public bool MissingApiKey { get; init; }

    /// <summary>Gets a value indicating whether TMDb numbers this season or episode differently.</summary>
    public bool OtherNumbering { get; init; }

    /// <summary>Gets the number of fields that somebody else has locked.</summary>
    public int LockedFields { get; init; }

    /// <summary>Gets the number of fields TMDb has no value for.</summary>
    public int FieldsWithoutData { get; init; }
}

/// <summary>A localized value to write.</summary>
/// <param name="Field">The field.</param>
/// <param name="Values">The TMDb values.</param>
/// <param name="Language">The language, for the log.</param>
internal sealed record FieldChange(LocalizableField Field, LocalizedFields Values, string Language);

/// <summary>
/// Collects the changes for one item. Nothing is written to the item until every decision is made,
/// because the item is shared with the rest of the server.
/// </summary>
internal sealed class FieldPlan
{
    private readonly bool _adoptsMatchingLocks;
    private readonly List<FieldChange> _changes = new();

    /// <summary>Initializes a new instance of the <see cref="FieldPlan"/> class.</summary>
    /// <param name="item">The item.</param>
    /// <param name="recorded">The locks this plugin is known to have set.</param>
    /// <param name="adoptsMatchingLocks">
    /// Whether an unrecorded lock on exactly the localized value counts as set by an earlier version
    /// of this plugin.
    /// </param>
    public FieldPlan(BaseItem item, ItemFieldLocks? recorded, bool adoptsMatchingLocks)
    {
        _adoptsMatchingLocks = adoptsMatchingLocks;
        Locked = (item.LockedFields ?? Array.Empty<MetadataField>()).ToHashSet();
        Owned = FieldLockOwnership.Owned(recorded, item);
    }

    /// <summary>Gets the values to write.</summary>
    public IReadOnlyList<FieldChange> Changes => _changes;

    /// <summary>Gets the fields that will be locked.</summary>
    public HashSet<MetadataField> Locked { get; }

    /// <summary>Gets the locked fields this plugin may change or release later.</summary>
    public HashSet<MetadataField> Owned { get; }

    /// <summary>Gets the number of fields that somebody else has locked.</summary>
    public int LockedFields { get; private set; }

    /// <summary>Gets the number of fields TMDb has no value for.</summary>
    public int FieldsWithoutData { get; private set; }

    /// <summary>Plans one rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="field">Its field.</param>
    /// <param name="state">How the localized value relates to the current one.</param>
    /// <param name="values">The localized values, or null.</param>
    /// <returns>True when the field holds, or will hold, the localized value because of this rule.</returns>
    public bool Add(FieldLanguageRule rule, LocalizableField field, LocalizedValueState state, LocalizedFields? values)
    {
        if (field.LockField is { } current && Locked.Contains(current) && !Owned.Contains(current))
        {
            if (!_adoptsMatchingLocks || state != LocalizedValueState.Same)
            {
                LockedFields++;
                return false;
            }

            Owned.Add(current);
        }

        if (field.LockField is { } released && !rule.Lock && Owned.Remove(released))
        {
            // Unticking the box has to actually release the field, also when TMDb has no data now.
            Locked.Remove(released);
        }

        if (state == LocalizedValueState.NoData)
        {
            // Not locked: that would keep Jellyfin's own provider from filling the field later.
            FieldsWithoutData++;
            return false;
        }

        if (state == LocalizedValueState.Different)
        {
            _changes.Add(new FieldChange(field, values!, rule.Language));
        }

        if (field.LockField is { } added && rule.Lock)
        {
            Locked.Add(added);
            Owned.Add(added);
        }

        return true;
    }

    /// <summary>Hands the title lock over to the title journal.</summary>
    /// <returns>True when the lock is, or was, added by this plugin.</returns>
    public bool TakeTitle()
    {
        var addsLock = Locked.Add(MetadataField.Name);
        return Owned.Remove(MetadataField.Name) || addsLock;
    }

    /// <summary>Releases this plugin's locks on fields that no longer have a rule.</summary>
    /// <param name="covered">The fields with a rule.</param>
    public void ReleaseUncovered(IEnumerable<MetadataField> covered)
    {
        foreach (var field in Owned.Except(covered).ToList())
        {
            Owned.Remove(field);
            Locked.Remove(field);
        }
    }
}
