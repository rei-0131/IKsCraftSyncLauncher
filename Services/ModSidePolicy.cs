using System.IO;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public enum ModTarget { Client, Server }
public enum ModSide { Unknown, ClientOnly, ServerOnly, Both, Conflict, SinglePlayer }

public static class ModSidePolicy
{
    public static string Label(this ModTarget target) => target == ModTarget.Server ? "サーバー" : "クライアント";
    public static string Label(this ModSide side) => side switch
    {
        ModSide.ClientOnly => "クライアント専用",
        ModSide.ServerOnly => "サーバー専用",
        ModSide.Both => "両方に対応",
        ModSide.Conflict => "対応情報が不一致",
        ModSide.SinglePlayer => "シングルプレイ専用",
        _ => "対応先不明"
    };

    public static bool Allows(this ModSide side, ModTarget target) =>
        side == ModSide.Both || side == (target == ModTarget.Server ? ModSide.ServerOnly : ModSide.ClientOnly);

    public static ModSide Combine(ModSide a, ModSide b)
    {
        if (a == b || b == ModSide.Unknown) return a;
        if (a == ModSide.Unknown) return b;
        if (a == ModSide.Both) return b;
        if (b == ModSide.Both) return a;
        return ModSide.Conflict;
    }

    public static ModSide FromMetadata(string environment) => environment.ToLowerInvariant() switch
    {
        "client_only" or "client" => ModSide.ClientOnly,
        "server_only" or "dedicated_server_only" or "server" or "dedicated_server" => ModSide.ServerOnly,
        "singleplayer_only" => ModSide.SinglePlayer,
        "client_and_server" or "client_or_server" or "client_or_server_prefers_both"
            or "client_only_server_optional" or "server_only_client_optional" => ModSide.Both,
        _ => ModSide.Unknown
    };

    public static ModSide FromProject(JsonElement project)
    {
        var environments = project.Field("environment").Items().Select(e => FromMetadata(e.ToString())).Distinct().ToArray();
        if (environments.Length > 1) return ModSide.Unknown;
        var current = environments.Length == 1 ? environments[0] : FromMetadata(project.Text("environment"));
        return (project.Text("client_side"), project.Text("server_side")) switch
        {
            ("unsupported", "unsupported") => ModSide.Conflict,
            (_, "unsupported") => Combine(current, ModSide.ClientOnly),
            ("unsupported", _) => Combine(current, ModSide.ServerOnly),
            ("required" or "optional", "required" or "optional") when current == ModSide.Unknown => ModSide.Both,
            _ => current
        };
    }

