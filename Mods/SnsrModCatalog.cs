using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace SubnauticaLauncher.Mods;

internal static class SnsrModCatalog
{
    internal const string LoaderId = "snsr-mod-loader";
    internal const string LoaderAssembly = "Mods/Loader/SNSRModLoader.dll";
    internal const string ProxyHashFile = "Mods/Loader/installed-proxy.sha256";
    private static readonly GameBuild September2018 = new(5196577974721678848, "September 2018");
    private static readonly GameBuild December2021 = new(455616957047142657, "December 2021");
    private static readonly GameBuild March2023 = new(3638894940716012854, "March 2023");
    private static readonly GameBuild October2025 = new(4495119477327785570, "October 2025");
    private static readonly GameBuild[] LoaderBuilds = [September2018, December2021, March2023, October2025];

    internal sealed record GameBuild(long ManifestId, string Name);
    internal sealed record Mod(string Id, string Name, string Author, string Description, string ManifestUrl, string Asset,
        IReadOnlyList<GameBuild> CompatibleBuilds)
    {
        internal bool SupportsBuild(long manifest) => CompatibleBuilds.Any(build => build.ManifestId == manifest);
    }
    internal sealed record Metadata(string Id, string Name, string Version);

    internal static IReadOnlyList<Mod> Mods { get; } =
    [
        new("ItsFrosti.OptimizationsMod", "Subnautica Optimizations Mod", "ItsFrostiSR",
            "The Subnautica Optimizations Mod includes Base Asset Bundle Saving to improve load times and prevent QEP Quickdeath lag spikes.", "https://raw.githubusercontent.com/ItsFrostyYo/SubnauticaOptimizationMod/refs/heads/main/dist/mod-update.xml", "SubnauticaOptimizationMod.dll",
            [September2018, December2021]),
        new("ItsFrosti.SpeedrunningMod", "Racing and BetterRNG", "ItsFrostiSR",
            "The Subnautica Speedrunning Mod gives you the ability to do 1v1 races vs friends, practice with filtered seeds, and use BetterRNG for the UCE leaderboard.", "https://raw.githubusercontent.com/ItsFrostyYo/SubnauticaSpeedrunningMod/refs/heads/main/dist/mod-update.xml", "SubnauticaSpeedrunningMod.dll",
            [September2018]),
        new("ItsFrosti.SpeedrunRandomizer", "Speedrun Randomizer Mod", "ItsFrostiSR",
            "The Subnautica Speedrunning Randomzier is a Randomization Mod for the 2018 Version allowing you to speedrun it and has multiple features.", "https://raw.githubusercontent.com/ItsFrostyYo/SubnauticaSpeedrunRandomizer/main/dist/mod-update.xml", "SubnauticaSpeedrunRandomizer.dll",
            [September2018]),
        new("ItsFrosti.SeededMod", "Seeded Mod", "ItsFrostiSR",
            "The Subnautica Seeded Mod changes the game from using Unity Random to be Seed Based for Set Seeds, Random Seeds and using a Filter.", "https://raw.githubusercontent.com/ItsFrostyYo/SubnauticaSeededMod/refs/heads/main/dist/mod-update.xml", "SubnauticaSeededMod.dll",
            [September2018, October2025])
    ];

    internal static bool SupportsLoader(long manifest) =>
        LoaderBuilds.Any(build => build.ManifestId == manifest);

    internal static bool HasLoader(string root) =>
        File.Exists(Path.Combine(root, LoaderAssembly)) ||
        File.Exists(Path.Combine(root, ProxyHashFile));

    internal static bool HasRuntime(string root) =>
        File.Exists(Path.Combine(root, LoaderAssembly)) &&
        File.Exists(Path.Combine(root, "Mods/Loader/SNSRModLoader.Bootstrap.dll")) &&
        File.Exists(Path.Combine(root, "Mods/Loader/SNSRModLoader.Runtime.dll")) &&
        OwnsProxy(root);

    internal static bool OwnsProxy(string root)
    {
        string proxy = Path.Combine(root, "winhttp.dll");
        string marker = Path.Combine(root, ProxyHashFile);
        if (!File.Exists(proxy) || !File.Exists(marker)) return false;
        using var stream = File.OpenRead(proxy);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)),
            File.ReadAllText(marker).Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<InstalledModItem> ReadInstalled(string root)
    {
        string modsFolder = Path.Combine(root, "Mods");
        if (!Directory.Exists(modsFolder)) yield break;
        foreach (string dll in Directory.EnumerateFiles(modsFolder, "*.dll").OrderBy(Path.GetFileName))
        {
            Metadata? metadata = ReadMetadata(dll);
            if (metadata is null) continue;
            Mod? known = Mods.FirstOrDefault(mod => mod.Id == metadata.Id);
            yield return new("snsr:" + dll, ModItemKind.SnsrPlugin, metadata.Name, known?.Author ?? "Unknown",
                metadata.Version, known?.Description ?? "SNSRModLoader plugin.", dll, metadata.Id);
        }
    }

    internal static Metadata? ReadMetadata(string dll)
    {
        try
        {
            using var stream = File.OpenRead(dll);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null;
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            foreach (var attributeHandle in reader.GetTypeDefinition(handle).GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(attributeHandle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
                var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (reader.GetString(type.Namespace) != "SNSRModLoader" ||
                    reader.GetString(type.Name) != "SNSRModLoaderAttribute") continue;

                var value = reader.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1) continue;
                string? id = value.ReadSerializedString();
                string? name = value.ReadSerializedString();
                string? version = value.ReadSerializedString();
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name) &&
                    !name.Any(char.IsControl) && Version.TryParse(version, out _))
                    return new(id, name, version!);
            }
        }
        catch (Exception exception) when (exception is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            // Unreadable files and non-plugin DLLs are ignored.
        }
        return null;
    }
}
