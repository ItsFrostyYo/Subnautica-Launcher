using System.Globalization;
using System.IO;
using SubnauticaLauncher.Models;

namespace SubnauticaLauncher.Versions;

internal static class InstalledVersionInfo
{
    internal const string FileName = "Version.info";
    private const string Marker = "IsSubnauticaLauncherVersion";
    private static readonly Dictionary<string, long> LegacyDownloads = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Subnautica_Oct2025"] = 4495119477327785570,
        ["Subnautica_Dec2021"] = 455616957047142657,
        ["Subnautica_Sep2018"] = 5196577974721678848,
        ["Subnautica_Aug2025"] = 8427274798903478123,
        ["Subnautica_Mar2023"] = 3638894940716012854,
        ["Subnautica_Dec2022"] = 7985964044056395698,
        ["Subnautica_Apr2021"] = 6416485996936522597,
        ["Subnautica_Aug2020"] = 1908309407776017760,
        ["Subnautica_Jan2020"] = 8054727543627818758,
        ["Subnautica_Dec2019"] = 8843040285246122107,
        ["Subnautica_Nov2019"] = 5751432439227487029,
        ["Subnautica_May2018"] = 4775135007227916113,
        ["Subnautica_Apr2018"] = 4000115425749409787,
        ["Subnautica_Mar2018"] = 6710957958784452942,
        ["Subnautica_Jan2018"] = 3244918507114829941,
        ["Subnautica_Dec2017"] = 9219915328445201166,
        ["Subnautica_Sep2017"] = 3436420285625495570,
        ["Subnautica_Mar2017"] = 3489434290486619086,
        ["Subnautica_Oct2017"] = 6038350512483430267,
        ["Subnautica_Aug2017"] = 7963555839872105964,
        ["Subnautica_Jun2017"] = 5356611662407607386,
        ["Subnautica_Apr2017"] = 4598449459296387424,
        ["Subnautica_Jan2017"] = 6480035690178517809,
        ["Subnautica_Dec2016"] = 6085131123232786834,
        ["Subnautica_Oct2016"] = 4026479156897042751,
        ["Subnautica_Sep2016"] = 1940285088991838678,
        ["Subnautica_Aug2016"] = 8828699716634360096,
        ["Subnautica_Jul2016"] = 6313368048591876057,
        ["Subnautica_Jun2016"] = 75943538358159305,
        ["Subnautica_May2016"] = 4664821317529819372,
        ["Subnautica_Apr2016"] = 2384808563326856020,
        ["Subnautica_Mar2016"] = 7198782486061784410,
        ["Subnautica_Feb2016"] = 7776709715034860738,
        ["Subnautica_Jan2016"] = 1580519701516085427,
        ["Subnautica_Dec2015"] = 1655606525889648403,
        ["Subnautica_Nov2015"] = 8038542029515181440,
        ["Subnautica_Sep2015"] = 6594882437028716016,
        ["Subnautica_Aug2015"] = 6457759372727956870,
        ["Subnautica_Jun2015"] = 8411266954273912076,
        ["Subnautica_May2015"] = 5841781506463269834,
        ["Subnautica_Apr2015"] = 8185928966442498319,
        ["Subnautica_Mar2015"] = 5042398543312946015,
        ["Subnautica_Feb2015"] = 7744883512581895888,
        ["Subnautica_Jan2015"] = 3432814105944994359,
        ["Subnautica_Dec2014"] = 7805288174559162834,
    };

    internal static GameVersionDefinition? ResolveDownload(string id)
    {
        if (LegacyDownloads.TryGetValue(id, out long manifest))
            return GameVersionRegistry.Subnautica.All.FirstOrDefault(build => build.ManifestId == manifest);
        return GameVersionRegistry.Subnautica.All.FirstOrDefault(build =>
            string.Equals(build.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> ReadFields(string path)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadLines(path))
        {
            int separator = line.IndexOf('=');
            if (separator > 0) fields[line[..separator].Trim()] = line[(separator + 1)..];
        }
        return fields;
    }

    internal static LauncherVersion? Read(string folder)
    {
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return null;
        var fields = ReadFields(path);
        string Get(string key, string fallback = "") => fields.GetValueOrDefault(key, fallback);
        if (!bool.TryParse(Get(Marker), out bool managed) || !managed) return null;
        var build = long.TryParse(Get("Manifest"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long manifest)
            ? GameVersionRegistry.Subnautica.All.FirstOrDefault(item => item.ManifestId == manifest)
            : ResolveDownload(Get("OriginalDownload"));
        if (build is null) return null;
        return new LauncherVersion
        {
            InstallationId = Guid.TryParse(Get("InstallationId"), out Guid id) ? id : Guid.Empty,
            GameFolder = folder,
            DisplayName = Get("DisplayName", build.DisplayName),
            FolderName = Get("FolderName", build.Id),
            OriginalVersionId = build.Id,
            OriginalVersionDisplayName = build.DisplayName,
            LaunchOptions = Get("LaunchOptions"),
            IconName = Get("IconName", "Holefish.png")
        };
    }

    internal static void Save(LauncherVersion version)
    {
        var build = ResolveDownload(version.OriginalVersionId)
            ?? throw new InvalidDataException("The selected build is missing from the Subnautica version catalog.");
        string path = Path.Combine(version.GameFolder, FileName);
        var fields = File.Exists(path) ? ReadFields(path) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (version.InstallationId == Guid.Empty) version.InstallationId = Guid.NewGuid();
        fields[Marker] = "true";
        fields["InstallationId"] = version.InstallationId.ToString("D");
        fields["DisplayName"] = version.DisplayName;
        fields["FolderName"] = version.FolderName;
        fields["OriginalDownload"] = LegacyDownloads.FirstOrDefault(item => item.Value == build.ManifestId).Key ?? build.Id;
        fields["Manifest"] = build.ManifestId.ToString(CultureInfo.InvariantCulture);
        fields["LaunchOptions"] = version.LaunchOptions;
        fields["IconName"] = version.IconName;
        fields.Remove("Modded");
        WriteFields(path, fields);
    }

    internal static void RemoveObsoleteModdedField(string folder)
    {
        string path = Path.Combine(folder, FileName);
        var fields = ReadFields(path);
        if (fields.Remove("Modded")) WriteFields(path, fields);
    }

    private static void WriteFields(string path, Dictionary<string, string> fields)
    {
        string temporary = path + ".tmp";
        File.WriteAllLines(temporary, fields.Select(field => field.Key + "=" + field.Value.Replace('\r', ' ').Replace('\n', ' ')));
        File.Move(temporary, path, true);
    }
}
