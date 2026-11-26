namespace SubnauticaLauncher.Mods;

public enum SubnauticaModEnvironment
{
    Vanilla,
    Unknown,
    BepInEx,
    QModManager,
    SnsrModLoader
}

public enum ModItemKind
{
    BepInExPlugin,
    QMod,
    UnknownFolder,
    SnsrPlugin
}

public sealed record InstalledModItem(
    string Id,
    ModItemKind Kind,
    string Name,
    string Author,
    string Version,
    string Description,
    string RemovalPath,
    string? PluginId = null);

public sealed record ModLoaderItem(
    string Id,
    string Name,
    string Author,
    string Version,
    string Description,
    bool IsInstalled,
    bool CanInstall,
    string UnavailableReason);

public sealed record ModInstallationSnapshot(
    string GameFolder,
    SubnauticaModEnvironment Environment,
    string Status,
    IReadOnlyList<InstalledModItem> InstalledMods,
    IReadOnlyList<ModLoaderItem> AvailableMods,
    IReadOnlyList<ModLoaderItem> Loaders,
    bool HasBepInEx,
    bool HasQModManager,
    bool HasSnsrModLoader,
    bool HasUnknownModFiles,
    string Warning,
    string BepInExPluginsFolder);
