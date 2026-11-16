namespace Tartarus.Vision;

/// <summary>
/// One folder's files put over another's, all or none as far as copying goes: every file is first copied beside its
/// place (name + ".new"), and only when all of them are there do they take their places. Replaced files are kept beside
/// their places until every replacement succeeds, so an interrupted install is restored instead of leaving versions mixed.
/// Files only the target has stay.
/// </summary>
public static class FolderCopy
{
    public const string Staged = ".new";

    /// <param name="tries">Tries per file: an antivirus may hold a fresh file a moment.</param>
    public static void Over(string from, string to, int tries = 20, int waitMs = 500)
    {
        var staged = new List<PlannedFile>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string place = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(place)!);
                string copy = place + Staged;
                Retry(() => File.Copy(file, copy, overwrite: true), tries, waitMs);
                staged.Add(new PlannedFile(copy, place, place + ".old-" + Guid.NewGuid().ToString("N")));
            }
            foreach (var file in staged)
            {
                file.HadPlace = File.Exists(file.Place);
                if (file.HadPlace) Retry(() => File.Replace(file.New, file.Place, file.Backup, ignoreMetadataErrors: true), tries, waitMs);
                else Retry(() => File.Move(file.New, file.Place), tries, waitMs);
                file.Installed = true;
            }
        }
        catch
        {
            foreach (var file in staged.AsEnumerable().Reverse())
            {
                try
                {
                    if (file.Installed && file.HadPlace) Retry(() => File.Move(file.Backup, file.Place, overwrite: true), tries, waitMs);
                    else if (file.Installed) Retry(() => File.Delete(file.Place), tries, waitMs);
                }
                // Preserve an old backup that Windows still holds: it is safer than deleting the last known-good file.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                TryDelete(file.New);
            }
            throw;
        }
        foreach (var file in staged) TryDelete(file.Backup);
    }

    private sealed class PlannedFile(string @new, string place, string backup)
    {
        public string New { get; } = @new;
        public string Place { get; } = place;
        public string Backup { get; } = backup;
        public bool HadPlace { get; set; }
        public bool Installed { get; set; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The Visual C++ runtime files a "-full" release carries (tools/package.py): Windows's own, the same in every version.</summary>
    public static bool IsVcRuntime(string path) =>
        Path.GetFileName(path).ToLowerInvariant() is "msvcp140.dll" or "msvcp140_1.dll" or "vcruntime140.dll" or "vcruntime140_1.dll";

    /// <summary>
    /// Unpacks a zip into <paramref name="to"/>. A file <paramref name="mayMiss"/> says can be done without, that Windows
    /// won't let be written, is left out and told to <paramref name="missed"/> (2026-11-11: on two players' PCs writing
    /// msvcp140.dll under AppData was refused and no update ever unpacked, though the install had that file already and
    /// keeps it). Nothing is written outside <paramref name="to"/>.
    /// </summary>
    public static void Unzip(string zip, string to, Func<string, bool> mayMiss, Action<string, Exception> missed)
    {
        string root = Path.GetFullPath(to) + Path.DirectorySeparatorChar;
        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        foreach (var entry in archive.Entries)
        {
            string path = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException($"{entry.FullName} would be unpacked outside {to}");
            // A folder's own entry.
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                using var from = entry.Open();
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                from.CopyTo(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && mayMiss(path))
            {
                missed(entry.FullName, ex);
            }
        }
    }

    private static void Retry(Action act, int tries, int waitMs)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                act();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < tries)
            {
                Thread.Sleep(waitMs);
            }
        }
    }
}
