using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public static class ModCategories
{
    public const string Library = "前提・ライブラリ";
    public const string Unknown = "その他・未分類";

    private static readonly Dictionary<string, string[]> Rules = new()
    {
        ["軽量化・最適化"] = ["optimization", "performance", "sodium", "lithium", "embeddium", "modernfix", "ferritecore", "rubidium", "entityculling",
            "gpumemleakfix", "alltheleaks", "smoothchunk", "chunksending", "limitedchunks", "threadtweak",
            "adaptive_performance_tweaks", "mobtimizations", "acceleratedrendering"],
        ["便利系"] = ["utility", "management", "storage", "equipment", "map", "transportation", "jei", "rei", "emi", "mousetweaks", "jade", "journeymap", "waystones", "quality-of-life",
            "bettertags", "bettertab", "customtab", "cutallsmp", "shulkerboxtooltip", "betteradvancements", "equipmentcompare",
            "betterf3", "chat_heads", "craftingtweaks", "trashslot", "immersive_aircraft", "mineallsmp", "neat",
            "nbt_ac", "sophisticatedbackpacks", "jademoddedentities", "dummmmmmy", "gravestone", "gravestone-mod"],
        ["工業系"] = ["technology", "automation", "energy", "create", "mekanism", "appliedenergistics2", "ae2", "industrialcraft", "thermal"],
        ["魔法系"] = ["magic", "magic-and-sorcery", "ars_nouveau", "botania", "thaumcraft", "bloodmagic", "irons_spellbooks"],
        ["冒険・探索系"] = ["adventure", "adventure-and-rpg", "dimension", "dimensions", "dungeons", "twilightforest", "aether", "structures", "bettervillage"],
        ["建築・装飾系"] = ["decoration", "decorative", "building", "chipped", "chisel", "furniture"],
        ["農業・食料系"] = ["food", "farming", "farmersdelight", "agriculture", "food-and-farming"],
        ["戦闘・武器系"] = ["combat", "weapons", "armor-weapons-tools", "epicfight", "bettercombat", "tacz"],
        ["地形・バイオーム系"] = ["worldgen", "world-gen", "biomes", "biomesoplenty", "terralith"],
        ["モブ・生物系"] = ["mobs", "alexsmobs", "creatures"],
        ["グラフィック・描画系"] = ["iris", "oculus", "shaders", "graphics", "visual", "optifine"],
        [Library] = ["library", "api", "api-and-library", "architectury", "fabric-api", "cloth-config", "cloth-config2", "geckolib", "kotlinforforge", "balm", "curios", "patchouli", "cupboard", "sophisticatedcore"]
    };
    public static IEnumerable<string> All => Rules.Keys.Append(Unknown);

    public static void Classify(PlayedMod info, string id, IEnumerable<string> categories)
    {
        var tags = categories.Append(id.Replace("jar:", "")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (id.EndsWith("lib") || id.EndsWith("_api")) tags.Add("library");
        foreach (var (name, values) in Rules)
            if (!info.Categories.Contains(name) && values.Any(tags.Contains)) info.Categories.Add(name);
    }
}
