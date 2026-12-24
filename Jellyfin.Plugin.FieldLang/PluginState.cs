using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang;

/// <content>
/// What the plugin remembers about items, and how that survives crashes and failed writes.
/// Callers hold <see cref="MutationGate"/>.
/// </content>
public partial class Plugin
{
    // Bounds the number of small files, and the work after a crash, during a long first run.
    private const int EntriesPerCheckpoint = 500;

    // Long enough for a drive or a library that is only temporarily gone.
    private static readonly TimeSpan _missingItemRetention = TimeSpan.FromDays(30);

    private readonly ILogger _logger;
    private readonly PendingItemJournal _pending;
    private readonly Dictionary<string, ItemFieldLocks> _fieldLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _saveLock = new();
    private Exception? _loadFailure;
    private bool _hasUnsavedState;

    /// <inheritdoc />
    public override void SaveConfiguration(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_saveLock)
        {
            ThrowIfNotLoaded();
            config.FieldLocks = _fieldLocks.Values.ToList();
            DurableXmlFile.Write(XmlSerializer, config, ConfigurationFilePath, keepBackup: true);
            _pending.Clear();
            _hasUnsavedState = false;
        }
    }

    /// <summary>Gets the locks this plugin set on an item.</summary>
    /// <param name="itemKey">The item id in the format of the journal.</param>
    /// <returns>The record, or null.</returns>
    internal ItemFieldLocks? GetFieldLocks(string itemKey) => _fieldLocks.GetValueOrDefault(itemKey);

    /// <summary>Gets the ids of all items with recorded locks.</summary>
    /// <returns>A copy that stays valid while records change.</returns>
    internal IReadOnlyList<string> GetFieldLockItems() => _fieldLocks.Keys.ToList();

    /// <summary>Changes the locks recorded for an item, in memory only.</summary>
    /// <param name="itemKey">The item id.</param>
    /// <param name="locks">The new record, or null to remove it.</param>
    internal void SetFieldLocks(string itemKey, ItemFieldLocks? locks)
    {
        if (FieldLockOwnership.AreEqual(GetFieldLocks(itemKey), locks))
        {
            return;
        }

        _hasUnsavedState = true;
        if (locks is null)
        {
            _fieldLocks.Remove(itemKey);
        }
        else
        {
            _fieldLocks[itemKey] = locks;
        }
    }

    /// <summary>Gets the title journal entry of an item.</summary>
    /// <param name="itemKey">The item id.</param>
    /// <returns>The entry, or null.</returns>
    internal OriginalTitleBackup? GetTitleBackup(string itemKey) => Configuration.OriginalTitleBackups
        .FirstOrDefault(b => string.Equals(b.ItemId, itemKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds, replaces or removes a title journal entry, in memory only.</summary>
    /// <param name="itemKey">The item id.</param>
    /// <param name="backup">The entry, or null to remove it.</param>
    internal void SetTitleBackup(string itemKey, OriginalTitleBackup? backup)
    {
        // A new list, because the dashboard may be reading the current one.
        var others = Configuration.OriginalTitleBackups
            .Where(b => !string.Equals(b.ItemId, itemKey, StringComparison.OrdinalIgnoreCase));
        Configuration.OriginalTitleBackups = (backup is null ? others : others.Append(backup)).ToList();
        _hasUnsavedState = true;
    }

    /// <summary>Stores the current state of one item. It is on disk when this method returns.</summary>
    /// <param name="itemKey">The item id.</param>
    internal void RecordItem(string itemKey)
    {
        ThrowIfNotLoaded();
        _pending.Write(new PendingItemState
        {
            ItemId = itemKey,
            Title = GetTitleBackup(itemKey),
            Locks = GetFieldLocks(itemKey),
        });
        if (_pending.Count >= EntriesPerCheckpoint)
        {
            SaveConfiguration();
        }
    }

    /// <summary>
    /// Moves everything recorded since the last save into the configuration file. A failure is only
    /// logged: the single entries stay on disk, and the error that ended a run must not be hidden.
    /// </summary>
    internal void SaveRecordedItems()
    {
        if (_pending.Count == 0 && !_hasUnsavedState)
        {
            return;
        }

        try
        {
            SaveConfiguration();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "FieldLang: cannot save the configuration; recorded item changes stay in separate files until the next save");
        }
    }

    /// <summary>Whether an unrecorded lock on an item may still come from an earlier version of this plugin.</summary>
    /// <param name="itemKey">The item id.</param>
    /// <returns>False once the item was checked.</returns>
    internal bool MayHaveUnrecordedLocks(string itemKey) =>
        !Configuration.FieldLockOwnershipTracked || Configuration.UncheckedLockItems.Contains(itemKey, StringComparer.Ordinal);

    /// <summary>Records that the locks of an earlier version are now known, except on some items.</summary>
    /// <param name="uncheckedItems">The items that the run could not check.</param>
    internal void CompleteLockOwnership(IReadOnlyCollection<string> uncheckedItems)
    {
        var config = Configuration;
        var remaining = config.FieldLockOwnershipTracked
            ? config.UncheckedLockItems.Intersect(uncheckedItems, StringComparer.Ordinal).ToList()
            : uncheckedItems.ToList();
        if (config.FieldLockOwnershipTracked && remaining.Count == config.UncheckedLockItems.Count)
        {
            return;
        }

        config.FieldLockOwnershipTracked = true;
        config.UncheckedLockItems = remaining;
        _hasUnsavedState = true;
    }

    /// <summary>Removes the records of items that have been gone for a long time.</summary>
    /// <param name="exists">Whether an item is still in the library.</param>
    /// <param name="now">The current time.</param>
    internal void ForgetMissingItems(Func<string, bool> exists, DateTime now)
    {
        foreach (var backup in Configuration.OriginalTitleBackups.ToList())
        {
            DateTime? missingSince = exists(backup.ItemId) ? null : backup.MissingSince ?? now;
            if (now - missingSince > _missingItemRetention)
            {
                SetTitleBackup(backup.ItemId, null);
            }
            else if (missingSince != backup.MissingSince)
            {
                backup.MissingSince = missingSince;
                _hasUnsavedState = true;
            }
        }

        foreach (var locks in _fieldLocks.Values.ToList())
        {
            DateTime? missingSince = exists(locks.ItemId) ? null : locks.MissingSince ?? now;
            if (now - missingSince > _missingItemRetention)
            {
                SetFieldLocks(locks.ItemId, null);
            }
            else if (missingSince != locks.MissingSince)
            {
                locks.MissingSince = missingSince;
                _hasUnsavedState = true;
            }
        }
    }

    /// <summary>
    /// Loads the configuration without losing it when the file is damaged or not accessible.
    /// </summary>
    /// <remarks>
    /// Jellyfin replaces a configuration it cannot read with an empty one. That would discard the
    /// rules, the API key and every title needed for a rollback.
    /// </remarks>
    private void LoadState()
    {
        try
        {
            var isNew = !File.Exists(ConfigurationFilePath);
            if (!isNew)
            {
                RestoreDamagedConfiguration();
            }

            foreach (var locks in Configuration.FieldLocks)
            {
                _fieldLocks[locks.ItemId] = locks;
            }

            foreach (var entry in _pending.Read())
            {
                SetTitleBackup(entry.ItemId, entry.Title);
                SetFieldLocks(entry.ItemId, entry.Locks);
            }

            if (isNew)
            {
                CompleteLockOwnership([]);
            }

            SaveRecordedItems();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not thrown: Jellyfin would disable the plugin, and the message would be less helpful.
            _loadFailure = ex;
            _logger.LogError(ex, "FieldLang: cannot open {File}. Nothing is changed until it can be read and Jellyfin is restarted", ConfigurationFilePath);
        }
    }

    /// <summary>Replaces a damaged configuration file with the previous version.</summary>
    private void RestoreDamagedConfiguration()
    {
        var path = ConfigurationFilePath;
        if (DurableXmlFile.IsValid<PluginConfiguration>(XmlSerializer, path))
        {
            return;
        }

        var damaged = path + ".unreadable";
        File.Copy(path, damaged, overwrite: true);
        var backup = DurableXmlFile.BackupPath(path);
        if (File.Exists(backup) && DurableXmlFile.IsValid<PluginConfiguration>(XmlSerializer, backup))
        {
            // The backup is one save older and may contain approvals that were withdrawn since. They
            // are removed before the file is replaced, because the next start trusts a readable file.
            var config = (PluginConfiguration)XmlSerializer.DeserializeFromFile(typeof(PluginConfiguration), backup)!;
            (config.OriginalTitleApprovals, config.OriginalTitleApprovedScopes) = ([], []);
            DurableXmlFile.Write(XmlSerializer, config, path, keepBackup: false);
            _logger.LogError(
                "FieldLang: the configuration file was damaged. The previous version was restored; the damaged file is {File}. "
                + "Preview and approve display-title rules again",
                damaged);
            return;
        }

        _logger.LogError("FieldLang: the configuration file is damaged and there is no usable backup. Starting without rules; the damaged file is {File}", damaged);
    }

    private void ThrowIfNotLoaded()
    {
        if (_loadFailure is not null)
        {
            throw new IOException(
                "The Field Language configuration file could not be opened when Jellyfin started. Correct its permissions and restart Jellyfin.",
                _loadFailure);
        }
    }
}
