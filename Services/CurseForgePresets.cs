using System.IO;
using IKsCraftSyncLauncher.Models;
using static IKsCraftSyncLauncher.Services.ModrinthService;

namespace IKsCraftSyncLauncher.Services;

// Exact CurseForge releases. Never fall back to a similarly named Modrinth project.
internal static class CurseForgePresets
{
    private static readonly ModProject Tags = new("cf:better-tips-nbt-tag", "better-tags", "Better Tags", ModSide.ClientOnly);
    private static readonly ModProject Tab = new("cf:bettertab-for-ftb-quest", "bettertab", "BetterTab (FTB Quests)", ModSide.ClientOnly);
    private static readonly ModProject CutAll = new("cf:ikkatsuhakai-axe", "cutallsmp", "CutAll SMP", ModSide.Both);
    private static readonly ModProject MineAll = new("cf:break-all-of-the-same-block-and-more", "mineallsmp", "MineAll SMP", ModSide.Both);
    private static readonly ModProject Gpu = new("cf:fix-gpu-memory-leak", "gpumemleakfix", "GPU Memory Leak Fix", ModSide.ClientOnly);
    private static readonly ModProject Leaks = new("cf:alltheleaks", "alltheleaks", "All The Leaks", ModSide.Both);
    private static readonly ModProject Cupboard = new("cf:cupboard", "cupboard", "Cupboard", ModSide.Both);
    private static readonly ModProject Smooth = new("cf:smooth-chunk-save", "smoothchunk", "Smooth Chunk Save", ModSide.ServerOnly);
    private static readonly ModProject Sending = new("cf:chunk-sending-forge-fabric", "chunksending", "Chunk Sending", ModSide.ServerOnly);
    private static readonly ModProject Limited = new("cf:limited-chunkloading", "limitedchunks", "Limited Chunkloading", ModSide.ServerOnly);
    private static readonly ModProject Thread = new("cf:threadtweak-reforged", "threadtweak", "ThreadTweak Reforged", ModSide.Both);
    private static readonly ModProject Mobs = new("cf:mobtimizations", "mobtimizations", "Mobtimizations", ModSide.Both);
    private static readonly ModProject Rendering = new("cf:accelerated-rendering", "acceleratedrendering", "Accelerated Rendering", ModSide.ClientOnly);
    private sealed record Pin(ModProject Project, string Minecraft, string Loader, int FileId, string Name, string Hash);
    private static readonly Pin[] Releases =
    [
        new(Mobs, "1.20.1", "forge", 7594372, "mobtimizations-forge-1.20.1-1.0.1.jar",
            "a2228ee246ac40aa9ab2574851149ddc26b17269cd6fc34c4ca023f98064c02d8522f252f28c45378dbfeb25adeeb3269a79cd9b13fb7f114a74bdeb9887f50d"),
        new(Cupboard, "1.20.1", "forge", 7905744, "cupboard-1.20.1-3.7.jar",
            "ca4d311919f9e8e059b8db7fccf94091c2407a0121c98320df825f75bdad8151d63b5e3dc6e011e157106e89f53fbc6af4838af7fdba2a562863134a0c65f4ea"),
        new(Cupboard, "1.21.1", "neoforge", 6078150, "cupboard-1.21-2.9.jar",
            "a4e26fab58d952b3ca54a77c10159b03c205b45c047d239c411ae513e27f985ad69c017dc15aab2c3311cb5115f314f2653203fd60b4c256a37b96891342e602"),
        new(Gpu, "1.20.1", "fabric", 4884979, "gpumemleakfix-fabric-1.20.1-1.8.jar",
            "1ec9e79bcbcedf4eda4b05ea71e97dd622598468248b0ae74a087e7e0ec7af933971ef8cf205a56ccf9c7e647e04d26d9ca08215d22ff5b23ecd732c4ecdee5e"),
        new(Gpu, "1.20.1", "forge", 4884976, "gpumemleakfix-1.20.1-1.8.jar",
            "6e513fa050f21d7f43f1c8a698d3702e08836ef1dfcdc5fdd20ad9dc51f25d3934b11149095240899adb88eec2602cb858ce23dc32f770b118e9438fd68561cb"),
        new(Gpu, "1.21.1", "fabric", 5513550, "gpumemleakfix-fabric-1.21-1.8.jar",
            "2d4f77b795fa9ac6ddc01ce49003a4a5c47e1e1a486f7bd0a9b3a221d4c50944fa705e05920a1582efd9d2ff380bebd381e422cef8dc91a1fd91b899d7117c93"),
        new(Gpu, "1.21.1", "neoforge", 5513549, "gpumemleakfix-1.21-1.8.jar",
            "e7eff86d6daf3028828e61f76022d50c080442a879b386383afcebbc7b67bb524e8afe9eefcc4f0ebb910e7373dff3d8c37980133af2718aa4081fe9967511ba"),
        new(Leaks, "1.20.1", "forge", 7235989, "alltheleaks-1.1.1+1.20.1-forge.jar",
            "01c87734014af1b9da8317364ae97561c2314118bd0fbab8e3e492336ffb93830f14beb4aa269f820d4f56d7b5fe171201ccdf3320fd9d25f0237e01142c00d9"),
        new(Leaks, "1.21.1", "neoforge", 7398946, "alltheleaks-1.1.6+1.21.1-neoforge.jar",
            "7d2346fba4ef91a3f7c7743872ee74d0c1fcadffd1ce8881147c4aefd3dfe67f4bee87b2e3530b45041136eaea0bdceb206899b450a08977253977027837296c"),
        new(Limited, "1.20.1", "forge", 5387592, "limitedchunks-1.20.1-4.1.jar",
            "fd5a64cfb7c51ddafa9d790233f85a79aa846f65223faafcbbd91a98b2156820a843f8bd39a9fd7598d49feb0d4d9c1d59e9ef8edd36d171747310c4e2ea11e1"),
        new(Limited, "1.21.1", "neoforge", 5571339, "limitedchunks-1.21-4.1.jar",
            "255ee1bcbb638f401ed8712a174c13173b741edcbfa08df7ead944d4c6e2ec4aa5e29dfa0fb269aa8137e92f5143cf1f6957125e8b062ffb063f03ec826d6722"),
        new(MineAll, "1.20.1", "forge", 4684283, "[1.20.1][forge47.1.0]mod_MineAllSMP_v2.6.6.jar",
            "626d46a2999eef01c8e4064807b6e5d67a2d7e133d1468ad0942ee472e8c3488273ca4965ca46410fa3a5116baa82eb0eea62042bf954a0792b5f10230b0e07d"),
        new(MineAll, "1.21.1", "forge", 5807464, "[1.21.1][forge52.0.19]mod_MineAllSMP_v2.6.6.jar",
            "9306c0f36ff9f5fa8f23096467d6988b0c1da9021cc7bb17b9a962af9e3fb47e5d46df81b7a71e9f72d3739e97f6aaafe5705c0a15b474c2af784c568984717d"),
        new(MineAll, "1.21.1", "neoforge", 9759883, "1.21.1-neoForge-mod_MineAllSMP_v2.6.6.jar",
            "7dff7d621c1ef4e5c396b1c051c29bf77b37c722912fa49f0dc0629086ec170bfd8ec5a6a5052a4ebbdb3ec95701f922619e265a21d4562a3afc27af02094fd1"),
        new(Rendering, "1.20.1", "forge", 7342975, "acceleratedrendering-1.0.8-1.20.1-alpha.jar",
            "02f7fbf0d9a53b579765b3da357a558f5c717dcce3f659e2150f6e9c24c253c31f45c872bad2c2d74ee6c4ac6170bda0dd02f13b85d57303f7ed9854329b30a7"),
        new(Rendering, "1.21.1", "neoforge", 7342942, "acceleratedrendering-1.0.8-1.21.1-alpha.jar",
            "c334b8c1fe202443142f1bdbbbde6fcd0a7b5a9a3765e3aa2c2ec7249b178a7c124b0459236fcc185932ed5bcaf8be2154afa07a5c3af6a1ac4b79a433e8d1e5"),
        new(Sending, "1.20.1", "forge", 4894789, "chunksending-1.20.1-2.8.jar",
            "bcc6488c347ab907aae8435029268cd6459230c490e6e10a52240e8ac9edbb8499fc2b369446e48f1b3ddea71a49449f09186413b43cec204d30735d0d7cf5a2"),
        new(Sending, "1.21.1", "neoforge", 5540768, "chunksending-1.21-2.8.jar",
            "e3578a523e23f3b505b44d9f20eef443c5104ac464b2a02e3839fa7b9abf2cb2d28bdaf4e2993eff77eb5df758fd51568a5d0342cf4f449786cb7c57c84ef46a"),
        new(Smooth, "1.20.1", "forge", 6296598, "smoothchunk-1.20.1-4.1.jar",
            "c89394b54fbc7d108632583d3984ed7aa12c4aaed0b3e4c36d2f2452175213192d19a5ed0b426ccbba9ca18bde5d9a89a9024f42c4ef95888c733dfc4435b5fb"),
        new(Smooth, "1.21.1", "neoforge", 6296628, "smoothchunk-1.21-4.1.jar",
            "1027130f7c161d8402829470701400bbc1fe8a4322dad061d32bbcb4832ef17cac67fb8a83d6a8e26515eaa7c3bf277a42159f997e685260a25a5cfc54a2836a"),
        new(Thread, "1.20.1", "forge", 7940199, "threadtweak-1.20.1-Forge-1.0.0.jar",
            "12a64e07ed7475bb4c8f4e9454c5af2b8655fa6eecf8339e34f5d84a5f9fb9d1ecb319b6ecccf77f3507f3ad0d58d3b06e122f912bea4597c923e3ebd09ff93c"),
        new(Thread, "1.21.1", "neoforge", 7937266, "threadtweak-1.21.1-NeoForge-1.0.0.jar",
            "393f7981bef519a1bd4a5b815b00a4b9af6482b0a6a0736407ae67e11e10f95b3e8a5ccbcaa752c716b8c1c422b2445edcd3cab46be0344586a8b5fe61a59ae7"),
        new(Tab, "1.20.1", "forge", 6791809, "Bettertab-1.0.0.jar",
            "0049c5dc621cb3624c61596c260c977e1a21c6bc904a1bcb37ab0a0d42647251e4dd3290b61708e133066208c92d32f8679ec3bd2a602e7192a949259969092b"),
        new(Tab, "1.21.1", "neoforge", 6785962, "bettertab-1.0.0.jar",
            "97c1eea450ade5228080ef1530c404620ced1f8a72e74cf252d4797e9161578a50f4e2f107a4f17fa6b940995edcd5d4cf3a20918d0176f7dae9b5e0008379ca"),
        new(Tags, "1.21.1", "neoforge", 5964249, "Better Tags-1.21.1-NEO-1.5.jar",
            "863722dc2516fb63ceb9b2f42422de37d5923b5aa9271c3376ce5ddd79412de4a24037fefbbc1ead1c53eca502621867eb1902b0c456ae9ccaa13791691825bb"),
        new(Tags, "1.20.1", "forge", 5932570, "Better Tags-1.20.1-1.4.jar",
            "4475c2e68bc33b1c724460c4d146130fa0d4388871cd63f10e7c3d8afe6005955abb2c2e42dace6f86eb149d87a0d1e8b31a79fe895cc61cc360f955bda4c327"),
        new(Tags, "1.20.1", "fabric", 5315488, "BetterTags-1.20.1-Fabric-1.4.jar",
            "0537e6896b9366f3ec0aced7e25e29b1fa40b46bea8048e69e5dbd3e1105ec718b7a9420fce94d544056e2dd5a30b54e19c7797c718511bc0cdcc2be7bfe364e"),
        new(CutAll, "1.21.1", "neoforge", 9759902, "1.21.1-neoForge-mod_CutAllSMP_v2.5.2.jar",
            "928b430f7a163b043df6590d3d3df21d2c7f8571dee013abc7d4dae6ffd019b1ffaaae438bfd1da4e1469eabfeddba511a843b79e2e2794873b261c0971a4002"),
        new(CutAll, "1.21.1", "forge", 5807465, "[1.21.1][forge52.0.19]mod_CutAllSMP_v2.5.2.jar",
            "a562cb97fb80719d636065586d762cb3fc9fe917b489d6c20ed1c8c14306f1712755c483883759cebc6a5768ba6ae3ce9a92c3d75829ad9314c7f05af2b32f15"),
        new(CutAll, "1.20.1", "forge", 4684287, "[1.20.1][forge47.1.0]mod_CutAllSMP_v2.5.2.jar",
            "13f3d92022fe2175a2920c006a5e784bbf946fcd2a81d7b969bc031bdf3ce4c779443238de55fd7ad6fe9791dab6d6f6d4bc3943910c62ced2ac60c7e3061185"),
        new(Tags, "1.21.1", "forge", 5964322, "Better Tags-1.21.1-1.5.jar",
            "5b5db7c2e343e0203ba5b38488cee52a9574812e2a5fa9685c2eefa8d2860eff71b49df7a386c7460b865c203f92b63845fd07624fa4ca377e0ee01ff7265704")
    ];

