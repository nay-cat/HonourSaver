using System.Diagnostics;
using System.IO;
using System.Text.Json;
using LSLib.LS;
using LSLib.LS.Enums;

namespace HonourSaver;

public record SaveStore(string Name, string Profile, string Story);

public record HonourRun(Guid Id, string Save, string Character, int Level, string Location, TimeSpan Played, DateTime Saved, bool IsLost)
{
    public string Status => IsLost ? "Lost" : "Honour";
    public string SavedText => Saved.ToString("g");
    public string PlayedText => $"{(int)Played.TotalHours} h {Played.Minutes:00} min";
}

public static class HonourRuns
{
    const string LostList = "DisabledSingleSaveSessions";
    const string LostFlag = "DisabledSingleSave";

    public static List<SaveStore> FindStores(string profileDir, string? steamDir)
    {
        var stores = new List<SaveStore> { new("Local", Path.Combine(profileDir, "profile8.lsf"), Path.Combine(profileDir, "Savegames", "Story")) };
        if (steamDir == null || !Directory.Exists(Path.Combine(steamDir, "userdata"))) { return stores; }

        foreach (var account in Directory.GetDirectories(Path.Combine(steamDir, "userdata")))
        {
            var remote = Path.Combine(account, "1086940", "remote");
            if (Directory.Exists(remote))
            {
                stores.Add(new("Steam " + Path.GetFileName(account), Path.Combine(remote, "_PROFILE_Public", "profile8.lsf"), Path.Combine(remote, "_SAVE_Public", "Savegames", "Story")));
            }
        }
        return stores;
    }

    public static (List<HonourRun> Runs, int Unreadable) Load(List<SaveStore> stores)
    {
        var unreadable = new List<string>();
        var lost = stores.SelectMany(s => TryRead(s.Profile, ReadLostIds, unreadable) ?? []).ToHashSet();
        var runs = stores.SelectMany(HonourSaves).Select(s => TryRead(s, ReadSave, unreadable)).OfType<HonourRun>()
            .GroupBy(r => r.Id)
            .Select(g => g.First() with { IsLost = lost.Contains(g.Key) || g.Any(r => r.IsLost) })
            .OrderByDescending(r => r.IsLost).ThenByDescending(r => r.Saved).ToList();
        return (runs, unreadable.Count);
    }

    public static void Restore(Guid id, List<SaveStore> stores, string backupRoot)
    {
        if (IsGameRunning()) { throw new InvalidOperationException("Close Baldur's Gate 3 first."); }

        var backup = Path.Combine(backupRoot, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"));
        var work = Directory.CreateTempSubdirectory("HonourSaver").FullName;
        var changes = new List<(string Target, string Fixed, string Original)>();
        try
        {
            // local last, so it stays the newest copy
            foreach (var store in Enumerable.Reverse(stores))
            {
                if (TryRead(store.Profile, ReadLostIds)?.Contains(id) == true) { Add(store.Profile, target => FixProfile(store.Profile, target, id)); }
                foreach (var save in HonourSaves(store))
                {
                    if (TryRead(save, ReadSave) is { IsLost: true } run && run.Id == id) { Add(save, target => FixSave(save, target)); }
                }

                void Add(string file, Action<string> fix)
                {
                    var name = Path.GetFileName(file);
                    var prepared = Path.Combine(work, $"{changes.Count} {name}");
                    fix(prepared);
                    changes.Add((file, prepared, Path.Combine(backup, store.Name, Path.GetFileName(Path.GetDirectoryName(file))!, name)));
                }
            }
            if (changes.Count == 0) { throw new InvalidOperationException("This run is not lost."); }

            foreach (var (target, _, original) in changes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                File.Copy(target, original);
            }

            try
            {
                foreach (var (target, prepared, _) in changes) File.Copy(prepared, target, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var message = $"{e.Message}\n\nBackup: {backup}";
                foreach (var (target, _, original) in changes)
                {
                    try { File.Copy(original, target, true); }
                    catch (Exception x) when (x is IOException or UnauthorizedAccessException) { message += $"\nNot recovered: {target}"; }
                }
                throw new IOException(message, e);
            }
        }
        finally { Directory.Delete(work, true); }
    }

    public static byte[]? ReadThumbnail(string save)
    {
        using var package = new PackageReader().Read(save);
        var image = package.Files.FirstOrDefault(f => f.Name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase));
        return image == null ? null : Read(image);
    }

    static bool IsGameRunning() => new[] { "bg3", "bg3_dx11" }.Any(name => Process.GetProcessesByName(name).Length > 0);

    static IEnumerable<string> HonourSaves(SaveStore store) => !Directory.Exists(store.Story) ? [] :
        Directory.GetDirectories(store.Story, "*__HonourMode").Select(dir => Path.Combine(dir, "HonourMode.lsv")).Where(File.Exists);

    // a damaged file must not hide the other runs
    static T? TryRead<T>(string path, Func<string, T> read, List<string>? unreadable = null) where T : class
    {
        try { return read(path); }
        catch (Exception) { unreadable?.Add(path); return null; }
    }

    static HonourRun ReadSave(string path)
    {
        using var package = new PackageReader().Read(path);
        var meta = MetaNode(LoadLsf(Read(package.Files.First(f => f.Name == "meta.lsf"))));
        using var info = JsonDocument.Parse(Read(package.Files.First(f => f.Name == "SaveInfo.json")));

        var level = info.RootElement.GetProperty("Active Party").GetProperty("Characters").EnumerateArray()
            .Select(c => c.GetProperty("Level").GetInt32()).DefaultIfEmpty().Max();

        return new(Guid.Parse((string)Value("GameSessionID")), path, (string)Value("LeaderName"), level, LocationName((string)Value("Level")),
            TimeSpan.FromSeconds(Convert.ToInt64(Value("TimeStamp"))), DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(Value("SaveTime"))).LocalDateTime,
            meta.Attributes.TryGetValue(LostFlag, out var flag) && (bool)flag.Value);

        object Value(string name) => meta.Attributes[name].Value;
    }

