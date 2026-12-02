using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PzServerUi.Application;

if (args.Contains("--cachedir-argv-probe"))
{
    File.WriteAllLines("argv.txt", args);
    return;
}

if (args is ["zombie.network.GameServer", "-servername", _, "--external-discovery-fixture", var release])
{
    var lifetime = Stopwatch.StartNew();
    while (!File.Exists(release) && lifetime.Elapsed < TimeSpan.FromSeconds(30))
        await Task.Delay(50);
    return;
}

using var sandbox = new TestDirectory();
var externalPresentation = OverviewQueries.Describe(ServerSessionStatus.Stopped, ExternalServerStatus.ProcessObserved, true);
Check(externalPresentation.Tone == StatusTone.Attention && externalPresentation.StopHint is not null
    && externalPresentation.Detail.Contains("Готовность не подтверждена"),
    "An external process is not ready and has a stop explanation.");
var runningPresentation = OverviewQueries.Describe(ServerSessionStatus.Running, ExternalServerStatus.Ambiguous, true);
Check(runningPresentation.Tone == StatusTone.Ready && runningPresentation.StopHint is null,
    "A confirmed owned session takes precedence over external observations.");
Check(OverviewQueries.Matches("Bravo", " bRa ") && !OverviewQueries.Matches("alpha", "bRa"),
    "Profile and mod search ignores case and surrounding whitespace.");
const string overviewLog = "LOG  : Network > Boot\r\nWARN : Lua > missing mod\r\nERROR: Lua > Missing entry\r\nstack: details";
Check(OverviewQueries.FilterLog(overviewLog, null, ConsoleLogLevel.All) == overviewLog,
    "Unfiltered logs must preserve all text.");
Check(OverviewQueries.FilterLog(overviewLog, " MISSING ", ConsoleLogLevel.Warn) == "WARN : Lua > missing mod"
    && OverviewQueries.FilterLog(overviewLog, null, ConsoleLogLevel.Unknown) == "stack: details",
    "Console filters combine known levels and search without assigning a level to unstructured text.");
Console.WriteLine("PASS: overview status and profile, mod and console filters");

Environment.SetEnvironmentVariable("LOCALAPPDATA", sandbox.Path);
var folder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Dedicated Server")).FullName;
File.WriteAllText(Path.Combine(folder, "StartServer64.bat"), "@echo off\r\n");
var selectionFile = Path.Combine(sandbox.Path, "settings", "dedicated-installation.txt");

var selection = new DedicatedServerInstallation(selectionFile);
Check(selection.SavedFolder is null, "A new panel must not start with a selected installation.");
Check(selection.SelectFolder(folder).Accepted, "The folder with the dedicated launcher should be accepted.");
Check(new DedicatedServerInstallation(selectionFile).SavedFolder == folder,
    "A reopened panel must see the accepted installation.");
Console.WriteLine("PASS: accepts and restores a Dedicated Server installation");

var client = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Game client")).FullName;
File.WriteAllText(Path.Combine(client, "ProjectZomboid64.exe"), "");
var rejection = selection.SelectFolder(client);
Check(!rejection.Accepted && !string.IsNullOrWhiteSpace(rejection.Error),
    "A folder containing only the game client must be rejected with an explanation.");
Check(new DedicatedServerInstallation(selectionFile).SavedFolder == folder,
    "Choosing an invalid folder must not replace the saved installation.");
Console.WriteLine("PASS: rejects an invalid folder and keeps the previously saved installation");

foreach (var invalid in new[] { null, "", Path.Combine(sandbox.Path, "Missing folder") })
{
    Check(!selection.SelectFolder(invalid).Accepted, "An empty or missing folder must be rejected.");
    Check(selection.SavedFolder == folder, "An empty or missing folder must not change the selection.");
}
Console.WriteLine("PASS: rejects empty and missing paths");

foreach (var launcher in new[] { "StartServer64_nosteam.bat", "StartServer32.bat" })
{
    var alternative = Directory.CreateDirectory(Path.Combine(sandbox.Path, launcher + " install")).FullName;
    File.WriteAllText(Path.Combine(alternative, launcher), "");
    Check(selection.SelectFolder(alternative).Accepted, $"A folder containing {launcher} must be accepted.");
    Check(new DedicatedServerInstallation(selectionFile).SavedFolder == alternative,
        "Choosing another valid installation must update the saved selection.");
}
Console.WriteLine("PASS: accepts supported alternate launchers and updates the selection");

