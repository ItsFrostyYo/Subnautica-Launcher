using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SubnauticaLauncher.Updates;

public sealed record LauncherIntegrityIssue(string Path, string Reason);
public sealed record UpdaterIntegrityRequirement(long Size, string Sha256);

public sealed record LauncherIntegrityResult(
    Version InstalledVersion,
    Version ManifestVersion,
    IReadOnlyList<LauncherIntegrityIssue> Issues,
    UpdaterIntegrityRequirement Updater)
{
    public bool RequiresUpdate => InstalledVersion < ManifestVersion;
    public bool IsValid => InstalledVersion == ManifestVersion && Issues.Count == 0;
}

public sealed class LauncherIntegrityService
{
    public const string ManifestFileName = "IntegrityManifest.json";
    private static readonly HttpClient HttpClient = new();
    private static Uri ManifestUri => new(LauncherUpdateFeed.ContentBaseUri, "Release/Data/" + ManifestFileName);

    public async Task<LauncherIntegrityResult> VerifyAsync(
        IProgress<LauncherUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new LauncherUpdateProgress(
            "Checking launcher integrity...",
            "Downloading the official launcher file manifest...",
            null));

        byte[] manifestBytes = await HttpClient.GetByteArrayAsync(ManifestUri, cancellationToken);
        IntegrityManifest manifest = ParseManifest(manifestBytes);

        if (!Version.TryParse(manifest.Version, out Version? version) || manifest.Files.Count == 0)
            throw new InvalidDataException("The launcher integrity manifest is incomplete.");
        UpdaterIntegrityRequirement updater = GetUpdaterRequirement(manifest);

        Version installedVersion = Assembly.GetEntryAssembly()?.GetName().Version
            ?? Assembly.GetExecutingAssembly().GetName().Version
            ?? new Version(0, 0, 0, 0);
        if (installedVersion < version)
        {
            progress?.Report(new LauncherUpdateProgress(
                "Launcher update required",
                $"Installed: v{installedVersion}. Current release: v{version}.",
                5));
            return new LauncherIntegrityResult(installedVersion, version, [], updater);
        }

        if (installedVersion > version)
            throw new InvalidDataException(
                $"This launcher is v{installedVersion}, but the official integrity manifest is for the older v{version}. " +
                "Verification will not downgrade a newer launcher. Try again after the release manifest is updated.");

        string installRoot = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var issues = new List<LauncherIntegrityIssue>();

        string localManifestPath = Path.Combine(installRoot, "Data", ManifestFileName);
        if (!File.Exists(localManifestPath))
        {
            issues.Add(new LauncherIntegrityIssue("Data/" + ManifestFileName, "Missing"));
        }
        else
        {
            byte[] localManifestBytes = await File.ReadAllBytesAsync(localManifestPath, cancellationToken);
            if (!SHA256.HashData(localManifestBytes).SequenceEqual(SHA256.HashData(manifestBytes)))
                issues.Add(new LauncherIntegrityIssue("Data/" + ManifestFileName, "Does not match the current release"));
        }

        for (int index = 0; index < manifest.Files.Count; index++)
        {
            IntegrityManifestFile expected = manifest.Files[index];
            string normalized = expected.Path.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(installRoot, normalized));
            if (!fullPath.StartsWith(installRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The launcher integrity manifest contains an unsafe path.");

            progress?.Report(new LauncherUpdateProgress(
                "Checking launcher integrity...",
                expected.Path,
                5 + ((index + 1d) / manifest.Files.Count * 55)));

            if (!File.Exists(fullPath))
            {
                issues.Add(new LauncherIntegrityIssue(expected.Path, "Missing"));
                continue;
            }

            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length != expected.Size)
            {
                issues.Add(new LauncherIntegrityIssue(expected.Path, "Incorrect size"));
                continue;
            }

            await using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] actualHash = await SHA256.HashDataAsync(stream, cancellationToken);
            if (!string.Equals(Convert.ToHexString(actualHash), expected.Sha256, StringComparison.OrdinalIgnoreCase))
                issues.Add(new LauncherIntegrityIssue(expected.Path, "Checksum mismatch"));
        }

        progress?.Report(new LauncherUpdateProgress(
            issues.Count == 0 ? "Integrity check complete" : "Repair required",
            issues.Count == 0
                ? "All launcher files are present and valid."
                : $"Found {issues.Count} missing or damaged launcher file{(issues.Count == 1 ? string.Empty : "s")}.",
            60));

        return new LauncherIntegrityResult(installedVersion, version, issues, updater);
    }

    public static async Task<UpdaterIntegrityRequirement> ReadStagedUpdaterRequirementAsync(
        string payloadDirectory, Version expectedVersion, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(payloadDirectory, "Data", ManifestFileName);
        IntegrityManifest manifest = ParseManifest(await File.ReadAllBytesAsync(path, cancellationToken));
        if (!Version.TryParse(manifest.Version, out var version) || version != expectedVersion)
            throw new InvalidDataException($"The downloaded integrity manifest does not match launcher v{expectedVersion}. Try again after the release files synchronize.");
        return GetUpdaterRequirement(manifest);
    }

    private static IntegrityManifest ParseManifest(byte[] bytes) =>
        JsonSerializer.Deserialize<IntegrityManifest>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("The launcher integrity manifest is invalid.");

    private static UpdaterIntegrityRequirement GetUpdaterRequirement(IntegrityManifest manifest)
    {
        var entries = manifest.Files.Where(file => string.Equals(file.Path, "SNLUpdater.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || entries[0].Size <= 0 ||
            entries[0].Sha256 is not { Length: 64 } checksum || !checksum.All(Uri.IsHexDigit))
            throw new InvalidDataException("The launcher integrity manifest does not contain a valid SNLUpdater.exe entry.");
        return new UpdaterIntegrityRequirement(entries[0].Size, checksum);
    }

    private sealed class IntegrityManifest
    {
        public string Version { get; set; } = string.Empty;
        public List<IntegrityManifestFile> Files { get; set; } = [];
    }

    private sealed class IntegrityManifestFile
    {
        public string Path { get; set; } = string.Empty;
        public long Size { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }
}