    static string LocationName(string level) => level.Split('_')[0] switch
    {
        "TUT" => "Prologue",
        "WLD" or "CRE" => "Act 1",
        "SCL" => "Act 2",
        "INT" => "Interlude",
        "BGO" or "CTY" or "IRN" or "END" => "Act 3",
        _ => level
    };

    static HashSet<Guid> ReadLostIds(string profile) =>
        !File.Exists(profile) ? [] : LostNodes(LoadLsf(File.ReadAllBytes(profile))).SelectMany(l => l).Select(LostId).ToHashSet();

    static List<List<Node>> LostNodes(Resource profile) =>
        !profile.Regions["PlayerProfile"].Children.TryGetValue(LostList, out var lists) ? [] :
        lists.Where(l => l.Children.ContainsKey(LostList)).Select(l => l.Children[LostList]).ToList();

    // lsf stores guids byte swapped
    static Guid LostId(Node node) => NodeAttribute.ByteSwapGuid((Guid)node.Attributes["Object"].Value);

    static void FixProfile(string source, string target, Guid id)
    {
        var profile = LoadLsf(File.ReadAllBytes(source));
        foreach (var list in LostNodes(profile)) { list.RemoveAll(node => LostId(node) == id); }
        SaveLsf(profile, target);
        if (ReadLostIds(target).Contains(id)) { throw new InvalidDataException("The profile could not be fixed."); }
    }

    static void FixSave(string source, string target)
    {
        using (var package = new PackageReader().Read(source))
        {
            var build = new PackageBuildData
            {
                Version = (PackageVersion)package.Metadata.Version,
                Flags = package.Metadata.Flags,
                Priority = package.Metadata.Priority,
                Compression = CompressionMethod.Zstd,
                Hash = true
            };
            // the checksum depends on the file order
            foreach (var file in package.Files.OrderBy(f => f.OffsetInFile))
            {
                var data = Read(file);
                if (file.Name == "meta.lsf")
                {
                    var meta = LoadLsf(data);
                    MetaNode(meta).Attributes[LostFlag].Value = false;
                    SaveLsf(meta, target);
                    data = File.ReadAllBytes(target);
                }
                build.Files.Add(PackageBuildInputFile.CreateFromBlob(data, file.Name));
            }
            using var writer = PackageWriterFactory.Create(build, target);
            writer.Write();
        }
        if (ReadSave(target).IsLost) { throw new InvalidDataException("The save could not be fixed."); }
    }

    static Node MetaNode(Resource meta) => meta.Regions["MetaData"].Children["MetaData"][0];

    // CreateContentReader keeps the file open
    static byte[] Read(PackagedFileInfo file)
    {
        using var save = File.OpenRead(file.Package.PackagePath);
        var data = new byte[file.SizeOnDisk];
        save.Position = (long)file.OffsetInFile;
        save.ReadExactly(data);
        return CompressionHelpers.Decompress(data, (int)file.UncompressedSize, file.Flags);
    }

    static Resource LoadLsf(byte[] data) =>
        ResourceUtils.LoadResource(new MemoryStream(data), ResourceFormat.LSF, ResourceLoadParameters.FromGameVersion(Game.BaldursGate3));

    static void SaveLsf(Resource resource, string path) =>
        ResourceUtils.SaveResource(resource, path, ResourceFormat.LSF, ResourceConversionParameters.FromGameVersion(Game.BaldursGate3));
}