if (OperatingSystem.IsWindows())
{
    var beforeFailedSave = selection.SavedFolder;
    using (File.Open(selectionFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var failedSave = selection.SelectFolder(folder);
        Check(!failedSave.Accepted && !string.IsNullOrWhiteSpace(failedSave.Error),
            "A locked settings file must produce a save error with an explanation.");
        Check(selection.SavedFolder == beforeFailedSave, "A failed save must preserve the previous choice.");
    }
    Check(!Directory.EnumerateFiles(Path.GetDirectoryName(selectionFile)!, "*.tmp").Any(),
        "A failed save should not leave temporary files in the settings folder.");
    Console.WriteLine("PASS: a locked settings file preserves the previous installation");
}

var data = Path.Combine(sandbox.Path, "Zomboid");
var profiles = new ServerProfiles(data);
profiles.Refresh();
Check(profiles.Items.Count == 0 && profiles.Selected is null, "Missing data should show an empty list.");
Check(!Directory.Exists(data), "Discovery must not create the game's data folder.");

var configDirectory = Directory.CreateDirectory(Path.Combine(data, "Server")).FullName;
profiles.Refresh();
Check(profiles.Items.Count == 0 && profiles.Selected is null, "An empty Server folder should show an empty list.");

var alphaConfig = Path.Combine(configDirectory, "alpha.ini");
var bravoConfig = Path.Combine(configDirectory, "bravo.INI");
File.WriteAllText(alphaConfig, "PublicName=Alpha\n");
File.WriteAllText(bravoConfig, "PublicName=Bravo\n");
File.WriteAllText(Path.Combine(configDirectory, "orphan_SandboxVars.lua"), "");
var world = Directory.CreateDirectory(Path.Combine(data, "Saves", "Multiplayer", "alpha")).FullName;
var worldFile = Path.Combine(world, "map.bin");
File.WriteAllText(worldFile, "world");
var beforeScan = Directory.EnumerateFileSystemEntries(data, "*", SearchOption.AllDirectories).Order().ToArray();

profiles.Refresh();
Check(profiles.Items.Select(profile => profile.Name).SequenceEqual(new[] { "alpha", "bravo" }),
    "All named INI profiles should appear in name order, even without a world.");
Check(profiles.Selected is { Name: "alpha" } && profiles.Selected.WorldPath == world,
    "On opening the panel, details should show the first profile and its existing world.");
profiles.Select("bravo");
Check(profiles.Selected is { Name: "bravo", WorldPath: null } && profiles.Selected.ConfigurationPath == bravoConfig,
    "Selecting another profile must change the details to that profile, without requiring a world.");
profiles.Refresh();
Check(profiles.Selected?.Name == "bravo", "Refreshing should preserve an existing selection.");
Check(Directory.EnumerateFileSystemEntries(data, "*", SearchOption.AllDirectories).Order().SequenceEqual(beforeScan)
    && File.ReadAllText(alphaConfig) == "PublicName=Alpha\n"
    && File.ReadAllText(bravoConfig) == "PublicName=Bravo\n"
    && File.ReadAllText(worldFile) == "world", "Discovery and selection must not modify configs or worlds.");

File.Delete(bravoConfig);
profiles.Refresh();
Check(profiles.Selected?.Name == "alpha", "Refreshing after the selected profile is removed must not keep stale details.");
Console.WriteLine("PASS: discovers named profiles without modifying data and keeps details in sync with selection");

var modProfiles = new ServerProfiles(Path.Combine(sandbox.Path, "Mods fixture"));
Directory.CreateDirectory(modProfiles.ConfigurationDirectory);
var moddedIni = Path.Combine(modProfiles.ConfigurationDirectory, "modded.ini");
var plainIni = Path.Combine(modProfiles.ConfigurationDirectory, "plain.ini");
File.WriteAllText(moddedIni, "# Mods=commented\r\nMods=\\ZedFirst; Alpha Patches;;\\ZedFirst\r\n"
    + "WorkshopItems=0098765;1234;\r\nMap=IgnoreMe\r\n");
File.WriteAllText(plainIni, "Mods= ; ;\n");
var moddedBytes = File.ReadAllBytes(moddedIni);
var plainBytes = File.ReadAllBytes(plainIni);
modProfiles.Refresh();
modProfiles.Select("modded");
var configuredMods = ServerProfileMods.Read(modProfiles.Selected!);
Check(configuredMods.ModIds.SequenceEqual(new[] { @"\ZedFirst", "Alpha Patches", @"\ZedFirst" })
    && configuredMods.WorkshopIds.SequenceEqual(new[] { "0098765", "1234" }),
    "Mod IDs and Workshop IDs must come from separate fields, preserving spelling, duplicates and order.");
modProfiles.Select("plain");
var plainMods = ServerProfileMods.Read(modProfiles.Selected!);
Check(plainMods.ModIds.Count == 0 && plainMods.WorkshopIds.Count == 0,
    "An empty Mods field and an absent WorkshopItems field are both empty, not stale data from another profile.");
Check(File.ReadAllBytes(moddedIni).SequenceEqual(moddedBytes)
    && File.ReadAllBytes(plainIni).SequenceEqual(plainBytes),
    "Viewing mods cannot change a profile's INI.");
File.AppendAllText(plainIni, "Mods=SecondValue\n");
CheckThrows<InvalidDataException>(() => ServerProfileMods.Read(modProfiles.Selected!),
    "Conflicting keys must not be reported as a definitive configured list.");
File.Delete(plainIni);
CheckThrows<FileNotFoundException>(() => ServerProfileMods.Read(modProfiles.Selected!),
    "A deleted INI is an error, not an empty mod list.");
Console.WriteLine("PASS: reads the selected profile's Mod IDs and Workshop IDs without modifying its INI");

var editableModsIni = Path.Combine(modProfiles.ConfigurationDirectory, "editable-mods.ini");
var editableModsProfile = new ServerProfile("editable-mods", editableModsIni, null);
var originalMods = "\uFEFF# Keep this comment\r\nMods = \\First; Alpha Patches;  \r\nPublicName=Untouched\r\n";
File.WriteAllText(editableModsIni, originalMods);
var modEditor = ServerIniSettings.Open(editableModsProfile);
Check(modEditor.AddMod(@" \New Mod ", " 1234567890 "), "Adding a mod and a Workshop item saves the profile.");
var expectedMods = "\uFEFF# Keep this comment\r\nMods = \\First; Alpha Patches;\\New Mod  \r\nPublicName=Untouched\r\nWorkshopItems=1234567890\r\n";
Check(File.ReadAllBytes(editableModsIni).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expectedMods))
    && File.ReadAllBytes(moddedIni).SequenceEqual(moddedBytes),
    "Adding a mod preserves existing ordering, INI formatting, comments and other profiles.");
var newMods = ServerProfileMods.Read(editableModsProfile);
Check(newMods.ModIds.SequenceEqual(new[] { @"\First", "Alpha Patches", @"\New Mod" })
    && newMods.WorkshopIds.SequenceEqual(new[] { "1234567890" }),
    "A saved addition is visible in the configured mod lists.");
Check(!modEditor.AddMod(@"\New Mod", "01234567890") && File.ReadAllText(editableModsIni) == expectedMods[1..],
    "An existing Mod ID and the same numeric Workshop ID are a no-op.");
Check(modEditor.AddMod("Another Mod From Same Item", "1234567890")
    && ServerProfileMods.Read(editableModsProfile).WorkshopIds.SequenceEqual(new[] { "1234567890" }),
    "Another Mod ID can reuse an already configured Workshop item.");
var beforeInvalidMod = File.ReadAllBytes(editableModsIni);
CheckThrows<ArgumentException>(() => modEditor.AddMod("Injected;Second", "123"), "Reject multiple Mod IDs.");
CheckThrows<ArgumentException>(() => modEditor.AddMod("Single", "1a2"), "Reject a nonnumeric Workshop ID.");
CheckThrows<ArgumentException>(() => modEditor.AddMod("Single", "0"), "Reject Workshop ID zero.");
CheckThrows<ArgumentException>(() => modEditor.AddMod("Single\nOther=Value", ""), "Reject an INI line break.");
Check(File.ReadAllBytes(editableModsIni).SequenceEqual(beforeInvalidMod), "Invalid identifiers never change the INI.");
File.AppendAllText(editableModsIni, "# External edit\r\n");
CheckThrows<ProfileConfigurationConflictException>(() => modEditor.AddMod("Local Mod", ""),
    "Adding a mod refuses a stale snapshot even when unrelated INI content changed.");
Check(File.ReadAllBytes(editableModsIni).SequenceEqual(
    beforeInvalidMod.Concat(System.Text.Encoding.UTF8.GetBytes("# External edit\r\n"))),
    "The contents of the external edit must survive the conflict unmodified.");
Check(ServerIniSettings.Open(editableModsProfile).AddMod("Local Mod", "")
    && ServerProfileMods.Read(editableModsProfile).ModIds.Last() == "Local Mod",
    "Reopening the snapshot allows the same submission without a Workshop ID.");
File.WriteAllText(editableModsIni, "# No mod settings yet\n");
Check(ServerIniSettings.Open(editableModsProfile).AddMod("LocalOnly", "")
    && File.ReadAllText(editableModsIni) == "# No mod settings yet\nMods=LocalOnly\n",
    "Adding a local mod creates only the missing Mods key.");
File.WriteAllText(editableModsIni, "WorkshopItems=123\nworkshopitems=456\n");
CheckThrows<ArgumentException>(() => ServerIniSettings.Open(editableModsProfile).AddMod("Do not save", "789"),
    "Do not write either key when the target Workshop setting is ambiguous.");
Check(File.ReadAllText(editableModsIni) == "WorkshopItems=123\nworkshopitems=456\n",
    "Saving both IDs is all or nothing when a target key is ambiguous.");
Console.WriteLine("PASS: adds a Mod ID and optional Workshop ID to the selected profile's INI");

var removalPath = Path.Combine(modProfiles.ConfigurationDirectory, "remove-mods.ini");
var removalProfile = new ServerProfile("remove-mods", removalPath, null);
const string removalIni = "\uFEFF# Keep\r\nMods = \\First; \tKeep;\\First;\\first  \r\n"
    + "WorkshopItems = 11; 22; 33  \r\nPublicName=Keep\r\n";
File.WriteAllText(removalPath, removalIni);
var removal = ServerIniSettings.Open(removalProfile);
Check(removal.RemoveWorkshopItem("22"), "Remove a single Workshop ID from its own field.");
var withoutWorkshop = removalIni.Replace("11; 22; 33", "11; 33");
Check(File.ReadAllBytes(removalPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(withoutWorkshop)),
    "Removing a Workshop item preserves internal IDs, untouched fields and neighbor spelling and order.");
