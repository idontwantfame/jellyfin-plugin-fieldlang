using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.FieldLang.Persistence;

/// <summary>
/// Replaces XML files without a moment in which the only copy is incomplete.
/// </summary>
/// <remarks>
/// Jellyfin's serializer truncates the target before it writes. A crash or a full disk at that
/// point loses the file, and Jellyfin then starts the plugin with an empty configuration.
/// </remarks>
internal static class DurableXmlFile
{
    /// <summary>Writes a new version beside the file, proves that it can be read, and swaps it in.</summary>
    /// <typeparam name="T">The serialized type.</typeparam>
    /// <param name="serializer">Jellyfin's serializer.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="path">The file to replace.</param>
    /// <param name="keepBackup">Whether to keep the version that is replaced.</param>
    public static void Write<T>(IXmlSerializer serializer, T value, string path, bool keepBackup)
        where T : class
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.Delete(temporary);
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            // The configuration holds the API key, so the new file is never more readable than the old one.
            File.Create(temporary).Dispose();
            File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
        }

        serializer.SerializeToFile(value, temporary);
        using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite))
        {
            // Without this, a power failure can leave a renamed file without its content.
            stream.Flush(flushToDisk: true);
        }

        // Never replace a readable file with one that cannot be read back.
        serializer.DeserializeFromFile(typeof(T), temporary);
        if (keepBackup && File.Exists(path))
        {
            // This also fails, before anything is replaced, when the current file cannot be read.
            File.Copy(path, BackupPath(path), overwrite: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Whether a file holds a valid document. Errors opening the file are not hidden.</summary>
    /// <typeparam name="T">The serialized type.</typeparam>
    /// <param name="serializer">Jellyfin's serializer.</param>
    /// <param name="path">The file to check.</param>
    /// <returns>False when the file is damaged.</returns>
    public static bool IsValid<T>(IXmlSerializer serializer, string path)
    {
        try
        {
            serializer.DeserializeFromFile(typeof(T), path);
            return true;
        }
        catch (InvalidOperationException)
        {
            // XmlSerializer wraps every syntax and character error in this type.
            return false;
        }
    }

    /// <summary>Gets the name of the previous version of a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The path of its backup.</returns>
    public static string BackupPath(string path) => path + ".bak";
}
