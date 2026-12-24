using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.FieldLang.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>
/// Tells field locks set by this plugin apart from locks set by a person or another tool.
/// </summary>
/// <remarks>
/// Jellyfin stores only that a field is locked, not who locked it. The plugin therefore records
/// each lock it adds together with a short fingerprint of the value it wrote. A lock without a
/// record, or on a value that somebody has changed since, belongs to that person.
/// </remarks>
internal static class FieldLockOwnership
{
    private const int FingerprintBytes = 4;

    /// <summary>Gets the locked fields of an item that still hold the value this plugin wrote.</summary>
    /// <param name="record">The stored record, if any.</param>
    /// <param name="item">The item.</param>
    /// <returns>The fields the plugin may change and unlock.</returns>
    public static HashSet<MetadataField> Owned(ItemFieldLocks? record, BaseItem item) =>
        record is null
            ? new HashSet<MetadataField>()
            : (item.LockedFields ?? Array.Empty<MetadataField>())
                .Where(field => record.Fields.Contains(Token(item, field), StringComparer.Ordinal))
                .ToHashSet();

    /// <summary>Describes the owned locks of an item with its current values.</summary>
    /// <param name="item">The item.</param>
    /// <param name="owned">The locks this plugin set.</param>
    /// <returns>The record to store, or null when nothing is owned.</returns>
    public static ItemFieldLocks? Record(BaseItem item, IReadOnlyCollection<MetadataField> owned) =>
        owned.Count == 0
            ? null
            : new ItemFieldLocks
            {
                ItemId = FieldLangApplier.ItemKey(item.Id),
                Fields = owned.Order().Select(field => Token(item, field)).ToArray(),
            };

    /// <summary>
    /// Combines the records from before and after a write. Whichever of the two states is in the
    /// database after an interruption, its locks are still recognized.
    /// </summary>
    /// <param name="before">The record before the write.</param>
    /// <param name="after">The record after the write.</param>
    /// <returns>The record to store while the write is in progress.</returns>
    public static ItemFieldLocks? Combine(ItemFieldLocks? before, ItemFieldLocks? after) =>
        before is null || after is null
            ? before ?? after
            : new ItemFieldLocks { ItemId = after.ItemId, Fields = before.Fields.Union(after.Fields, StringComparer.Ordinal).ToArray() };

    /// <summary>Whether two records describe the same locks and values.</summary>
    /// <param name="first">One record.</param>
    /// <param name="second">The other record.</param>
    /// <returns>True when nothing has to be stored.</returns>
    public static bool AreEqual(ItemFieldLocks? first, ItemFieldLocks? second) =>
        (first?.Fields ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal).SetEquals(second?.Fields ?? Array.Empty<string>());

    private static string Token(BaseItem item, MetadataField field)
    {
        var value = field switch
        {
            MetadataField.Name => item.Name,
            MetadataField.Overview => item.Overview,
            // Jellyfin drops repeated genres when it stores an item.
            MetadataField.Genres => string.Join('\u001f', (item.Genres ?? Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase)),
            _ => null,
        };
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty));
        return field + ":" + Convert.ToHexString(hash, 0, FingerprintBytes);
    }
}