Check(removal.RemoveMod(@"\First"), "Remove the exact ID even if the same ID occurs twice.");
var withoutMod = withoutWorkshop.Replace("\\First; \tKeep;\\First;\\first", "Keep;\\first");
Check(removal.ReadMods().ModIds.SequenceEqual(new[] { "Keep", @"\first" })
    && File.ReadAllBytes(removalPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(withoutMod))
    && File.ReadAllBytes(moddedIni).SequenceEqual(moddedBytes),
    "Remove only exact selected ID matches in the selected profile; case variants and other profiles survive.");
Check(!removal.RemoveMod(@"\First"), "An already absent ID is a no-op.");
File.AppendAllText(removalPath, "# External edit\r\n");
CheckThrows<ProfileConfigurationConflictException>(() => removal.RemoveWorkshopItem("11"),
    "If the file changed since the mod list was opened, do not overwrite it.");
Check(File.ReadAllBytes(removalPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(withoutMod + "# External edit\r\n")),
    "External edit survives a refused removal.");
File.WriteAllText(removalPath, "Mods=Last\r\nWorkshopItems=12\r\n");
var lastMod = ServerIniSettings.Open(removalProfile);
Check(lastMod.RemoveMod("Last") && lastMod.RemoveWorkshopItem("12")
    && File.ReadAllText(removalPath) == "Mods=\r\nWorkshopItems=\r\n",
    "Removing the last item clears the value without deleting the key.");
File.WriteAllText(removalPath, "Mods=Repeated\nmods=Ambiguous\nWorkshopItems=12\n");
CheckThrows<InvalidDataException>(() => ServerIniSettings.Open(removalProfile).ReadMods(),
    "The editable view must not present duplicate or mis-cased keys as unambiguous.");
CheckThrows<ArgumentException>(() => ServerIniSettings.Open(removalProfile).RemoveMod("Repeated"),
    "Do not remove from an ambiguous key.");
Console.WriteLine("PASS: removes only the selected ID, preserves other settings and rejects stale or ambiguous INI");

var basicIni = Path.Combine(modProfiles.ConfigurationDirectory, "settings.ini");
var basicProfile = new ServerProfile("settings", basicIni, null);
var basicText = "\uFEFF# Настройки\r\nPublicName=Keep this\r\nMaxPlayers=0032 \r\nPVP=true\r\n"
    + "DefaultPort = 16261 \r\nPassword=do-not-touch\r\nRCONPort=27015\r\nMods=Extra";
File.WriteAllText(basicIni, basicText);
var basic = BasicServerSettings.Open(basicProfile);
Check(basic is { MaxPlayers: "0032", Pvp: true, DefaultPort: "16261", UdpPort: "16262" },
    "Read the selected profile and use the game default for an omitted port.");
foreach (var invalid in new[] { (0, 16261, 16262), (101, 16261, 16262), (4, 0, 16262),
             (4, 65536, 16262), (4, 16261, 16261) })
    CheckThrows<ArgumentException>(() => basic.Save(invalid.Item1, false, invalid.Item2, invalid.Item3),
        "Invalid limits or game ports must not reach the INI.");
Check(File.ReadAllBytes(basicIni).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(basicText)),
    "Rejecting invalid values does not modify the file.");
Check(basic.Save(32, false, 16361, 16362), "Apply only changed fields, including an omitted field if edited.");
var basicExpected = basicText.Replace("PVP=true", "PVP=false").Replace("16261 ", "16361 ") + "\r\nUDPPort=16362";
Check(File.ReadAllBytes(basicIni).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(basicExpected))
    && File.ReadAllBytes(moddedIni).SequenceEqual(moddedBytes), "Preserve exact unrelated INI bytes and sibling profiles.");
Check(!basic.Save(32, false, 16361, 16362), "Saving unchanged values is a no-op.");
File.AppendAllText(basicIni, "\r\n# changed outside the panel");
CheckThrows<ProfileConfigurationConflictException>(() => basic.Save(40, true, 16361, 16362),
    "Reject a stale save even when an unrelated line changed.");
Check(File.ReadAllText(basicIni).EndsWith("# changed outside the panel", StringComparison.Ordinal),
    "Leave the external edit untouched.");
Check(BasicServerSettings.Open(basicProfile).Save(40, true, 16361, 16362), "Save succeeds after an explicit reload.");
Console.WriteLine("PASS: basic settings edit only requested INI fields, validate ports, and reject stale edits");

var advancedPath = Path.Combine(modProfiles.ConfigurationDirectory, "advanced.ini");
var advancedProfile = new ServerProfile("advanced", advancedPath, null);
const string advancedText = "\uFEFF# Ignored=fake\r\n; IgnoredToo=fake\nPublicName = A world  \r\n"
    + "DefaultPort=16261\r\nPVP=true\r\nPassword=private\r\nDiscordToken=secret\r\nMods=First;Second\r\n"
    + "FutureOption=a=b;c # literal\r\nFutureToken=opaque\r\nDuplicate=1\r\nduplicate=2\r\nrconport=27015";
File.WriteAllText(advancedPath, advancedText);
var advanced = ServerIniSettings.Open(advancedProfile);
var iniFields = advanced.Fields.ToDictionary(field => field.Key);
Check(iniFields["PublicName"].Group == ServerIniGroup.General
    && iniFields["DefaultPort"].Group == ServerIniGroup.Network
    && iniFields["PVP"].Kind == ServerIniKind.Flag
    && iniFields["Password"].Kind == ServerIniKind.Secret && iniFields["FutureToken"].Kind == ServerIniKind.Secret
    && iniFields["Mods"].Group == ServerIniGroup.Mods
    && iniFields["FutureOption"] is { Group: ServerIniGroup.Other, Value: "a=b;c # literal" }
    && iniFields["UDPPort"].Value == "16262" && !iniFields.ContainsKey("Ignored") && !iniFields.ContainsKey("IgnoredToo"),
    "Group known keys, mask secrets, preserve unknown values, and ignore comment lines.");
Check(iniFields["Duplicate"].IsAmbiguous && iniFields["RCONPort"].IsAmbiguous
    && iniFields["Duplicate"].Value == "", "Ambiguous entries never use one occurrence as their apparent value.");
foreach (var (key, value) in new[] { ("Duplicate", "change"), ("RCONPort", "27016"), ("DoesNotExist", "value"),
             ("DefaultPort", "16262"), ("UDPPort", "65536"), ("MaxPlayers", "101"),
             ("PVP", "yes"), ("FutureOption", "x\nPVP=false") })
    CheckThrows<ArgumentException>(() => advanced.Save(new Dictionary<string, string> { [key] = value }),
        $"Reject invalid, unknown, ambiguous or injection edit for {key}.");
Check(File.ReadAllBytes(advancedPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(advancedText)),
    "Rejected edits leave the exact INI bytes unchanged.");
var advancedChanges = new Dictionary<string, string>
{
    ["PublicName"] = "New world", ["FutureOption"] = "new=value;2", ["PVP"] = "FALSE",
    ["DefaultPort"] = "16390", ["UDPPort"] = "16391"
};
Check(advanced.Save(advancedChanges), "Save changes across groups and write a previously missing fallback only when changed.");
var advancedExpected = advancedText.Replace("A world", "New world").Replace("a=b;c # literal", "new=value;2")
    .Replace("PVP=true", "PVP=false").Replace("DefaultPort=16261", "DefaultPort=16390") + "\r\nUDPPort=16391";
Check(File.ReadAllBytes(advancedPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(advancedExpected))
    && File.ReadAllBytes(moddedIni).SequenceEqual(moddedBytes),
    "Retain BOM, mixed newline style, whitespace, unchanged options, and sibling-profile data.");
