using System.IO;

namespace CaptureIt;

/// <summary>Write beside the destination so a failed encoder never truncates an existing file.</summary>
internal static class FileStore
{
    public static void Replace(string path, Action<Stream> write) =>
        Stage(path, write, tmp => File.Move(tmp, path, overwrite: true));

    public static void WriteBytes(string path, byte[] bytes) =>
        Replace(path, stream => stream.Write(bytes));

    public static string SaveNew(string folder, string prefix, string format, Action<Stream> write)
    {
        Directory.CreateDirectory(folder);
        var stem = Path.Combine(folder, $"{prefix}_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        var path = $"{stem}.{format}";
        Stage(path, write, tmp =>
        {
            // Commit with no overwrite, including when two exports finish in the same second.
            for (int i = 1; ; i++)
            {
                try { File.Move(tmp, path); return; }
                catch (IOException) when (File.Exists(path))
                {
                    path = $"{stem}_{i}.{format}";
                }
            }
        });
        return path;
    }

    private static void Stage(string path, Action<Stream> write, Action<string> commit)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".captureit-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);
            commit(tmp);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // A migrated index can contain stale absolute paths. Only manage PNGs in our own directory.
    public static string? HistoryPath(string folder, string? storedPath)
    {
        var name = Path.GetFileName(storedPath);
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        var local = Path.Combine(folder, name);
        return File.Exists(local) ? local : null;
    }
}
