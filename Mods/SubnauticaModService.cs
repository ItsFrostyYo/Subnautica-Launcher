using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using SubnauticaLauncher.Models;
using SubnauticaLauncher.Services;
using SubnauticaLauncher.Versions;

namespace SubnauticaLauncher.Mods;

public sealed class SubnauticaModService
{
    private const string BepInExId = "bepinex";
    private const string QModManagerId = "qmodmanager";
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly HashSet<string> VanillaRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "MonoBleedingEdge", "SNAppData", "Subnautica_Data", "AssetBundles", "OST", "SNUnmanagedData"
    };
    private static readonly string[] DoorstopFiles = [".doorstop_version", "doorstop_config.ini"];

    public Task<ModInstallationSnapshot> ScanAsync(LauncherVersion version, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(version.GameFolder), cancellationToken);

    private static ModInstallationSnapshot Scan(string folder)
    {
        string root = Path.GetFullPath(folder);
        bool snsr = SnsrModCatalog.HasLoader(root);
        bool bep = Directory.Exists(Path.Combine(root, "BepInEx"));
        bool qmod = Directory.Exists(Path.Combine(root, "QMods")) ||
            FindFilesSafe(Path.Combine(root, "BepInEx"), "QModInstaller.dll").Any();
        bool proxy = Exists(Path.Combine(root, "winhttp.dll"));
        bool doorstop = DoorstopFiles.Any(file => Exists(Path.Combine(root, file)));
        bool conflict = bep || qmod || doorstop;
        long build = SubnauticaBuildIdentityResolver.TryDetect(root, out var detected, out _)
            ? detected!.ManifestId : 0;

        var installed = SnsrModCatalog.ReadInstalled(root).ToList();
        if (qmod) installed.AddRange(ReadQMods(root));
        else if (bep) installed.AddRange(ReadBepInExPlugins(root));
        installed.AddRange(Directory.GetDirectories(root)
            .Where(path => !VanillaRootFolders.Contains(Path.GetFileName(path)))
            .Where(path => !new[] { "BepInEx", "QMods", "Mods" }.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            .Select(path => new InstalledModItem("folder:" + path, ModItemKind.UnknownFolder, Path.GetFileName(path),
                "Unknown", "Unknown", "Non-standard folder in the game installation.", path)));

        var loaders = new List<ModLoaderItem>();
        if (qmod)
            loaders.Add(new(QModManagerId, "QModManager", "Subnautica Modding", ReadQModManagerVersion(root),
                "Legacy QMod loader.", true, false, ""));
        else if (bep || !snsr)
            loaders.Add(new(BepInExId, "BepInEx", "BepInEx Team",
                bep ? ReadAssemblyVersion(Path.Combine(root, "BepInEx", "core", "BepInEx.dll")) : "5.4.23.5",
                "Windows x64 BepInEx 5.", bep, !proxy && !conflict, "Remove the existing loader or proxy first."));

        bool supported = SnsrModCatalog.SupportsLoader(build);
        loaders.Add(new(SnsrModCatalog.LoaderId, "SNSRModLoader", "ItsFrostiSR",
            snsr ? ReadAssemblyVersion(Path.Combine(root, SnsrModCatalog.LoaderAssembly)) : "Latest",
            "Mod Loader for Subnautica 1, Versions September 2018, December 2021, March 2023 and October 2025, specifically built for speedrun mods and its leaderboard.", snsr, supported && !proxy && !conflict,
            supported ? "Remove the existing loader or proxy first." : "Requires September 2018, December 2021, March 2023 or October 2025."));
        bool workingLoader = snsr && !conflict && SnsrModCatalog.HasRuntime(root);
        var available = SnsrModCatalog.Mods
            .Where(mod => snsr && mod.SupportsBuild(build))
            .Where(mod => !installed.Any(item => string.Equals(item.PluginId, mod.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(mod =>
            {
                string reason = !workingLoader ? "Requires a working SNSRModLoader installation."
                    : Exists(Path.Combine(root, "Mods", mod.Asset)) ? "A file already uses this mod's DLL name." : "";
                return new ModLoaderItem(mod.Id, mod.Name, mod.Author, "Latest", mod.Description, false,
                    reason.Length == 0, reason);
            }).ToArray();

        bool unknown = doorstop || proxy || installed.Count != 0;
        var environment = snsr ? SubnauticaModEnvironment.SnsrModLoader : qmod ? SubnauticaModEnvironment.QModManager
            : bep ? SubnauticaModEnvironment.BepInEx : unknown ? SubnauticaModEnvironment.Unknown : SubnauticaModEnvironment.Vanilla;
        string status = environment switch
        {
            SubnauticaModEnvironment.SnsrModLoader => "Modded - SNSRModLoader",
            SubnauticaModEnvironment.QModManager => "Modded - QModManager",
            SubnauticaModEnvironment.BepInEx => "Modded - BepInEx",
            SubnauticaModEnvironment.Unknown => "Modded - manual mod files detected",
            _ => "Vanilla - no mod loader or mod files detected"
        };
        string warning = snsr && conflict ? "SNSRModLoader and another loader were detected. Remove the conflicting loader."
            : snsr && !workingLoader ? "SNSRModLoader is incomplete or its proxy has been replaced." : "";
        return new(root, environment, status, installed, available, loaders, bep, qmod, snsr, unknown,
            warning, Path.Combine(root, "BepInEx", "plugins"));
    }

    public async Task InstallAsync(string id, LauncherVersion version, IProgress<string>? progress = null, CancellationToken token = default)
    {
        ModInstallationSnapshot snapshot = await ScanAsync(version, token).ConfigureAwait(false);
        var item = snapshot.Loaders.Concat(snapshot.AvailableMods).FirstOrDefault(candidate => candidate.Id == id);
        if (item is null || item.IsInstalled)
            throw new InvalidOperationException("This package is already installed or unavailable.");
        if (!item.CanInstall) throw new InvalidOperationException(item.UnavailableReason);

        string staging = Path.Combine(Path.GetTempPath(), "SubnauticaLauncher", "mods", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            progress?.Report($"Downloading {item.Name}...");
            var mod = SnsrModCatalog.Mods.FirstOrDefault(candidate => candidate.Id == id);
            if (mod is not null)
            {
                string dll = Path.Combine(staging, mod.Asset);
                await DownloadModAsync(mod, snapshot.GameFolder, dll, token).ConfigureAwait(false);
                EnsureInstallTarget(version);
                string modDirectory = Path.Combine(snapshot.GameFolder, "Mods");
                CheckPathForLinks(modDirectory, snapshot.GameFolder);
                CopyNewFiles(staging, modDirectory);
            }
            else
            {
                string archive = Path.Combine(staging, "package.zip");
                string extraction = Path.Combine(staging, "extract");
                bool snsr = id == SnsrModCatalog.LoaderId;
                string url = snsr
                    ? await GetAssetAsync("SNSRModLoader", name => name.StartsWith("SNSRModLoader-", StringComparison.Ordinal) &&
                        name.EndsWith("-win-x64.zip", StringComparison.Ordinal), token).ConfigureAwait(false)
                    : "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip";
                await DownloadAsync(url, archive, token).ConfigureAwait(false);
                ZipFile.ExtractToDirectory(archive, extraction);
                string[] required = snsr
                    ? [SnsrModCatalog.LoaderAssembly, SnsrModCatalog.ProxyHashFile, "winhttp.dll"]
                    : ["BepInEx", "winhttp.dll", "doorstop_config.ini"];
                string content = ResolveContentRoot(extraction, required);
                ValidateRequiredPaths(content, required, item.Name);
                if (snsr && !SnsrModCatalog.HasRuntime(content))
                    throw new InvalidDataException("The release is missing loader files or has an invalid proxy checksum.");
                EnsureInstallTarget(version);
                CopyNewFiles(content, snapshot.GameFolder, snsr
                    ? path => path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith(@"Mods\Loader\", StringComparison.OrdinalIgnoreCase)
                    : null);
            }
            progress?.Report($"{item.Name} installed.");
        }
        finally { TryDeleteDirectory(staging); }
    }

    private static void EnsureInstallTarget(LauncherVersion version)
    {
        if (!LauncherVersionStore.IsAvailable(version))
            throw new IOException("The selected game's Version.info no longer matches this installation.");
    }

    private static async Task DownloadModAsync(SnsrModCatalog.Mod mod, string gameFolder, string destination, CancellationToken token)
    {
        XElement manifest = XElement.Parse(await Http.GetStringAsync(mod.ManifestUrl, token).ConfigureAwait(false));
        if (!SubnauticaBuildIdentityResolver.TryDetect(gameFolder, out var build, out _))
            throw new InvalidOperationException("Could not identify the selected game's build.");
        var target = mod.CompatibleBuilds.FirstOrDefault(candidate => candidate.ManifestId == build!.ManifestId);
        string loaderVersion = ReadAssemblyVersion(Path.Combine(gameFolder, SnsrModCatalog.LoaderAssembly));
        if (manifest.Name != "modUpdate" || (string?)manifest.Attribute("schemaVersion") != "1" ||
            (string?)manifest.Attribute("id") != mod.Id ||
            !Version.TryParse((string?)manifest.Attribute("version"), out var packageVersion) ||
            !Version.TryParse((string?)manifest.Attribute("minimumLoaderVersion"), out var minimumLoader))
            throw new InvalidDataException("The mod release manifest is invalid.");
        if (target is null || !manifest.Elements("target").Any(element => (string?)element.Attribute("version") ==
                target.Name.Replace(" ", "", StringComparison.Ordinal)))
            throw new InvalidOperationException("This release does not support the selected game build.");
        if (!Version.TryParse(loaderVersion, out var installedLoader) || installedLoader < minimumLoader)
            throw new InvalidOperationException($"{mod.Name} requires SNSRModLoader {minimumLoader} or later.");

        string? checksum = (string?)manifest.Attribute("sha256");
        if (checksum is null || checksum.Length != 64 || !checksum.All(Uri.IsHexDigit) ||
            !Uri.TryCreate((string?)manifest.Attribute("url"), UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" ||
            !url.AbsolutePath.EndsWith("/" + mod.Asset, StringComparison.Ordinal))
            throw new InvalidDataException("The mod release manifest does not contain a valid DLL download and checksum.");
        await DownloadAsync(url.AbsoluteUri, destination, token).ConfigureAwait(false);
        await using (var file = File.OpenRead(destination))
        {
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (!string.Equals(hash, checksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The mod download does not match the published checksum.");
        }
        var metadata = SnsrModCatalog.ReadMetadata(destination);
        if (metadata?.Id != mod.Id || !Version.TryParse(metadata.Version, out var dllVersion) ||
            dllVersion != packageVersion)
            throw new InvalidDataException("The release DLL does not match its published plugin ID and version.");
    }

    private static async Task<string> GetAssetAsync(string repository, Func<string, bool> matches, CancellationToken token)
    {
        using var release = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://api.github.com/repos/ItsFrostyYo/{repository}/releases/latest", token).ConfigureAwait(false));
        foreach (var asset in release.RootElement.GetProperty("assets").EnumerateArray())
            if (matches(asset.GetProperty("name").GetString() ?? ""))
                return asset.GetProperty("browser_download_url").GetString()!;
        throw new InvalidDataException($"The latest {repository} release is missing its install asset.");
    }

    public void RemoveInstalledMod(ModInstallationSnapshot snapshot, string itemId)
    {
        InstalledModItem item = snapshot.InstalledMods.FirstOrDefault(candidate => candidate.Id == itemId)
            ?? throw new InvalidOperationException("The selected installed mod could no longer be found.");
        DeleteWithinGameFolder(snapshot.GameFolder, item.RemovalPath);
    }

    public void RemoveLoader(ModInstallationSnapshot snapshot, string loaderId)
    {
        string root = snapshot.GameFolder;
        switch (loaderId)
        {
            case SnsrModCatalog.LoaderId when snapshot.HasSnsrModLoader && SnsrModCatalog.HasLoader(root):
                RemoveSnsrLoader(root);
                break;
            case QModManagerId when snapshot.HasQModManager:
                DeleteRelativeTargets(root, ["QMods"]);
                goto case BepInExId;
            case BepInExId:
                if (!snapshot.HasSnsrModLoader) DeleteRelativeTargets(root, ["winhttp.dll"]);
                DeleteRelativeTargets(root, ["BepInEx", .. DoorstopFiles]);
                break;
            default:
                throw new InvalidOperationException("That mod loader is not installed.");
        }
    }

    private static void RemoveSnsrLoader(string root)
    {
        string mods = Path.Combine(root, "Mods");
        string proxy = Path.Combine(root, "winhttp.dll");
        CheckPathForLinks(mods, root);
        CheckPathForLinks(proxy, root);

        bool competingLoader = Directory.Exists(Path.Combine(root, "BepInEx")) ||
            Directory.Exists(Path.Combine(root, "QMods")) ||
            DoorstopFiles.Any(file => File.Exists(Path.Combine(root, file)));
        // Older or damaged SNSR installs can have a missing or stale proxy checksum.
        if (competingLoader && File.Exists(proxy) && !SnsrModCatalog.OwnsProxy(root))
            throw new InvalidOperationException("Another mod loader may own winhttp.dll. Remove the conflicting loader first.");

        DeleteRelativeTargets(root, ["winhttp.dll", "Mods"]);
    }

    public static void OpenBepInExPluginsFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    private static IEnumerable<InstalledModItem> ReadBepInExPlugins(string gameFolder)
    {
        string pluginRoot = Path.Combine(gameFolder, "BepInEx", "plugins");
        if (!Directory.Exists(pluginRoot)) yield break;

        foreach (string directory in Directory.GetDirectories(pluginRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string[] assemblies = FindFilesSafe(directory, "*.dll").ToArray();
            string metadataAssembly = assemblies.FirstOrDefault() ?? string.Empty;
            yield return CreateAssemblyModItem(
                "bepinex-folder:" + directory,
                ModItemKind.BepInExPlugin,
                Path.GetFileName(directory),
                metadataAssembly,
                directory);
        }

        foreach (string assembly in Directory.GetFiles(pluginRoot, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            yield return CreateAssemblyModItem(
                "bepinex-file:" + assembly,
                ModItemKind.BepInExPlugin,
                Path.GetFileNameWithoutExtension(assembly),
                assembly,
                assembly);
        }
    }

    private static IEnumerable<InstalledModItem> ReadQMods(string gameFolder)
    {
        string qmodsRoot = Path.Combine(gameFolder, "QMods");
        if (!Directory.Exists(qmodsRoot)) yield break;

        foreach (string directory in Directory.GetDirectories(qmodsRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string fallbackName = Path.GetFileName(directory);
            string manifestPath = Path.Combine(directory, "mod.json");
            QModManifest? manifest = null;
            try
            {
                if (File.Exists(manifestPath))
                    manifest = JsonSerializer.Deserialize<QModManifest>(File.ReadAllText(manifestPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch
            {
                // Malformed third-party metadata should not hide an installed mod.
            }

            yield return new InstalledModItem(
                "qmod:" + directory,
                ModItemKind.QMod,
                FirstNonEmpty(manifest?.DisplayName, manifest?.Id, fallbackName),
                FirstNonEmpty(manifest?.Author, "Unknown"),
                FirstNonEmpty(manifest?.Version, "Unknown"),
                FirstNonEmpty(manifest?.Description, "Legacy QMod installed in the QMods folder."),
                directory);
        }
    }

    private static InstalledModItem CreateAssemblyModItem(string id, ModItemKind kind, string fallbackName, string assemblyPath, string removalPath)
    {
        FileVersionInfo? info = null;
        try { if (File.Exists(assemblyPath)) info = FileVersionInfo.GetVersionInfo(assemblyPath); } catch { }
        return new InstalledModItem(
            id,
            kind,
            FirstNonEmpty(info?.ProductName, info?.FileDescription, fallbackName),
            FirstNonEmpty(info?.CompanyName, "Unknown"),
            FirstNonEmpty(info?.ProductVersion, info?.FileVersion, ReadAssemblyVersion(assemblyPath)),
            FirstNonEmpty(info?.Comments, info?.FileDescription, "BepInEx plugin detected from its installed assembly."),
            removalPath);
    }

    private static async Task DownloadAsync(string url, string destination, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream target = File.Create(destination);
        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private static string ResolveContentRoot(string extractionRoot, IReadOnlyList<string> requiredPaths)
    {
        if (requiredPaths.All(path => Exists(Path.Combine(extractionRoot, path)))) return extractionRoot;
        string[] directories = Directory.GetDirectories(extractionRoot);
        return directories.Length == 1 && requiredPaths.All(path => Exists(Path.Combine(directories[0], path)))
            ? directories[0]
            : extractionRoot;
    }

    private static void ValidateRequiredPaths(string root, IReadOnlyList<string> requiredPaths, string packageName)
    {
        string? missing = requiredPaths.FirstOrDefault(path => !Exists(Path.Combine(root, path)));
        if (missing is not null) throw new InvalidDataException($"The downloaded {packageName} package is missing '{missing}'.");
    }

    private static void CopyNewFiles(string source, string destination, Func<string, bool>? include = null)
    {
        string[] paths = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file))
            .Where(path => include is null || include(path))
            .OrderBy(path => path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (string path in paths)
        {
            string target = Path.Combine(destination, path);
            CheckPathForLinks(target, destination);
            if (Exists(target))
                throw new IOException($"A game file already exists at '{path}'.");
        }

        var created = new List<string>();
        try
        {
            foreach (string path in paths)
            {
                string target = Path.Combine(destination, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = File.OpenRead(Path.Combine(source, path));
                using var output = new FileStream(target, FileMode.CreateNew);
                created.Add(target);
                input.CopyTo(output);
            }
        }
        catch
        {
            foreach (string target in created)
                try { File.Delete(target); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void DeleteRelativeTargets(string gameFolder, IEnumerable<string> relativeTargets)
    {
        foreach (string relative in relativeTargets)
            DeleteWithinGameFolder(gameFolder, Path.Combine(gameFolder, relative));
    }

    private static void DeleteWithinGameFolder(string gameFolder, string target)
    {
        string root = Path.GetFullPath(gameFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullTarget = Path.GetFullPath(target);
        if (!fullTarget.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to remove a path outside the selected Subnautica installation.");
        CheckPathForLinks(fullTarget, root.TrimEnd(Path.DirectorySeparatorChar));
        if (Directory.Exists(fullTarget)) Directory.Delete(fullTarget, recursive: true);
        else if (File.Exists(fullTarget)) File.Delete(fullTarget);
    }

    private static void CheckPathForLinks(string path, string root)
    {
        for (string? current = path; current is not null &&
            !string.Equals(current, root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current))
        {
            if (Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to modify a redirected mod path: {current}");
        }
    }

    private static string ReadQModManagerVersion(string gameFolder)
    {
        string assembly = FindFilesSafe(Path.Combine(gameFolder, "BepInEx"), "QModInstaller.dll").FirstOrDefault() ?? string.Empty;
        return ReadAssemblyVersion(assembly);
    }

    private static string ReadAssemblyVersion(string path)
    {
        if (!File.Exists(path)) return "Unknown";
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return NormalizeVersionLabel(FirstNonEmpty(info.ProductVersion, info.FileVersion, "Unknown"));
        }
        catch { return "Unknown"; }
    }

    private static string NormalizeVersionLabel(string value)
    {
        int metadata = value.IndexOf('+');
        return metadata > 0 ? value[..metadata] : value;
    }

    private static IEnumerable<string> FindFilesSafe(string root, string pattern)
    {
        if (!Directory.Exists(root)) return [];
        try { return Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
        catch { return []; }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "Unknown";

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SubnauticaLauncher-ModManager");
        return client;
    }

    private sealed class QModManifest
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
    }
}