Check(!advanced.Save(advancedChanges), "Saving the same values again must not rewrite the INI.");
File.AppendAllText(advancedPath, "\r\n# external");
CheckThrows<ProfileConfigurationConflictException>(() => advanced.Save(new Dictionary<string, string> { ["PublicName"] = "Overwrite" }),
    "Reject stale edits after a change anywhere in the snapshot.");
Check(File.ReadAllBytes(advancedPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(advancedExpected + "\r\n# external")),
    "Conflict never overwrites an external edit.");
Console.WriteLine("PASS: grouped INI settings validate edits and preserve unedited bytes and external changes");

var sandboxProfile = profiles.Items.Single(profile => profile.Name == "alpha");
var sandboxPath = Path.Combine(configDirectory, "alpha_SandboxVars.lua");
CheckThrows<FileNotFoundException>(() => SandboxSettings.Open(sandboxProfile),
    "Opening sandbox settings cannot create a missing game file.");
var lua = "\uFEFFSandboxVars = {\r\n"
    + "  VERSION = 6,\r\n"
    + "  -- StarterKit = true (example only)\r\n"
    + "  StarterKit = false, -- keep comment\r\n"
    + "  CharacterFreePoints = 0,\r\n"
    + "  DayLength = 4,\r\n"
    + "  Mod = { StarterKit = false, Text = [=[}, -- DayLength = 5]=] },\r\n"
    + "}\r\n";
File.WriteAllText(sandboxPath, lua);
var sandboxEditor = SandboxSettings.Open(sandboxProfile);
Check(sandboxEditor is { StarterKit: false, CharacterFreePoints: 0, DayLength: 4 }
    && sandboxEditor.DayLengths.Single(option => option.Code == 4).Minutes == 90,
    "Read the selected profile's fields and interpret Build 42 day length.");
Check(sandboxEditor.Save(true, 8, 2), "Save should report an actual change.");
var expectedLua = lua.Replace("StarterKit = false, --", "StarterKit = true, --")
    .Replace("CharacterFreePoints = 0,", "CharacterFreePoints = 8,")
    .Replace("DayLength = 4,", "DayLength = 2,");
Check(File.ReadAllBytes(sandboxPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expectedLua))
    && File.ReadAllText(alphaConfig) == "PublicName=Alpha\n"
    && File.ReadAllText(worldFile) == "world", "Only the three existing value tokens may change.");
Check(!sandboxEditor.Save(true, 8, 2), "Saving identical values is a no-op.");
File.AppendAllText(sandboxPath, "-- external comment\r\n");
CheckThrows<ProfileConfigurationConflictException>(() => sandboxEditor.Save(false, 3, 1),
    "Even an external comment must invalidate a stale edit.");
Check(File.ReadAllBytes(sandboxPath).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expectedLua + "-- external comment\r\n")),
    "Do not overwrite the external edit.");
Console.WriteLine("PASS: sandbox edits preserve surrounding bytes and refuse stale saves");

var legacyLua = lua.Replace("VERSION = 6", "VERSION = 4");
File.WriteAllText(sandboxPath, legacyLua);
var legacyEditor = SandboxSettings.Open(sandboxProfile);
Check(legacyEditor.DayLengths.Single(option => option.Code == 4).Minutes == 120
    && legacyEditor.DayLengths[^1] is { Code: 26, Minutes: 1440 },
    "Do not use the Build 42 day length mapping for a legacy profile.");