    internal static ModProject? Find(string name, string mc, string loader) => name.ToLowerInvariant().Replace(" ", "").Replace("-", "") switch
    {
        "bettertags" or "bettertipsnbttag" => Tags,
        "bettertab" or "bettertabforftbquest" => Tab,
        "cutallsmp" or "ikkatsuhakaiaxe" => CutAll,
        "mineallsmp" => MineAll,
        "mobtimizations" when mc == "1.20.1" && loader.Equals("forge", StringComparison.OrdinalIgnoreCase) => Mobs,
        "gpumemoryleakfix" or "gpumemleakfix" or "fixgpumemoryleak" => Gpu,
        "alltheleaks" => Leaks,
        "cf:cupboard" or "cupboard" => Cupboard,
        "smoothchunksave" or "smoothchunk" => Smooth,
        "chunksending" => Sending,
        "limitedchunkloading" => Limited,
        "threadtweakreforged" => Thread,
        "acceleratedrendering" => Rendering,
        _ => null
    };

    internal static ModProject? ByHash(string hash) =>
        Releases.FirstOrDefault(r => r.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))?.Project;

    internal static List<ModVersion> Versions(ModProject project, string mc, string loader)
    {
        var pin = Releases.SingleOrDefault(r => r.Project == project && r.Minecraft == mc &&
            r.Loader.Equals(loader, StringComparison.OrdinalIgnoreCase));
        if (pin == null) return [];
        var url = $"https://edge.forgecdn.net/files/{pin.FileId / 1000}/{pin.FileId % 1000}/{Uri.EscapeDataString(pin.Name)}";
        var version = new ModVersion(pin.FileId.ToString(), pin.Name, "release", default, 0,
            new ModVersionFile(pin.Name, url, 0, pin.Hash)) { Side = project.Side };
        if (pin.Loader == "fabric") version.Required.Add(new("P7dR8mSH", ""));
        if (project == Mobs) version.Required.Add(new("rLLJ1OZM", ""));
        if (project == Smooth || project == Sending || project == Limited || project == Gpu && pin.Loader == "neoforge")
            version.Required.Add(new(Cupboard.ProjectId, ""));
        return [version];
    }

    internal static string? CheckRequirements(ModProject project, string folder, string loader, string loaderVersion)
    {
        bool neo = loader.Equals("neoforge", StringComparison.OrdinalIgnoreCase);
        if (project == Leaks || project == Rendering)
        {
            var required = project == Leaks ? (neo ? new Version(21, 1, 195) : new Version(47, 2, 0))
                : (neo ? new Version(21, 0, 0) : new Version(47, 3, 19));
            if (!Version.TryParse(loaderVersion, out var current) || current < required)
                return $"{loader} {required} 以上が必要です。";
            return null;
        }
        if (project != Tab) return null;
        if (File.Exists(Path.Combine(folder, "BetterTab.2.0.jar")))
            return "既存の BetterTab 2.0 を維持します。";
        var minimum = neo ? new Version(21, 1, 193) : new Version(47, 4, 0);
        if (!Version.TryParse(loaderVersion, out var actual) || actual < minimum)
            return $"{loader} {minimum} 以上が必要です。";
        var scan = new ScannedPack("FTB Quests");
        foreach (string path in Directory.EnumerateFiles(folder, "*.jar"))
        {
            if (!ModJarIdentity.BelongsToMod(Path.GetFileName(path), "ftb-quests") &&
                !ModJarIdentity.BelongsToMod(Path.GetFileName(path), "ftbquests")) continue;
            ModHistoryScanner.ReadJar(path, scan, false);
        }
        var quests = scan.Jars.FirstOrDefault(j => j.File.Id == "ftbquests");
        if (quests == null) return "FTB Quests が見つからないため BetterTab を導入しません。";
        if (neo && (!Version.TryParse(quests.File.Version.Split('-', '+')[0], out var version) || version < new Version(2101, 1, 12)))
            return "FTB Quests 2101.1.12 以上が必要です。";
        return null;
    }
}
