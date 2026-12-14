using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace SubnauticaLauncher.Updates;

/// <summary>Maintains the updater separately from the launcher update payload.</summary>
public sealed class UpdaterUpdateService
{
    private const string UpdaterName = "SNLUpdater.exe";
    private static readonly HttpClient HttpClient = new();
    private static Uri ManifestUri => new(
        Environment.GetEnvironmentVariable("SNL_UPDATER_MANIFEST_URL")
        ?? "https://raw.githubusercontent.com/ItsFrostyYo/Subnautica-Launcher/main/Release/Data/SNLUUpdates.xml");

    public async Task<string> EnsureLatestAsync(
        UpdaterIntegrityRequirement expected,
        IProgress<LauncherUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new LauncherUpdateProgress("Checking updater...", "Making sure SNLUpdater is current...", null));
        string updaterPath = Path.Combine(AppContext.BaseDirectory, UpdaterName);
        if (await MatchesAsync(updaterPath, expected, cancellationToken))
        {
            progress?.Report(new LauncherUpdateProgress("Updater ready", "SNLUpdater matches this release.", 3));
            return updaterPath;
        }

        string xml = await HttpClient.GetStringAsync(ManifestUri, cancellationToken);
        LauncherUpdate? update = LauncherUpdateService.ParseManifest(xml)
            .OrderByDescending(item => item.Version)
            .FirstOrDefault();

        if (update is null)
            throw new InvalidDataException("The updater manifest does not contain a downloadable release.");

        LauncherUpdateFile file = update.Files.FirstOrDefault(item => string.Equals(Path.GetFileName(item.Path), UpdaterName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("SNLUUpdates.xml does not contain SNLUpdater.exe.");
        string temporaryPath = updaterPath + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            await using (Stream source = await HttpClient.GetStreamAsync(new Uri(LauncherUpdateFeed.ContentBaseUri, file.Path.Replace('\\', '/')), cancellationToken))
            await using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(destination, cancellationToken);
            if (!await MatchesAsync(temporaryPath, expected, cancellationToken))
                throw new InvalidDataException("The downloaded SNLUpdater.exe does not match this release's integrity manifest. Try again after the release files synchronize.");
            await ReplaceWithRetryAsync(temporaryPath, updaterPath, cancellationToken);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        progress?.Report(new LauncherUpdateProgress("Updater ready", "SNLUpdater was updated successfully.", 3));
        return updaterPath;
    }

    private static async Task<bool> MatchesAsync(string path, UpdaterIntegrityRequirement expected, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != expected.Size) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        string checksum = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(checksum, expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ReplaceWithRetryAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        for (int attempt = 1; attempt <= 25; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, true);
                return;
            }
            catch (IOException) when (attempt < 25) { await Task.Delay(100, cancellationToken); }
            catch (UnauthorizedAccessException) when (attempt < 25) { await Task.Delay(100, cancellationToken); }
        }

        throw new IOException("Could not replace SNLUpdater.exe after repeated attempts.");
    }
}