CheckThrows<ArgumentOutOfRangeException>(() => legacyEditor.Save(true, 101, 2), "Reject out-of-range points.");
CheckThrows<ArgumentOutOfRangeException>(() => legacyEditor.Save(true, 1, 27), "Reject a day code for a different format.");
if (OperatingSystem.IsWindows())
{
    using (File.Open(sandboxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        CheckThrows<IOException>(() => legacyEditor.Save(true, 1, 2), "Do not overwrite a locked sandbox file.");
    Check(Directory.EnumerateFiles(configDirectory, "alpha_SandboxVars.lua*").Single() == sandboxPath,
        "A blocked save should clean its staging file.");
}
Check(File.ReadAllText(sandboxPath) == legacyLua.TrimStart('\uFEFF'), "Rejected edits must not modify any byte.");
foreach (var invalidLua in new[]
{
    lua.Replace("StarterKit = false,", "StarterKit = false, StarterKit = false,"),
    lua.Replace("DayLength = 4,", "[\"DayLength\"] = 4,"),
    lua + "SandboxVars.StarterKit = true",
})
{
    File.WriteAllText(sandboxPath, invalidLua);
    CheckThrows<InvalidDataException>(() => SandboxSettings.Open(sandboxProfile),
        "Do not edit ambiguous or executable Lua.");
}
Console.WriteLine("PASS: sandbox edits respect legacy duration codes and fail closed on unsafe files");

var launchFolder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Server Install & Tools")).FullName;
var launcherPath = Path.Combine(launchFolder, "StartServer64.bat");
const string forwardingScript = "@echo off\r\n\".\\jre64\\bin\\java.exe\" -Xmx2g zombie.network.GameServer -statistic 0 %1 %2\r\n";
File.WriteAllText(launcherPath, forwardingScript);
var namedConfig = Path.Combine(configDirectory, "Second world.ini");
var fixturePorts = NewUdpPorts();
var alphaSettings = $"PublicName=Alpha\nDefaultPort={fixturePorts[0]}\nUDPPort={fixturePorts[1]}\n";
var namedSettings = $"PublicName=Second\nDefaultPort={fixturePorts[2]}\nUDPPort={fixturePorts[3]}\n";
File.WriteAllText(alphaConfig, alphaSettings);
File.WriteAllText(namedConfig, namedSettings);
profiles.Refresh();
profiles.Select("Second world");
var namedProfile = profiles.Selected!;
var requests = new List<ProcessStartInfo>();
var processes = new List<FakeLaunchProcess>();
var launches = new ServerLaunches(request =>
{
    requests.Add(request);
    var process = new FakeLaunchProcess();
    processes.Add(process);
    return process;
});

Check(launches.Start(launchFolder, namedProfile).Started, "A compatible dedicated launcher should start the selected profile.");
Check(requests.Count == 1 && Path.GetFileName(requests[0].FileName) == "cmd.exe"
    && requests[0].WorkingDirectory == launchFolder
    && requests[0].Arguments == "/d /v:off /c .\\StartServer64.bat -servername \"Second world\"",
    "The exact selected name should be sent to the vendor launcher in the selected installation.");
Check(!launches.Start(launchFolder, namedProfile).Started && requests.Count == 1,
    "Repeating the same launch must not start a second process while the launcher is active.");
profiles.Select("alpha");
Check(launches.Start(launchFolder, profiles.Selected!).Started && requests.Count == 2,
    "A different selected profile must not be blocked by another profile's launch.");
processes[0].HasExited = true;
Check(launches.Start(launchFolder, namedProfile).Started && requests.Count == 3,
    "A profile may launch again once its prior launcher has exited.");
Check(File.ReadAllText(launcherPath) == forwardingScript
    && File.ReadAllText(alphaConfig) == alphaSettings
    && File.ReadAllText(namedConfig) == namedSettings, "Launching must not rewrite scripts or profiles.");
Console.WriteLine("PASS: routes a dedicated launch to the selected profile and prevents duplicate requests");

processes[2].HasExited = true;
File.WriteAllText(launcherPath, forwardingScript.Replace(" %1 %2", ""));
Check(!launches.Start(launchFolder, namedProfile).Started && requests.Count == 3,
    "A launcher that ignores the profile argument must not fall back to the default profile.");
File.WriteAllText(launcherPath, forwardingScript.Replace(" %1 %2", " -servername servertest %1 %2"));
Check(!launches.Start(launchFolder, namedProfile).Started && requests.Count == 3,
    "A launcher with a hard-coded profile must not be started.");
File.WriteAllText(launcherPath, forwardingScript);
var unsafePath = Path.Combine(configDirectory, "risk%TEMP%.ini");
File.WriteAllText(unsafePath, "");
Check(!launches.Start(launchFolder, new ServerProfile("risk%TEMP%", unsafePath, null)).Started && requests.Count == 3,
    "A profile containing cmd expansion characters must not be passed to the shell.");
Check(!launches.Start(null, namedProfile).Started && requests.Count == 3,
    "Without a selected installation, the launch must not choose any fallback executable.");
if (OperatingSystem.IsWindows())
{
    var unc = launches.Start(@"\\example\servers", namedProfile);
    Check(!unc.Started && unc.Message.Contains("сетевому", StringComparison.Ordinal) && requests.Count == 3,
        "A UNC working directory must be rejected before invoking cmd.");
}
Console.WriteLine("PASS: refuses incompatible launchers and unsafe or incomplete requests");

var customData = Path.Combine(sandbox.Path, "Данные сервера PZ");
var customConfigFolder = Directory.CreateDirectory(Path.Combine(customData, "Server")).FullName;
var customWorld = Directory.CreateDirectory(Path.Combine(customData, "Saves", "Multiplayer", namedProfile.Name)).FullName;
var customIni = Path.Combine(customConfigFolder, namedProfile.Name + ".ini");
var customPorts = NewUdpPorts();
var customSettings = $"PublicName=Custom\nDefaultPort={customPorts[0]}\nUDPPort={customPorts[1]}\n";
File.WriteAllText(customIni, customSettings);
var rootSetting = Path.Combine(sandbox.Path, "settings", "server-data-directory.txt");
var dataSelection = new ServerDataDirectory(data, rootSetting);
Check(dataSelection.SelectedFolder == data && dataSelection.Select(customData).Accepted
    && new ServerDataDirectory(data, rootSetting).SelectedFolder == customData,
    "An explicit data directory survives reopening the panel.");
Check(!dataSelection.Select("relative path").Accepted
    && !dataSelection.Select(Path.Combine(sandbox.Path, "unsafe%TEMP%")).Accepted
    && dataSelection.SelectedFolder == customData,
    "Invalid selections preserve the previous setting.");
var customProfiles = new ServerProfiles(dataSelection.SelectedFolder);
customProfiles.Refresh();
var customProfile = customProfiles.Selected!;
Check(customProfile.ConfigurationPath == customIni && customProfile.WorldPath == customWorld,
    "Discovery reads the INI and world from the chosen root.");
var cacheRequests = new List<ProcessStartInfo>();
var rootedLaunches = new ServerLaunches(request =>
{
    cacheRequests.Add(request);
    return new FakeLaunchProcess();
});
Check(!rootedLaunches.Start(launchFolder, namedProfile, customData).Started && cacheRequests.Count == 0,
    "A profile from another data directory must not start with the custom root.");
Check(rootedLaunches.Start(launchFolder, customProfile, customData).Started
    && cacheRequests[0].Arguments.EndsWith($"-servername \"Second world\" \"-cachedir={customData}\"", StringComparison.Ordinal)
    && rootedLaunches.GetStatus(namedProfile) == ServerSessionStatus.NotObserved
    && rootedLaunches.Start(launchFolder, namedProfile).Started
    && !cacheRequests[1].Arguments.Contains("-cachedir", StringComparison.Ordinal),
    "Same-name profiles have independent launches; only the custom profile passes cachedir.");
Check(dataSelection.Select(null).Accepted && new ServerDataDirectory(data, rootSetting).SelectedFolder == data
    && File.ReadAllText(customIni) == customSettings && File.Exists(namedConfig) && Directory.Exists(customWorld)
    && File.ReadAllText(launcherPath) == forwardingScript,
    "Restoring the default does not move server data or change the vendor launcher.");
Console.WriteLine("PASS: persists a custom data root and isolates same-name profiles, launches and worlds");

var portFixtureProcesses = new List<FakeLaunchProcess>();
var portLaunches = new ServerLaunches(_ =>
{
    var process = new FakeLaunchProcess();
    portFixtureProcesses.Add(process);
    return process;
});
var portAlpha = profiles.Items.Single(item => item.Name == "alpha");
var overlappingSettings = $"PublicName=Second\nDefaultPort={fixturePorts[2]}\nUDPPort={fixturePorts[0]}\n";
File.WriteAllText(namedConfig, overlappingSettings);
try
{
    Check(portLaunches.Start(launchFolder, portAlpha).Started, "The first profile must be able to start.");
    var blocked = portLaunches.Start(launchFolder, namedProfile);
    Check(!blocked.Started && blocked.Message.Contains($"UDP {fixturePorts[0]}") && portFixtureProcesses.Count == 1,
        "A second launch must be rejected when its direct port overlaps the first profile's game port before it binds.");
    Check(portLaunches.GetStatus(portAlpha) == ServerSessionStatus.Starting
        && portFixtureProcesses[0].StopRequests == 0 && File.ReadAllText(alphaConfig) == alphaSettings
        && File.ReadAllText(namedConfig) == overlappingSettings,
        "A conflict must not affect the first session or rewrite either settings file.");
    portFixtureProcesses[0].HasExited = true;
    Check(portLaunches.Start(launchFolder, namedProfile).Started, "A confirmed exit must release its planned UDP ports.");
    portFixtureProcesses[1].HasExited = true;

    using var occupied = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var activePort = ((IPEndPoint)occupied.Client.LocalEndPoint!).Port;
    var liveConflict = $"DefaultPort={activePort}\r\nUDPPort={(activePort == fixturePorts[3] ? fixturePorts[2] : fixturePorts[3])}\r\n";
    File.WriteAllText(namedConfig, liveConflict);
    blocked = portLaunches.Start(launchFolder, namedProfile);
    Check(!blocked.Started && blocked.Message.Contains($"UDP {activePort}") && portFixtureProcesses.Count == 2
        && File.ReadAllText(namedConfig) == liveConflict && occupied.Client.IsBound,
        "A real occupied local UDP socket must block launch without changing the settings or the listening application.");

    var invalidSettings = "DefaultPort=0\nUDPPort=70000\n";
    File.WriteAllText(namedConfig, invalidSettings);
    blocked = portLaunches.Start(launchFolder, namedProfile);
    Check(!blocked.Started && blocked.Message.Contains("DefaultPort") && portFixtureProcesses.Count == 2
        && File.ReadAllText(namedConfig) == invalidSettings,
        "An uncheckable dynamic or malformed setting must not be silently replaced or passed to the launcher.");
    File.WriteAllText(namedConfig, $"DefaultPort={fixturePorts[3]}\nUDPPort={fixturePorts[3]}\n");
    blocked = portLaunches.Start(launchFolder, namedProfile);
    Check(!blocked.Started && blocked.Message.Contains($"UDP {fixturePorts[3]}") && portFixtureProcesses.Count == 2,
        "The two game endpoints must not use the same UDP port within one profile.");

    File.WriteAllText(namedConfig, namedSettings);
    File.WriteAllText(launcherPath, forwardingScript.Replace(" %1 %2", " -udpport 12000 %1 %2"));
    blocked = portLaunches.Start(launchFolder, namedProfile);
    Check(!blocked.Started && blocked.Message.Contains("переопределяет") && portFixtureProcesses.Count == 2,
        "Do not promise a verified INI port when the launcher overrides it.");
}
finally
{
    File.WriteAllText(namedConfig, namedSettings);
    File.WriteAllText(launcherPath, forwardingScript);
}
Console.WriteLine("PASS: occupied UDP and in-flight port reservations block launch without changing either profile");

var java = Path.Combine(launchFolder, "jre64", "bin", "java.exe");
var gameClass = "zombie.network.GameServer";
var externalCandidate = new DedicatedProcessCandidate(java,
    [java, "-Xmx2g", "-cp", "server classpath", gameClass, "-servername", "Second world"]);
var external = ExternalServerDiscovery.Match(launchFolder, [externalCandidate,
    new(java, [java, "zombie.gameStates.MainScreenState", gameClass, "-servername", "client"]),
    new(java, [java, gameClass, "-servername", "duplicate-option", "-servername", "second-option"]),
    new(java, [java, "-Duser.home=elsewhere", gameClass, "-servername", "other-user-data"]),
    new(java, [java, gameClass, "-servername", "other-cache", "-cachedir=elsewhere"]),
    new(java, [java, gameClass]),
    new(Path.Combine(sandbox.Path, "unrelated", "jre64", "bin", "java.exe"), externalCandidate.Arguments)]);
Check(external.Count == 1 && external.GetValueOrDefault("second world") == ExternalServerStatus.ProcessObserved,
    "External discovery must match only explicit, unambiguous Dedicated Server profiles from the selected installation.");
Check(ExternalServerDiscovery.Match(launchFolder, [externalCandidate, externalCandidate])
    .GetValueOrDefault("Second world") == ExternalServerStatus.Ambiguous,
    "Two matching processes may not be exposed as a unique session or as a target for stop.");
var cachedCandidate = new DedicatedProcessCandidate(java, [.. externalCandidate.Arguments, $"-cachedir={customData}"]);
Check(ExternalServerDiscovery.Match(launchFolder, [externalCandidate, cachedCandidate], customData)
    .GetValueOrDefault("Second world") == ExternalServerStatus.ProcessObserved
    && ExternalServerDiscovery.Match(launchFolder, [externalCandidate, cachedCandidate], data).Count == 0,
    "An external process must belong to the selected data root, not merely have the same server name.");
Console.WriteLine("PASS: external Dedicated Server discovery does not guess profiles or claim readiness");

if (OperatingSystem.IsWindows())
{
    var cacheProbe = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Installed launcher & tools")).FullName;
    var cacheBin = Directory.CreateDirectory(Path.Combine(cacheProbe, "jre64", "bin")).FullName;
    var testExe = Environment.ProcessPath!;
    File.Copy(testExe, Path.Combine(cacheBin, "java.exe"));
    foreach (var file in Directory.GetFiles(AppContext.BaseDirectory).Where(file => !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        File.Copy(file, Path.Combine(cacheBin, Path.GetFileName(file)));
    var cacheBat = Path.Combine(cacheProbe, "StartServer64.bat");
    var vendorLayout = ("@setlocal enableextensions\r\n@cd /d \"%~dp0\"\r\n"
        + forwardingScript.Replace("@echo off\r\n", "").Replace(" -statistic 0 ", " --cachedir-argv-probe "));
    File.WriteAllText(cacheBat, vendorLayout);
    var realCachedir = new ServerLaunches();
    Check(realCachedir.Start(cacheProbe, customProfile, customData).Started, "Start a real Windows launcher/argv fixture.");
    var argv = Path.Combine(cacheProbe, "argv.txt");
    var cacheTimer = Stopwatch.StartNew();
    while ((!File.Exists(argv) || realCachedir.GetStatus(customProfile) == ServerSessionStatus.Starting)
        && cacheTimer.Elapsed < TimeSpan.FromSeconds(15))
        await Task.Delay(50);
    Check(File.Exists(argv) && File.ReadAllLines(argv).TakeLast(3)
        .SequenceEqual(new[] { "-servername", "Second world", "-cachedir=" + customData })
        && File.ReadAllText(cacheBat) == vendorLayout,
        "Windows stock-style launcher must deliver the exact three Java arguments with Cyrillic and spaces, without editing the original.");
    Console.WriteLine("PASS: real Windows cmd/relay forwards cachedir as one argument using the stock launcher layout");

    var probeDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Argument probe & spaces")).FullName;
    File.WriteAllText(Path.Combine(probeDirectory, "StartServer64.bat"),
        "@echo off\r\necho %~1\r\necho %~2\r\n");
    using var probe = Process.Start(new ProcessStartInfo
    {
        FileName = requests[0].FileName,
        Arguments = requests[0].Arguments,
        WorkingDirectory = probeDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
    }) ?? throw new InvalidOperationException("The Windows argument probe did not start.");
    var received = await probe.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Check(probe.ExitCode == 0 && received.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        .SequenceEqual(new[] { "-servername", "Second world" }),
        "Windows cmd must deliver the full name as one argument, without interpreting the installation path.");
    Console.WriteLine("PASS: Windows batch argument probe preserves a profile name with spaces");

    var fakeInstall = Directory.CreateDirectory(Path.Combine(sandbox.Path, "External process & spaces")).FullName;
    var javaDirectory = Directory.CreateDirectory(Path.Combine(fakeInstall, "jre64", "bin")).FullName;
    foreach (var dependency in Directory.EnumerateFiles(AppContext.BaseDirectory))
        File.Copy(dependency, Path.Combine(javaDirectory, Path.GetFileName(dependency)));
    var fakeJava = Path.Combine(javaDirectory, "java.exe");
    File.Copy(Path.Combine(javaDirectory, "PzServerUi.Application.Tests.exe"), fakeJava);
    var fixtureRelease = Path.Combine(fakeInstall, "exit.flag");
    var candidate = new ProcessStartInfo(fakeJava) { CreateNoWindow = true, UseShellExecute = false };
    foreach (var argument in new[] { gameClass, "-servername", "Second world", "--external-discovery-fixture", fixtureRelease })
        candidate.ArgumentList.Add(argument);
    using var fixture = Process.Start(candidate) ?? throw new InvalidOperationException("The external process fixture did not start.");
    try
    {
        var scanned = await WindowsExternalServers.ScanAsync(fakeInstall);
        if (scanned.Available)
        {
            Check(scanned.GetStatus("Second world") == ExternalServerStatus.ProcessObserved
                && scanned.GetStatus("alpha") == ExternalServerStatus.NotObserved,
                $"Windows must discover only the exact external fixture with a quoted profile; fixture exited: {fixture.HasExited}.");
            Console.WriteLine("PASS: Windows scanner finds a real external fixture without launching or stopping it");
        }
        else
        {
            Console.WriteLine("SKIP: Windows process inventory is unavailable in this environment");
        }
    }
    finally
    {
        File.WriteAllText(fixtureRelease, "");
        await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}

var sessionProcesses = new List<FakeLaunchProcess>();
var sessions = new ServerLaunches(_ =>
{
    var process = new FakeLaunchProcess();
    sessionProcesses.Add(process);
    return process;
});
var alphaProfile = profiles.Items.Single(item => item.Name == "alpha");
Check(sessions.GetStatus(namedProfile) == ServerSessionStatus.NotObserved,
    "An undiscovered session must not be reported as stopped or running.");
Check(sessions.Start(launchFolder, namedProfile).Started, "The first test session should launch.");
Check(sessions.GetStatus(namedProfile) == ServerSessionStatus.Starting,
    "A process existing must not be enough to mark the profile running.");
Check(sessions.Start(launchFolder, alphaProfile).Started, "A second profile should launch independently.");
sessionProcesses[1].ReadinessConfirmed = true;
Check(sessions.GetStatus(alphaProfile) == ServerSessionStatus.Running
    && sessions.GetStatus(namedProfile) == ServerSessionStatus.Starting,
    "A readiness confirmation must apply only to the session it came from.");

sessionProcesses[0].HasExited = true;
Check(sessions.GetStatus(namedProfile) == ServerSessionStatus.StartupFailed,
    "A launcher exit before confirmation must be visible as startup failure.");
sessionProcesses[1].HasExited = true;
Check(sessions.GetStatus(alphaProfile) == ServerSessionStatus.Ended,
    "An already confirmed session should not be reported as a failed startup when its launcher exits.");
Check(sessions.Start(launchFolder, alphaProfile).Started
    && sessions.GetStatus(alphaProfile) == ServerSessionStatus.Starting,
    "A new launch must not inherit readiness from the previous session of the same profile.");
sessionProcesses[2].HasExited = true;
sessionProcesses[2].ReadinessConfirmed = true;
Check(sessions.GetStatus(alphaProfile) == ServerSessionStatus.StartupFailed,
    "A readiness signal must not turn an already exited launcher into a running session.");
Console.WriteLine("PASS: observes startup and exit by session, never borrowing or reusing readiness");

Check(sessions.Start(launchFolder, namedProfile).Started && sessions.Start(launchFolder, alphaProfile).Started,
    "Two independently tracked profiles should start.");
var target = sessionProcesses[^2];
var neighbor = sessionProcesses[^1];
target.ReadinessConfirmed = neighbor.ReadinessConfirmed = true;
Check(sessions.RequestStop(namedProfile).Accepted && target.StopRequests == 1 && neighbor.StopRequests == 0,
    "A graceful stop must be sent only to the selected owned session.");
Check(sessions.GetStatus(namedProfile) == ServerSessionStatus.Stopping
    && sessions.GetStatus(alphaProfile) == ServerSessionStatus.Running
    && !sessions.RequestStop(namedProfile).Accepted && target.StopRequests == 1
    && !sessions.Start(launchFolder, namedProfile).Started,
    "An accepted stop is pending and may not be repeatedly sent while the process is alive.");
target.HasExited = true;
Check(sessions.GetStatus(namedProfile) == ServerSessionStatus.Stopped
    && sessions.GetStatus(alphaProfile) == ServerSessionStatus.Running,
    "A requested stop is confirmed only by the selected process exiting.");
Check(!sessions.RequestStop(namedProfile).Accepted, "An exited process must not receive a stop command.");
Check(sessions.Start(launchFolder, namedProfile).Started
    && sessions.GetStatus(namedProfile) == ServerSessionStatus.Starting,
    "The same profile can restart after confirmed exit without reusing old session state.");
neighbor.ExitConfirmed = false;
Check(sessions.RequestStop(alphaProfile).Accepted, "The second running session should now accept its own request.");
neighbor.HasExited = true;
Check(sessions.GetStatus(alphaProfile) == ServerSessionStatus.StopUnconfirmed
    && !sessions.Start(launchFolder, alphaProfile).Started,
    "Unexpected relay exit must not be called a graceful stop or allow a duplicate start.");
Console.WriteLine("PASS: requests a graceful stop only for the selected session and observes its exit");

var shutdownProcesses = new List<FakeLaunchProcess>();
var shutdown = new ServerLaunches(_ =>
{
    var process = new FakeLaunchProcess();
    shutdownProcesses.Add(process);
    return process;
});
Check(shutdown.Start(launchFolder, namedProfile).Started && shutdown.Start(launchFolder, alphaProfile).Started,
    "Both profiles should start before the application exit test.");
shutdownProcesses[0].ConsoleText = "first startup prompt";
shutdownProcesses[1].ConsoleText = "second startup prompt";
Check(shutdown.ReadConsole(namedProfile) == "first startup prompt"
    && shutdown.ReadConsole(alphaProfile) == "second startup prompt"
    && await shutdown.SendConsoleLineAsync(namedProfile, "startup-response") is null
    && shutdownProcesses[0].Received.SequenceEqual(new[] { "startup-response" })
    && shutdownProcesses[1].Received.Count == 0
    && await shutdown.SendConsoleLineAsync(alphaProfile, "one\ntwo") is not null,
    "The build must route one line only to the selected session, including before readiness.");
shutdownProcesses[0].ReadinessConfirmed = true;
shutdown.RequestShutdownStops();
Check(shutdownProcesses[0].StopRequests == 1 && shutdownProcesses[1].StopRequests == 0
    && shutdown.PendingShutdownProfiles().Count == 2,
    "Shutdown sends quit to ready sessions and waits for starting sessions without entering quit as a password.");
shutdownProcesses[1].ReadinessConfirmed = true;
shutdown.RequestShutdownStops();
Check(shutdownProcesses.All(p => p.StopRequests == 1), "Every owned ready session gets precisely one shutdown request.");
shutdownProcesses[0].HasExited = true;
Check(shutdown.PendingShutdownProfiles().SequenceEqual(new[] { alphaProfile.Name }),
    "The panel must not close while any owned session is still stopping.");
shutdownProcesses[1].HasExited = true;
Check(shutdown.PendingShutdownProfiles().Count == 0, "The panel can close only after both sessions exit.");
Console.WriteLine("PASS: console input is profile-scoped and confirmed app exit waits for all owned sessions");

if (OperatingSystem.IsWindows())
{
    var exitProbeDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Early exit probe")).FullName;
    File.WriteAllText(Path.Combine(exitProbeDirectory, "StartServer64.bat"), "@echo off\r\nexit /b 7\r\n"
        + forwardingScript);
    var windowsSessions = new ServerLaunches();
    Check(windowsSessions.Start(exitProbeDirectory, namedProfile).Started,
        "The harmless Windows launcher fixture should start a cmd process.");
    var timeout = Stopwatch.StartNew();
    while (windowsSessions.GetStatus(namedProfile) == ServerSessionStatus.Starting
        && timeout.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(25);
    Check(windowsSessions.GetStatus(namedProfile) == ServerSessionStatus.StartupFailed,
        "A real cmd exit must be reported as failed startup without ever declaring readiness.");
    Console.WriteLine("PASS: Windows launcher exit is reported without starting a game process");

    var readyProbeDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Readiness probe & spaces")).FullName;
    var generalFile = Path.Combine(readyProbeDirectory, "general.flag");
    var releaseFile = Path.Combine(readyProbeDirectory, "release.flag");
    File.WriteAllText(Path.Combine(readyProbeDirectory, "StartServer64.bat"), ("""
        @echo off
        echo LOG  : General      f:0 st:775,941,047^> *** SERVER STARTED ****
        type nul >general.flag
        "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "$until=[DateTime]::UtcNow.AddSeconds(15); while (!(Test-Path -LiteralPath 'emit.flag') -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 30 }"
        echo LOG  : Network      f:0 st:775,941,047^> *** SERVER STARTED ****
        "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "$until=[DateTime]::UtcNow.AddSeconds(15); while (!(Test-Path -LiteralPath 'release.flag') -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 30 }"
        exit /b 0

        """ + forwardingScript).ReplaceLineEndings("\r\n"));
    Check(windowsSessions.Start(readyProbeDirectory, namedProfile).Started, "The Windows readiness fixture should start.");
    try
    {
        timeout.Restart();
        while (!File.Exists(generalFile) && timeout.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
        Check(File.Exists(generalFile) && windowsSessions.GetStatus(namedProfile) == ServerSessionStatus.Starting,
            "An output line that only resembles the network readiness signal must not mark the session running.");
        File.WriteAllText(Path.Combine(readyProbeDirectory, "emit.flag"), "");
        timeout.Restart();
        while (windowsSessions.GetStatus(namedProfile) == ServerSessionStatus.Starting
            && timeout.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
        Check(windowsSessions.GetStatus(namedProfile) == ServerSessionStatus.Running
            && windowsSessions.GetStatus(alphaProfile) == ServerSessionStatus.NotObserved,
            "The exact Network log signal must mark only the launcher that actually printed it as running.");
    }
    finally
    {
        File.WriteAllText(Path.Combine(readyProbeDirectory, "emit.flag"), "");
        File.WriteAllText(releaseFile, "");
        timeout.Restart();
        while (windowsSessions.GetStatus(namedProfile) is ServerSessionStatus.Starting or ServerSessionStatus.Running
            && timeout.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(25);
    }
    Console.WriteLine("PASS: exact Windows network readiness output belongs only to the launcher that printed it");

    var stopProbeDirectory = Directory.CreateDirectory(Path.Combine(sandbox.Path, "Stop probe & spaces")).FullName;
    string CommandPath(ServerProfile profile) => Path.Combine(stopProbeDirectory, $"{profile.Name}.command.txt");
    string ReleasePath(ServerProfile profile) => Path.Combine(stopProbeDirectory, $"{profile.Name}.exit.flag");
    File.WriteAllText(Path.Combine(stopProbeDirectory, "StartServer64.bat"), ("""
        @echo off
        set "PZ_TEST_PROFILE=%~2"
        "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File .\receive.ps1
        if errorlevel 1 exit /b 1
        pause
        exit /b 0

        """ + forwardingScript).ReplaceLineEndings("\r\n"));
    File.WriteAllText(Path.Combine(stopProbeDirectory, "receive.ps1"), """
        Write-Output "Startup prompt for ${env:PZ_TEST_PROFILE}"
        $stream = [IO.StreamReader]::new([Console]::OpenStandardInput())
        $setup = $stream.ReadLineAsync()
        if (!$setup.Wait(15000) -or $setup.Result -ne "setup ${env:PZ_TEST_PROFILE}") { exit 2 }
        Write-Output 'LOG  : Network      f:0 st:775,941,047> *** SERVER STARTED ****'
        $line = $stream.ReadLineAsync()
        if (!$line.Wait(25000)) { exit 1 }
        $received = Join-Path $PWD "$env:PZ_TEST_PROFILE.command.txt"
        [IO.File]::WriteAllText("$received.tmp", [string]$line.Result)
        [IO.File]::Move("$received.tmp", $received)
        $release = "$env:PZ_TEST_PROFILE.exit.flag"
        $until = [DateTime]::UtcNow.AddSeconds(10)
        while (!(Test-Path -LiteralPath $release) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 25 }
        """);
    var concurrentSessions = new ServerLaunches();
    Check(!concurrentSessions.RequestStop(alphaProfile).Accepted, "An unowned profile must not receive a stop request.");
    try
    {
        Check(concurrentSessions.Start(stopProbeDirectory, namedProfile).Started
            && concurrentSessions.Start(stopProbeDirectory, alphaProfile).Started,
            "Both profiles must launch from the same Windows installation.");
        await WaitUntil(() => concurrentSessions.ReadConsole(namedProfile).Contains($"Startup prompt for {namedProfile.Name}")
            && concurrentSessions.ReadConsole(alphaProfile).Contains($"Startup prompt for {alphaProfile.Name}"),
            "Both headless processes should show their own startup prompt.");
        Check(!concurrentSessions.ReadConsole(namedProfile).Contains($"Startup prompt for {alphaProfile.Name}"),
            "One profile must not show another profile's output.");
        var firstSend = await concurrentSessions.SendConsoleLineAsync(namedProfile, $"setup {namedProfile.Name}");
        var secondSend = await concurrentSessions.SendConsoleLineAsync(alphaProfile, $"setup {alphaProfile.Name}");
        Check(firstSend is null && secondSend is null, $"Headless input was not sent: first={firstSend}, second={secondSend}");
        await WaitUntil(() => concurrentSessions.GetStatus(namedProfile) == ServerSessionStatus.Running
            && concurrentSessions.GetStatus(alphaProfile) == ServerSessionStatus.Running,
            "Both Windows sessions must reach readiness at the same time.");
        Check(concurrentSessions.RequestStop(namedProfile).Accepted, "The selected Windows session should accept a stop.");
        await WaitUntil(() => File.Exists(CommandPath(namedProfile)), "Quit did not reach the selected process.");
        Check(File.ReadAllText(CommandPath(namedProfile)) == "quit"
            && concurrentSessions.GetStatus(namedProfile) == ServerSessionStatus.Stopping
            && concurrentSessions.GetStatus(alphaProfile) == ServerSessionStatus.Running
            && !File.Exists(CommandPath(alphaProfile)),
            "The exact quit command must reach only the selected child while both processes are still alive.");

        File.WriteAllText(ReleasePath(namedProfile), "");
        await WaitUntil(() => concurrentSessions.GetStatus(namedProfile) == ServerSessionStatus.Stopped,
            "The selected launcher should exit even with a trailing PAUSE.");
        Check(concurrentSessions.GetStatus(alphaProfile) == ServerSessionStatus.Running
            && !File.Exists(CommandPath(alphaProfile)), "The other session must still run and not have received a command.");

        concurrentSessions.RequestShutdownStops();
        Check(concurrentSessions.PendingShutdownProfiles().SequenceEqual(new[] { alphaProfile.Name }),
            "Shutdown must wait for the other session to exit.");
        await WaitUntil(() => File.Exists(CommandPath(alphaProfile)), "Quit did not reach the other process.");
        Check(File.ReadAllText(CommandPath(alphaProfile)) == "quit", "The other process received an unexpected command.");
        File.WriteAllText(ReleasePath(alphaProfile), "");
        await WaitUntil(() => concurrentSessions.GetStatus(alphaProfile) == ServerSessionStatus.Stopped,
            "The other launcher should exit after receiving its own quit.");
    }
    finally
    {
        foreach (var profile in new[] { namedProfile, alphaProfile })
        {
            File.WriteAllText(ReleasePath(profile), "");
            concurrentSessions.RequestStop(profile);
        }
        var cleanup = Stopwatch.StartNew();
        while (concurrentSessions.PendingShutdownProfiles().Count > 0
            && cleanup.Elapsed < TimeSpan.FromSeconds(18))
            await Task.Delay(100);
    }
    Console.WriteLine("PASS: two headless Windows sessions accept separate startup input and quit, even with PAUSE");
}

static async Task WaitUntil(Func<bool> condition, string message)
{
    var timeout = Stopwatch.StartNew();
    while (!condition())
    {
        Check(timeout.Elapsed < TimeSpan.FromSeconds(10), message);
        await Task.Delay(25);
    }
}

static int[] NewUdpPorts()
{
    var sockets = new List<UdpClient>();
    try
    {
        for (var i = 0; i < 4; i++)
            sockets.Add(new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)));
        return sockets.Select(socket => ((IPEndPoint)socket.Client.LocalEndPoint!).Port).ToArray();
    }
    finally
    {
        foreach (var socket in sockets)
            socket.Dispose();
    }
}

static void CheckThrows<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class TestDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("pz-installation-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException error)
        {
            // A failing child fixture can retain a log handle briefly. Do not mask
            // the actual assertion failure as a directory cleanup error.
            Console.Error.WriteLine($"Could not clean the temporary fixture directory: {error.Message}");
        }
    }
}

sealed class FakeLaunchProcess : IServerLaunchProcess
{
    public bool HasExited { get; set; }
    public bool ExitConfirmed { get; set; } = true;
    public bool ReadinessConfirmed { get; set; }
    public int StopRequests { get; private set; }
    public string ConsoleText { get; set; } = "";
    public List<string> Received { get; } = [];
    public void RequestGracefulStop() => StopRequests++;
    public string ReadConsoleTail() => ConsoleText;
    public Task SendConsoleLineAsync(string line)
    {
        Received.Add(line);
        return Task.CompletedTask;
    }
    public void Dispose() { }
}
