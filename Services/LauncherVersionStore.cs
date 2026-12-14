using System.Text.Json;
using System.IO;
using System.Linq;
using SubnauticaLauncher.Core;
using SubnauticaLauncher.Models;
using SubnauticaLauncher.Versions;

namespace SubnauticaLauncher.Services;

public sealed class LauncherVersionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string FilePath => Path.Combine(AppPaths.DataPath, "versions.json");

    public IReadOnlyList<LauncherVersion> Load()
        => Load(out _);

    public IReadOnlyList<LauncherVersion> Load(out IReadOnlyDictionary<string, string> recoveredPaths)
    {
        var recovered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        recoveredPaths = recovered;
        List<LauncherVersion> versions;
        try
        {
            if (!File.Exists(FilePath)) return [];
            versions = JsonSerializer.Deserialize<List<LauncherVersion>>(File.ReadAllText(FilePath), JsonOptions) ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }

        var reservedPaths = versions.Select(version => version.GameFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyVersions = versions.Where(version => version.InstallationId == Guid.Empty).ToArray();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, LauncherVersion?>(StringComparer.OrdinalIgnoreCase);
        LauncherVersion? ReadFolder(string path)
        {
            if (!folders.TryGetValue(path, out var info))
                folders[path] = info = ReadInstallation(path);
            return info;
        }

        bool changed = false;
        for (int index = 0; index < versions.Count; index++)
        {
            LauncherVersion saved = versions[index];
            string original = saved.GameFolder;
            if (string.IsNullOrWhiteSpace(original) || !Path.IsPathFullyQualified(original)) continue;
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(original));
            if (parent is null) continue;

            LauncherVersion? current;
            if (saved.InstallationId != Guid.Empty)
            {
                current = ReadFolder(original);
                if (current?.InstallationId != saved.InstallationId)
                {
                    // The previous path may now contain another managed version after a Steam swap.
                    current = FindMovedInstallation(parent, saved.InstallationId, ReadFolder);
                }
            }
            else
            {
                int buildRegistrations = legacyVersions.Count(item =>
                    InstalledVersionInfo.ResolveDownload(item.OriginalVersionId)?.ManifestId ==
                    InstalledVersionInfo.ResolveDownload(saved.OriginalVersionId)?.ManifestId &&
                    string.Equals(Path.GetDirectoryName(item.GameFolder), parent, StringComparison.OrdinalIgnoreCase));
                current = MigrateVersion(saved, parent, reservedPaths, claimed, ReadFolder, buildRegistrations == 1);
            }

            if (current is null || !claimed.Add(current.GameFolder)) continue;
            try { InstalledVersionInfo.RemoveObsoleteModdedField(current.GameFolder); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(exception.Message);
            }
            versions[index] = current;
            if (!string.Equals(original, current.GameFolder, StringComparison.OrdinalIgnoreCase))
                recovered[original] = current.GameFolder;
            changed |= saved.InstallationId != current.InstallationId ||
                !string.Equals(original, current.GameFolder, StringComparison.Ordinal);
        }

        if (changed)
        {
            try { SaveAll(versions); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The marker travels with the game. Discovery can recover again on the next load.
                System.Diagnostics.Trace.TraceWarning(exception.Message);
            }
        }
        return versions;
    }

    private static LauncherVersion? ReadInstallation(string folder)
    {
        if (!File.Exists(Path.Combine(folder, "Subnautica.exe"))) return null;
        try { return InstalledVersionInfo.Read(folder); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static LauncherVersion? FindMovedInstallation(string parent, Guid id, Func<string, LauncherVersion?> read)
    {
        try
        {
            var matches = Directory.EnumerateDirectories(parent)
                .Where(folder => File.Exists(Path.Combine(folder, InstalledVersionInfo.FileName)))
                .Select(read).Where(info => info?.InstallationId == id).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static LauncherVersion? MigrateVersion(LauncherVersion saved, string parent, HashSet<string> reserved,
        HashSet<string> claimed, Func<string, LauncherVersion?> read, bool uniqueLegacyBuild)
    {
        var expected = InstalledVersionInfo.ResolveDownload(saved.OriginalVersionId);
        string? home = VersionEntryValidator.IsValidFolderName(saved.FolderName, out _)
            ? Path.Combine(parent, saved.FolderName) : null;
        string steamSlot = Path.Combine(parent, "Subnautica");
        string[] candidates = string.Equals(saved.GameFolder, steamSlot, StringComparison.OrdinalIgnoreCase)
            ? [home ?? saved.GameFolder, saved.GameFolder]
            : [saved.GameFolder, home ?? saved.GameFolder, steamSlot];

        foreach (string folder in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bool original = string.Equals(folder, saved.GameFolder, StringComparison.OrdinalIgnoreCase);
            if (claimed.Contains(folder) || (!original && reserved.Contains(folder)) ||
                !File.Exists(Path.Combine(folder, "Subnautica.exe"))) continue;

            var info = read(folder);
            var build = info is null ? null : InstalledVersionInfo.ResolveDownload(info.OriginalVersionId);
            if (build is null && SubnauticaBuildIdentityResolver.TryDetect(folder, out var detected, out _)) build = detected;
            if (build is not null && expected is not null && build.ManifestId != expected.ManifestId) continue;
            if (!original && (build is null || expected is null)) continue;
            if (info is not null && (!original || string.Equals(folder, steamSlot, StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(info.FolderName, saved.FolderName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!original && info is null && !uniqueLegacyBuild &&
                string.Equals(folder, steamSlot, StringComparison.OrdinalIgnoreCase))
                continue; // An unmarked Steam slot could be a separate installation of the same build.
            if (build is null && File.Exists(Path.Combine(folder, InstalledVersionInfo.FileName))) continue;
            build ??= expected;
            if (build is null) continue;

            var migrated = info ?? new LauncherVersion
            {
                GameFolder = folder, FolderName = saved.FolderName, DisplayName = saved.DisplayName,
                IconName = saved.IconName, LaunchOptions = saved.LaunchOptions, OriginalVersionId = build.Id,
                OriginalVersionDisplayName = build.DisplayName
            };
            try
            {
                if (migrated.InstallationId == Guid.Empty) InstalledVersionInfo.Save(migrated);
                return migrated;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(exception.Message);
            }
        }
        return null;
    }

    public bool TryAdd(LauncherVersion version, out string error)
    {
        List<LauncherVersion> versions = Load().ToList();
        if (string.IsNullOrWhiteSpace(version.DisplayName))
        {
            error = "Enter a display name for the launcher version.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(version.FolderName))
        {
            error = "Enter a launcher folder name.";
            return false;
        }

        string newExecutable = Path.GetFullPath(Path.Combine(version.GameFolder, "Subnautica.exe"));
        if (!File.Exists(newExecutable))
        {
            error = "The selected folder must contain Subnautica.exe.";
            return false;
        }

        if (versions.Any(item => string.Equals(item.FolderName, version.FolderName, StringComparison.OrdinalIgnoreCase)))
        {
            error = "A launcher version already uses that folder name.";
            return false;
        }

        if (versions.Any(item => string.Equals(item.DisplayName, version.DisplayName, StringComparison.OrdinalIgnoreCase)))
        {
            error = "A launcher version already uses that display name.";
            return false;
        }

        if (versions.Any(item => string.Equals(item.GameFolder, version.GameFolder, StringComparison.OrdinalIgnoreCase)))
        {
            error = "That Subnautica folder is already added to the launcher.";
            return false;
        }

        if (versions.Any(item => string.Equals(Path.GetFullPath(Path.Combine(item.GameFolder, "Subnautica.exe")), newExecutable, StringComparison.OrdinalIgnoreCase)))
        {
            error = "That Subnautica executable is already added to the launcher.";
            return false;
        }

        try
        {
            var existingInfo = InstalledVersionInfo.Read(version.GameFolder);
            if (existingInfo is not null && versions.Any(item => item.InstallationId != Guid.Empty &&
                item.InstallationId == existingInfo.InstallationId))
                throw new IOException("That Version.info already belongs to another registered installation.");
            InstalledVersionInfo.Save(version);
            versions.Add(version);
            SaveAll(versions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
        error = string.Empty;
        return true;
    }

    public bool TryUpdate(LauncherVersion original, LauncherVersion updated, out string error)
        => TryUpdate(original, updated, renameFolder: false, out error);

    public bool TrySaveEdit(LauncherVersion original, LauncherVersion updated, out string error)
        => TryUpdate(original, updated, renameFolder: true, out error);

    private bool TryUpdate(LauncherVersion original, LauncherVersion updated, bool renameFolder, out string error)
    {
        List<LauncherVersion> versions = Load().ToList();
        int index = versions.FindIndex(item => SameInstallation(item, original));
        if (index < 0)
        {
            error = "The version could no longer be found in the launcher.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(updated.DisplayName) || string.IsNullOrWhiteSpace(updated.FolderName))
        {
            error = "Display name and folder name are required.";
            return false;
        }

        if (versions.Where((_, itemIndex) => itemIndex != index).Any(item => string.Equals(item.DisplayName, updated.DisplayName, StringComparison.OrdinalIgnoreCase)))
        {
            error = "A launcher version already uses that display name.";
            return false;
        }

        if (versions.Where((_, itemIndex) => itemIndex != index).Any(item => string.Equals(item.FolderName, updated.FolderName, StringComparison.OrdinalIgnoreCase)))
        {
            error = "A launcher version already uses that folder name.";
            return false;
        }

        string source = versions[index].GameFolder;
        string? movedTo = null;
        LauncherVersion current = versions[index];
        updated.InstallationId = current.InstallationId;
        updated.OriginalVersionId = current.OriginalVersionId;
        updated.OriginalVersionDisplayName = current.OriginalVersionDisplayName;
        try
        {
            if (updated.InstallationId == Guid.Empty || ReadInstallation(source)?.InstallationId != updated.InstallationId)
                throw new IOException("The selected installation's Version.info could not be found at its saved path.");
            if (renameFolder)
            {
                if (!VersionEntryValidator.IsValidFolderName(updated.FolderName, out error)) return false;
                if (!VersionEntryValidator.TryNormalizeGameFolder(source, out string normalized, out error)) return false;
                source = normalized;
                source = Path.TrimEndingDirectorySeparator(source);
                string destination = Path.Combine(Path.GetDirectoryName(source)!, updated.FolderName);
                bool steamSlot = string.Equals(Path.GetFileName(source), "Subnautica", StringComparison.OrdinalIgnoreCase) &&
                                 SN1SteamAppIdFileService.FindSteamCommonPath(source) is not null;
                bool nameChanged = !string.Equals(versions[index].FolderName, updated.FolderName, StringComparison.Ordinal);
                if (!string.Equals(source, destination, StringComparison.Ordinal) && (!steamSlot || nameChanged))
                {
                    if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) &&
                        (Path.Exists(destination) || versions.Any(item => string.Equals(item.GameFolder, destination, StringComparison.OrdinalIgnoreCase))))
                        throw new IOException($"A folder or managed version already uses '{updated.FolderName}'.");

                    var games = System.Diagnostics.Process.GetProcessesByName("Subnautica");
                    try
                    {
                        if (games.Length > 0) throw new IOException("Close Subnautica before renaming its folder.");
                        MoveFolder(source, destination);
                    }
                    finally
                    {
                        foreach (var game in games) game.Dispose();
                    }
                    movedTo = destination;
                }
                updated.GameFolder = movedTo ?? source;
            }
            else if (!string.Equals(source, updated.GameFolder, StringComparison.OrdinalIgnoreCase))
            {
                MoveFolder(source, updated.GameFolder);
                movedTo = updated.GameFolder;
            }

            if (renameFolder) InstalledVersionInfo.Save(updated);
            versions[index] = updated;
            SaveAll(versions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            if (movedTo is not null)
            {
                try { MoveFolder(movedTo, source); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    error += $"\nThe game folder is now at '{movedTo}'. The original name could not be restored: {rollback.Message}";
                }
            }
            if (renameFolder && ReadInstallation(source)?.InstallationId == current.InstallationId && current.InstallationId != Guid.Empty)
            {
                try { InstalledVersionInfo.Save(current); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    error += $"\nThe original Version.info could not be restored: {rollback.Message}";
                }
            }
            return false;
        }
        error = string.Empty;
        return true;
    }

    internal static bool SameInstallation(LauncherVersion first, LauncherVersion second) =>
        second.InstallationId != Guid.Empty ? first.InstallationId == second.InstallationId :
        string.Equals(first.GameFolder, second.GameFolder, StringComparison.OrdinalIgnoreCase);

    internal LauncherVersion? Find(LauncherVersion version) => Load().FirstOrDefault(item => SameInstallation(item, version));

    internal static bool IsAvailable(LauncherVersion version) =>
        version.InstallationId != Guid.Empty && ReadInstallation(version.GameFolder)?.InstallationId == version.InstallationId;

    private static void MoveFolder(string source, string destination)
    {
        if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(source, destination);
            return;
        }

        string temporary = Path.Combine(Path.GetDirectoryName(source)!, ".sn-rename-" + Guid.NewGuid().ToString("N"));
        Directory.Move(source, temporary);
        try { Directory.Move(temporary, destination); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RestoreCaseRename(temporary, source, exception);
            throw;
        }
    }

    private static void RestoreCaseRename(string temporary, string source, Exception cause)
    {
        try { Directory.Move(temporary, source); }
        catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The game folder is now at '{temporary}'. Windows could not restore its original name.", cause);
        }
    }

    public bool TryRemove(LauncherVersion version, out string error)
    {
        List<LauncherVersion> versions = Load().ToList();
        int removed = versions.RemoveAll(item => SameInstallation(item, version));
        if (removed == 0)
        {
            error = "The version could no longer be found in the launcher.";
            return false;
        }

        SaveAll(versions);
        error = string.Empty;
        return true;
    }

    public bool TryMove(LauncherVersion version, int offset, out string error)
    {
        List<LauncherVersion> versions = Load().ToList();
        int currentIndex = versions.FindIndex(item => SameInstallation(item, version));
        int targetIndex = currentIndex + offset;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= versions.Count)
        {
            error = "That version cannot be moved further in this direction.";
            return false;
        }

        (versions[currentIndex], versions[targetIndex]) = (versions[targetIndex], versions[currentIndex]);
        SaveAll(versions);
        error = string.Empty;
        return true;
    }

    private static void SaveAll(List<LauncherVersion> versions)
    {
        Directory.CreateDirectory(AppPaths.DataPath);
        string temporaryPath = FilePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(versions, JsonOptions));
        File.Move(temporaryPath, FilePath, true);
    }
}
