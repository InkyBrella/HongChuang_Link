using System.Globalization;

namespace HongChuangLink.Core;

/// <summary>
/// Helpers for the small state files that hold the host identity and the paired-device table. Losing or
/// silently replacing one of them breaks every existing pairing, so writes are flushed before they become
/// visible and an unreadable file is kept rather than overwritten.
/// </summary>
public static class StateFile
{
    /// <summary>
    /// Writes <paramref name="data"/> to a temporary file, flushes it to the device, then moves it over
    /// <paramref name="path"/>. After a crash the path holds either the previous content or the new one.
    /// </summary>
    public static void WriteAtomically(string path, ReadOnlySpan<byte> data)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                   FileOptions.WriteThrough))
        {
            stream.Write(data);
            stream.Flush(true);
        }

        File.Move(temporary, path, true);
    }

    /// <summary>
    /// Renames a file that could not be read to <c>&lt;name&gt;.unreadable-&lt;UTC time&gt;</c> so that a
    /// replacement can be written without destroying it. Returns the new path, or null when the file is
    /// missing or could not be moved.
    /// </summary>
    public static string? SetAside(string path, TimeProvider? clock = null)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var stamp = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime
            .ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var target = attempt == 0 ? $"{path}.unreadable-{stamp}" : $"{path}.unreadable-{stamp}-{attempt}";
            if (File.Exists(target))
            {
                continue;
            }

            try
            {
                File.Move(path, target, false);
                return target;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(target))
                {
                    return null;
                }
            }
        }

        return null;
    }
}