    public static void CheckSeparateFolders(string server, IEnumerable<string> clients)
    {
        static string Root(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        string root = Root(server);
        foreach (string client in clients.Where(c => !string.IsNullOrWhiteSpace(c)).Select(Root))
            if (root.StartsWith(client, StringComparison.OrdinalIgnoreCase) || client.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("サーバーとクライアントのフォルダは分けてください。親子関係のフォルダも使用できません。");
    }

    public static void ValidateServerPath(string server, IEnumerable<string> clients)
    {
        if (!Directory.Exists(server)) throw new DirectoryNotFoundException("サーバーフォルダが見つかりません。");
        if (new DirectoryInfo(server).Name.Equals("mods", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("mods を含むサーバーの親フォルダを指定してください。");
        CheckSeparateFolders(server, clients);
        for (var dir = new DirectoryInfo(Path.Combine(server, "mods")); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("リンクを含むサーバーの導入先は使用できません。");
    }

    public const int MaxEntries = 160;
    internal const string GraveStone = "gravestone-mod";
    internal const string GraveStoneProject = "RYtXKJPr";
    internal static bool IsGraveStone(string name) => name == GraveStoneProject ||
        ModJarIdentity.NormalizeModName(name).Equals(GraveStone,StringComparison.OrdinalIgnoreCase);
    private static BasicModEntry GraveStoneEntry() => new() { ModName = GraveStone, Utility = true, Preset = true, Client = true, Server = true };
    private static readonly string[] ClientPerformance =
    [
        "sodium", "embeddium", "entityculling", "moreculling", "immediatelyfast", "badoptimizations",
        "dynamic-fps", "flerovium", "0pack2reload", "gnetum", "fastquit", "fastquit-forge"
    ];
    private static readonly string[] SharedPerformance =
    [
        "ferrite-core", "modernfix", "lithium", "memoryleakfix", "fastevent", "fastfurnace", "fastsuite",
        "fastworkbench", "starlight-forge", "starlight", "scalablelux", "krypton", "krypton-fnp",
        "smooth-boot-reloaded", "threadtweak", "packet-fixer", "mpalladium", "quick-pack", "mixinbooster",
        "lazyyyyy", "fast-ip-ping"
    ];
    private static readonly string[] ServerPerformance =
    [
        "radium", "servercore", "clumps", "ai-improvements", "c2me-fabric", "c2me-neoforge", "vmp-fabric",
        "alternate-current", "noisium", "ksyxis", "structure-layout-optimizer", "achievements-optimizer", "lmd"
    ];

    public static IEnumerable<BasicModEntry> Recommended()
    {
        foreach (var entry in SelectedUtilities()) yield return entry;
        foreach (var entry in AdditionalDefaults()) yield return entry;
        yield return GraveStoneEntry();
        foreach (string slug in ClientPerformance) yield return new() { ModName = slug, Preset = true };
        foreach (string slug in SharedPerformance) yield return new() { ModName = slug, Server = true, Preset = true };
        foreach (string slug in ServerPerformance) yield return new() { ModName = slug, Client = false, Server = true, Preset = true };
    }

    private static IEnumerable<BasicModEntry> SelectedUtilities()
    {
        foreach (string slug in new[] { "jei", "jade", "jade-addons-forge", "jade-addons-fabric", "appleskin",
            "journeymap", "lootr", "polymorph" })
            yield return new() { ModName = slug, Utility = true, Preset = true, Server = true };
        foreach (string slug in new[] { "just-enough-resources-jer", "enchantment-descriptions", "neat",
            "mouse-tweaks", "inventory-profiles-next", "invmove", "controlling" })
            yield return new() { ModName = slug, Utility = true, Preset = true };
        yield return new() { ModName = "spark", Utility = true, Preset = true, Client = false, Server = true };
    }

    private static IEnumerable<BasicModEntry> AdditionalDefaults()
    {
        foreach (var name in new[] { "shulkerboxtooltip", "better-advancements", "equipment-compare", "betterf3",
            "chat-heads", "Better Tags", "BetterTab", "nbt-autocomplete" })
            yield return new() { ModName = name, Utility = true, Preset = true };
        foreach (var name in new[] { "crafting-tweaks", "trashslot", "timeless-and-classics-zero", "CutAll SMP", "immersive-aircraft",
            "jade-modded-entities", "MineAll SMP", "mmmmmmmmmmmm", "sophisticated-backpacks" })
            yield return new() { ModName = name, Utility = true, Preset = true, Server = true };
        yield return new() { ModName = "better-village", Utility = true, Preset = true, Client = false, Server = true };
        yield return new() { ModName = "GPU Memory Leak Fix", Preset = true };
        yield return new() { ModName = "Accelerated Rendering", Preset = true, Enabled = false };
        foreach (var name in new[] { "All The Leaks", "ThreadTweak Reforged", "mobtimizations" })
            yield return new() { ModName = name, Preset = true, Server = true };
        foreach (var name in new[] { "Smooth Chunk Save", "Chunk Sending", "Limited Chunkloading", "adaptive-performance-tweaks" })
            yield return new() { ModName = name, Preset = true, Client = false, Server = true };
    }

    public static string[] Names(IEnumerable<BasicModEntry> entries, ModTarget target, string loader, bool waystones)
    {
        var selected = entries.Where(e => Selected(e, target, loader)).Select(e => e.ModName)
            .Where(name => !name.Equals("waystones", StringComparison.OrdinalIgnoreCase));
        if (waystones) selected = selected.Append("waystones");
        return selected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void ApplyDefaults(AppSettings settings)
    {
        var entries = settings.BasicModInstallations;
        entries.RemoveAll(entry => ModExclusion.IsBlocked(entry.ModName));
        if (!settings.ModDefaultsV41Applied) AddDefaults(entries);
        else if (!settings.ModDefaultsV411Applied) AddMissing(entries, AdditionalDefaults());
        if (!settings.GraveStoneDefaultApplied)
        {
            AddMissing(entries, [GraveStoneEntry()]);
            settings.GraveStoneDefaultApplied = entries.Any(e => IsGraveStone(e.ModName));
        }
        settings.ModDefaultsV41Applied = settings.ModDefaultsV411Applied = true;
    }

    public static void AddDefaults(List<BasicModEntry> entries) => AddMissing(entries, Recommended());

    private static void AddMissing(List<BasicModEntry> entries, IEnumerable<BasicModEntry> defaults)
    {
        foreach (var entry in defaults)
        {
            if (entries.Count >= MaxEntries) break;
            if (entry.ModName == GraveStone && entries.Any(e => IsGraveStone(e.ModName))) continue;
            if (entries.Any(e => e.ModName.Equals(entry.ModName, StringComparison.OrdinalIgnoreCase))) continue;
            entries.Add(entry);
        }
    }

    public static bool Selected(BasicModEntry entry, ModTarget target, string loader)
    {
        if (!entry.Enabled || ModExclusion.IsBlocked(entry.ModName) || !(target == ModTarget.Client ? entry.Client : entry.Server)) return false;
        string type = loader.ToLowerInvariant();
        if (IsGraveStone(entry.ModName)) return type is "forge" or "neoforge";
        if (!entry.Preset) return true;
        return entry.ModName switch
        {
            "sodium" or "lithium" or "moreculling" or "scalablelux" => type is "fabric" or "neoforge",
            "embeddium" or "radium" or "starlight-forge" or "smooth-boot-reloaded" or "mixinbooster" => type == "forge",
            "fastquit" or "krypton" or "starlight" or "threadtweak" or "vmp-fabric" or "c2me-fabric" or "jade-addons-fabric" => type == "fabric",
            "c2me-neoforge" => type == "neoforge",
            "flerovium" or "fastquit-forge" or "fastevent" or "fastfurnace" or "fastsuite" or "fastworkbench"
                or "krypton-fnp" or "ai-improvements" or "jade-addons-forge" or "BetterTab" or "CutAll SMP"
                or "timeless-and-classics-zero" or "MineAll SMP" or "sophisticated-backpacks" or "All The Leaks"
                or "ThreadTweak Reforged" or "Smooth Chunk Save" or "Chunk Sending" or "Limited Chunkloading"
                or "Accelerated Rendering" => type is "forge" or "neoforge",
            _ => true
        };
    }

    public static string? Conflict(string slug, IEnumerable<string> jars)
    {
        string[] conflicts = slug switch
        {
            "sodium" => ["embeddium", "rubidium", "optifine"],
            "embeddium" => ["sodium", "rubidium", "optifine", "textrues-embeddium-options"],
            "rubidium" => ["sodium", "embeddium", "optifine"],
            "radium" => ["canary", "lithium"],
            "lithium" => ["radium", "canary"],
            "canary" => ["radium", "lithium"],
            "scalablelux" => ["starlight", "phosphor"],
            "starlight" or "starlight-forge" => ["scalablelux", "phosphor"],
            "modernfix" => ["modernfix-mvus"],
            _ => []
        };
        return jars.Select(Path.GetFileName).FirstOrDefault(file => file != null &&
            conflicts.Any(other => ModJarIdentity.BelongsToMod(file, other) ||
                other == "optifine" && file.StartsWith("OptiFine_", StringComparison.OrdinalIgnoreCase)));
    }
}
