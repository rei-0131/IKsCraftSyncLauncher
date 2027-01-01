using System.Text.Json.Serialization;
using IKsCraftSyncLauncher.Services;

namespace IKsCraftSyncLauncher.Models;

public sealed class ModHistory
{
    [JsonRequired] public int Schema { get; set; } = 1;
    [JsonRequired] public Dictionary<string, PlayedMod> Mods { get; set; } = new();
    [JsonRequired] public List<PackSnapshot> History { get; set; } = [];

    public IEnumerable<PackSnapshot> Revisions(string pack) =>
        History.Where(s => s.Pack.Equals(pack, StringComparison.OrdinalIgnoreCase)).Reverse();

    public bool Import(ScannedPack pack)
    {
        var last = Revisions(pack.Name).FirstOrDefault();
        var files = new List<PlayedFile>();
        foreach (var jar in pack.Jars)
        {
            if (!Mods.TryGetValue(jar.File.Id, out var mod))
                Mods[jar.File.Id] = jar.Info;
            else if (!mod.Edited)
                mod.Enrich(jar.Info);

            var file = jar.File;
            // Repeating a scan offline must not invent a version change.
            var prior = last?.Files.FirstOrDefault(f => f.Id == file.Id && f.Hash == file.Hash);
            if (prior != null)
            {
                if (file.Version == "不明") file = file with { Version = prior.Version };
                if (file.Side == ModSide.Unknown) file = file with { Side = prior.Side };
            }
            files.Add(file);
        }

        var snapshot = new PackSnapshot(last?.Pack ?? pack.Name, DateTimeOffset.UtcNow,
            Clean(pack.Minecraft), Clean(pack.Loader), pack.LoaderVersion.Trim(),
            files.OrderBy(f => f.Id, StringComparer.Ordinal).ThenBy(f => f.Jar, StringComparer.Ordinal).ToList());
        if (last != null && last.Minecraft == snapshot.Minecraft && last.Loader == snapshot.Loader &&
            last.LoaderVersion == snapshot.LoaderVersion && last.Files.Count == snapshot.Files.Count &&
            last.Files.Zip(snapshot.Files).All(pair => pair.First with { Side = pair.Second.Side } == pair.Second))
        {
            for (int i = 0; i < snapshot.Files.Count; i++) last.Files[i] = snapshot.Files[i];
            return false;
        }
        History.Add(snapshot);
        return true;

        static string Clean(string text) => string.IsNullOrWhiteSpace(text) ? "不明" : text.Trim();
    }
}

public sealed class PlayedMod
{
    public string Name { get; set; } = "";
    public string Authors { get; set; } = "";
    public string Description { get; set; } = "";
    public string JapaneseDescription { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Modrinth { get; set; } = "";
    public string CurseForge { get; set; } = "";
    public List<string> Categories { get; set; } = [];
    public string Notes { get; set; } = "";
    public bool Favorite { get; set; }
    public bool Edited { get; set; }

    public void Enrich(PlayedMod other)
    {
        if (other.Modrinth.Length > 0 || other.CurseForge.Length > 0) Name = other.Name;
        if (Authors.Length == 0) Authors = other.Authors;
        if (Description.Length == 0) Description = other.Description;
        if (Icon.Length == 0) Icon = other.Icon;
        if (Modrinth.Length == 0) Modrinth = other.Modrinth;
        if (CurseForge.Length == 0) CurseForge = other.CurseForge;
        Categories = Categories.Union(other.Categories).ToList();
    }
}

public sealed record PlayedFile(string Id, string Version, string Jar, string Hash)
{
    public string? Compatibility { get; init; }
    public ModSide Side { get; init; }
}
public sealed record PackSnapshot(string Pack, DateTimeOffset Imported, string Minecraft,
    string Loader, string LoaderVersion, List<PlayedFile> Files)
{
    [JsonIgnore] public string EnvironmentLabel => $"MC {Minecraft}  ·  {Loader} {LoaderVersion}".TrimEnd();
}

public sealed class ScannedPack(string name)
{
    public string Name { get; } = name;
    public string Minecraft { get; set; } = "";
    public string Loader { get; set; } = "";
    public string LoaderVersion { get; set; } = "";
    public List<ScannedMod> Jars { get; } = [];
    public int Count => Jars.Count;
    public List<string> Warnings { get; } = [];
}

public sealed class ScannedMod(PlayedFile file, PlayedMod info, string loader, uint? fingerprint)
{
    public string Project { get; set; } = "";
    public string Release { get; set; } = "";
    public string[] Games { get; set; } = [];
    public string[] Loaders { get; set; } = [];
    public List<BuildDependency> Dependencies { get; } = [];
    public PlayedFile File { get; set; } = file;
    public PlayedMod Info { get; } = info;
    public string Loader { get; } = loader;
    public uint? Fingerprint { get; } = fingerprint;
}
