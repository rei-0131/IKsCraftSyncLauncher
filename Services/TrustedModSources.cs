using static IKsCraftSyncLauncher.Services.ModrinthService;

namespace IKsCraftSyncLauncher.Services;

// Only alternate locations of the exact same release may share a digest and dependency list.
internal static class TrustedModSources
{
    internal const string Chicken = "2gq0ALnz", Brandon = "iFDWVIFV";
    internal static ModProject? Project(string name) => name.ToLowerInvariant().Replace("-", "").Replace(" ", "") switch
    {
        "codechickenlib" or "codechickenlib18" or "2gq0alnz" => new(Chicken,"codechicken-lib","CodeChicken Lib",ModSide.Both),
        "brandonscore" or "brandon'score" or "ifdwvifv" => new(Brandon,"brandons-core","Brandon's Core",ModSide.Both),
        _ => null
    };

    internal sealed record Release(string Id, string Mc, string Loader, string Version, string ReleaseId, int FileId, string Hash)
    {
        string Artifact => Id == Chicken ? "CodeChickenLib" : "BrandonsCore";
        string Group => Id == Chicken ? "io/codechicken" : "com/brandon3055/brandonscore";
        string Name => $"{Artifact}-{Mc}-{Version}{(Mc == "1.20.1" ? "-universal" : "")}.jar";
        public string CurseForge => $"https://edge.forgecdn.net/files/{FileId / 1000}/{FileId % 1000}/{Name}";
        public string Maven => $"https://maven.covers1624.net/{Group}/{Artifact}/{Mc}-{Version}/{Name}";
        public ModVersion ToVersion() => new(ReleaseId,Version,"release",default,0,new(Name,CurseForge,0,Hash))
        {
            Side = ModSide.Both,
            Required = Id == Brandon ? [new(Chicken,"")] : []
        };
    }

    private static readonly Release[] Releases =
    [
        new(Chicken,"1.20.1","Forge","4.4.0.538","mHnsOw3Y",10539911,
            "869b93c3bba1e9ce4bbe2ae81676599f5f2e0cbb7b318d06fea19bd4f119eccfb9ecbbcb0e01d655609884833559b008bf9733e92ad0fb45d8e545eb89c13fe6"),
        new(Brandon,"1.20.1","Forge","3.2.1.302","qFTHdrDH",5422013,
            "5cdf22a6343dcc5c3e59d622344120e4314cce0be98ee9c865c69c333b8bd449812de380b8142065ab7bf873a51607995b5f2d83f69212f285f14f774ea16d8a"),
        new(Chicken,"1.21.1","NeoForge","4.6.1.537","up4DHm2y",10539768,
            "0e5ef3ac0225d74439889716036a974247555d96d39dab013f323e70be121f916a843bbfebf98a6fdfcb204fe515fc88dd0b44d40d972def13cf181cfd184f75"),
        new(Brandon,"1.21.1","NeoForge","3.2.1.309","56nwe5IX",7130990,
            "c7ce3d22cca5555aa0a41afd0d6ca4b9f11b9d49f7bfda7595db60ba68b2a96377318bfaf27747ed24d356e79ca796fe0239b5825363110b1a654d26eb2774ad")
    ];
    internal static Release? Find(string id, string mc, string loader) =>
        Releases.FirstOrDefault(r=>r.Id == id && r.Mc == mc && r.Loader.Equals(loader,StringComparison.OrdinalIgnoreCase));
}
