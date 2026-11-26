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
        try
        {
            if (!File.Exists(FilePath))
                return [];

            var versions = JsonSerializer.Deserialize<List<LauncherVersion>>(File.ReadAllText(FilePath), JsonOptions) ?? [];
            var claimed = versions.Where(item => !string.IsNullOrWhiteSpace(item.GameFolder))
                .Select(item => item.GameFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (LauncherVersion version in versions)
            {
                string original = version.GameFolder;
                if (!VersionEntryValidator.IsValidFolderName(version.FolderName, out _) ||
                    string.IsNullOrWhiteSpace(original) || !Path.IsPathFullyQualified(original) ||
                    File.Exists(Path.Combine(original, "Subnautica.exe"))) continue;

                string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(original));
                if (parent is null) continue;
                string candidate = Path.Combine(parent, version.FolderName);
                if (claimed.Contains(candidate) || !File.Exists(Path.Combine(candidate, "Subnautica.exe")) ||
                    !SubnauticaBuildIdentityResolver.TryDetect(candidate, out var build, out _) ||
                    !MatchesSavedBuild(version.OriginalVersionId, build!.Id)) continue;

                claimed.Add(candidate);
                recovered[original] = candidate;
                version.GameFolder = candidate;
            }
            return versions;
        }
        catch
        {
            return [];
        }
    }

    private static bool MatchesSavedBuild(string saved, string detected)
    {
        string canonical = saved switch
        {
            "Subnautica_Sep2018" => "Subnautica_30Sep2018",
            "Subnautica_Dec2021" => "Subnautica_7Dec2021",
            "Subnautica_Mar2023" => "Subnautica_7Mar2023",
            "Subnautica_Oct2025" => "Subnautica_3Oct2025",
            _ => saved
        };
        return string.Equals(canonical, detected, StringComparison.OrdinalIgnoreCase);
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

        Directory.CreateDirectory(AppPaths.DataPath);
        versions.Add(version);
        string temporaryPath = FilePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(versions, JsonOptions));
        File.Move(temporaryPath, FilePath, true);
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
        int index = versions.FindIndex(item => string.Equals(item.GameFolder, original.GameFolder, StringComparison.OrdinalIgnoreCase));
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
        try
        {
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
            return false;
        }
        error = string.Empty;
        return true;
    }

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
        int removed = versions.RemoveAll(item => string.Equals(item.GameFolder, version.GameFolder, StringComparison.OrdinalIgnoreCase));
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
        int currentIndex = versions.FindIndex(item => string.Equals(item.GameFolder, version.GameFolder, StringComparison.OrdinalIgnoreCase));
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
