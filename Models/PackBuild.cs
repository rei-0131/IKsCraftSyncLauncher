using System.IO;
using System.Text.Json.Serialization;
using IKsCraftSyncLauncher.Services;

namespace IKsCraftSyncLauncher.Models;

public sealed class BuildPreferences
{
    public string Root { get; set; } = "";
    public string Template { get; set; } = "";
    public string Dashboard { get; set; } = "http://127.0.0.1:9080";
    public int Retries { get; set; } = 5;
    public List<BuildRecipe> Recipes { get; set; } = [];
    public Dictionary<string, string> SideOverrides { get; set; } = [];
}

public sealed class BuildRecipe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Existing { get; set; } = "";
    public string Base { get; set; } = "";
    public string Minecraft { get; set; } = "1.20.1";
    public string Loader { get; set; } = "Forge";
    public string Version { get; set; } = "47.4.10";
    public int ServerMemory { get; set; } = 16;
    public int ClientMemory { get; set; } = 8;
    public int Port { get; set; } = 25565;
    public bool Waystones { get; set; }
    public bool Utilities { get; set; } = true;
    public bool Performance { get; set; } = true;
    public bool Dependencies { get; set; } = true;
    public string Java { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public Dictionary<string,string> SourceState { get; set; } = [];
    public HashSet<string> ImportedCommonIds { get; set; } = [];
    [JsonIgnore] public string Live => Path.Combine(Base, "Published");
    [JsonIgnore] public string Server => Path.Combine(Live, "Server");
    [JsonIgnore] public string Client => Path.Combine(Live, "Client");
    [JsonIgnore] public string LoaderId => Loader.ToLowerInvariant() + "-" + Version;
    [JsonIgnore] public string Label => Name + "   ·   " + Minecraft + " " + Loader;
    public SharedPack Share(int revision) => new()
    {
        Id = Id, Name = Name, FolderPath = Client, ServerFolderPath = Server, MinecraftVersion = Minecraft,
        LoaderType = Loader, LoaderVersion = Version, AllocatedMemoryGb = ClientMemory, IncludeWaystones = Waystones,
        PackVersion = revision, IsSharing = true
    };
}

public sealed class BuildMod
{
    public string Path { get; init; } = "";
    public string File => System.IO.Path.GetFileName(Path);
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Hash { get; init; } = "";
    public string Version { get; init; } = "";
    public string Mc { get; set; } = "";
    public string Loader { get; set; } = "";
    public string Project { get; set; } = "";
    public string Release { get; set; } = "";
    public string Route { get; set; } = "通常";
    public bool Client { get; set; }
    public bool Server { get; set; }
    public bool ClientAllowed { get; set; } = true;
    public bool ServerAllowed { get; set; } = true;
    public string Side { get; set; } = "";
    public string Played { get; set; } = "";
    public string[] Ids { get; init; } = [];
    public List<BuildDependency> Needs { get; } = [];
    public string Key(BuildRecipe recipe) => $"{recipe.Id}:{Hash}:{recipe.LoaderId}:{recipe.Minecraft}";
}

public record BuildDependency(string Id, string Range = "", string Side = "", string Release = "");

public sealed class BuildDraft(BuildRecipe recipe, string directory)
{
    public BuildRecipe Recipe { get; } = recipe;
    public string Directory { get; } = directory;
    public string Server => Path.Combine(Directory, "Server");
    public string Client => Path.Combine(Directory, "Client");
    public string Trial => Path.Combine(Recipe.Base, "Tests", Path.GetFileName(Directory));
    public List<string> Warnings { get; } = [];
    public Dictionary<ModTarget,HashSet<string>> Exclusions { get; } = new();
    public string TrialProfile => "Test " + Recipe.Name;
    public string TrialClient => Path.Combine(Trial,"Client");
    public string ClientLog => Path.Combine(TrialClient,"logs","latest.log");
    public string TrialVersion => LoaderInfoService.GetLauncherVersionId(Recipe.LoaderId,Recipe.Minecraft);
    public string TrialJava { get; set; } = "";
    public DateTime RegisteredUtc { get; set; }
    public string LaunchMessage { get; set; } = "";
    [JsonIgnore] public Exception? LaunchError { get; set; }
    public bool ServerPassed { get; set; }
    public bool ClientPassed { get; set; }
    public string CheckedHash { get; set; } = "";
    public string ServerState { get; set; } = "";
    public Dictionary<string,string> Routes { get; } = [];
    public List<string> Repairs { get; } = [];
    public bool ModsOnly {get;set;}
    public bool Restored { get; set; }
}
