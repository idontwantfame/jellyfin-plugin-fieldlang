using Jellyfin.Plugin.FieldLang.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang.Persistence;

/// <summary>
/// Stores what changed for single items since the configuration was last saved.
/// </summary>
/// <remarks>
/// The configuration holds one record for every managed item, so saving all of it before and after
/// each item write takes longer the more items there are. A run therefore writes one small file per
/// item. Saving the configuration makes these files obsolete, and a restart applies the ones a
/// stopped run left behind.
/// </remarks>
internal sealed class PendingItemJournal
{
    private readonly IXmlSerializer _serializer;
    private readonly ILogger _logger;
    private readonly string _directory;
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="PendingItemJournal"/> class.</summary>
    /// <param name="serializer">Jellyfin's serializer.</param>
    /// <param name="configurationPath">The configuration file these entries belong to.</param>
    /// <param name="logger">Logger.</param>
    public PendingItemJournal(IXmlSerializer serializer, string configurationPath, ILogger logger)
    {
        _serializer = serializer;
        _logger = logger;
        _directory = Path.ChangeExtension(configurationPath, ".pending");
    }

    /// <summary>Gets the number of items with a stored entry.</summary>
    public int Count => _files.Count;

    /// <summary>Stores the complete state of one item. It is on disk when this method returns.</summary>
    /// <param name="entry">The item state.</param>
    public void Write(PendingItemState entry)
    {
        var file = Path.Combine(_directory, entry.ItemId + ".xml");
        DurableXmlFile.Write(_serializer, entry, file, keepBackup: false);
        _files.Add(file);
    }

    /// <summary>Reads the entries a stopped run left behind.</summary>
    /// <returns>The readable entries.</returns>
    public IReadOnlyList<PendingItemState> Read()
    {
        var entries = new List<PendingItemState>();
        if (!Directory.Exists(_directory))
        {
            return entries;
        }

        foreach (var file in Directory.EnumerateFiles(_directory, "*.xml"))
        {
            try
            {
                entries.Add((PendingItemState)_serializer.DeserializeFromFile(typeof(PendingItemState), file));
                _files.Add(file);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // Kept on disk: it may be the only record of a title from before the change.
                _logger.LogError(ex, "FieldLang: cannot read the pending journal entry {File}", file);
            }
        }

        return entries;
    }

    /// <summary>Removes the stored entries after the configuration that contains them was saved.</summary>
    public void Clear()
    {
        foreach (var file in _files.ToList())
        {
            try
            {
                File.Delete(file);
                _files.Remove(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next save tries again, before the entry can differ from the configuration. A
                // restart until then only repeats what the configuration already contains.
                _logger.LogWarning(ex, "FieldLang: cannot remove the saved journal entry {File}", file);
            }
        }
    }
}
