using System.IO;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public static class BuildPublication
{
    public static async Task<ScannedPack> PrepareAsync(BuildDraft draft, SharedPack share, CancellationToken token)
    {
        var r = draft.Recipe;
        if (!draft.ClientPassed || !draft.ServerPassed || draft.CheckedHash == "" ||
            draft.CheckedHash != BuildFiles.Signature(draft,token))
            throw new InvalidOperationException("起動テスト後に構成が変わりました。再構築してください。");
        if (!draft.Restored && BuildFiles.Difference(r, BuildFiles.Snapshot(r.Source,token)) != "")
            throw new InvalidOperationException("元パックが更新されています。再解析してください。");
        File.WriteAllText(Path.Combine(draft.Client,".craftsync-generated"),r.Id);
        var manifest = await new ManifestBuilder().BuildManifestAsync(draft.Client,true,share.InitialSyncOnlyPatterns);
        manifest.PackName = r.Name;
        manifest.PackId = r.Id;
        manifest.PackVersion = share.PackVersion;
        manifest.MinecraftVersion = r.Minecraft;
        manifest.Loader = r.LoaderId;
        manifest.AllocatedMemoryGb = r.ClientMemory;
        manifest.Changes=RevisionTools.Changes(RevisionTools.Load(r.Client),manifest);
        SyncClient.ValidateManifest(manifest);
        var scan = new ScannedPack(r.Name) { Loader = r.Loader, Minecraft = r.Minecraft, LoaderVersion = r.Version };
        var hashes = new HashSet<string>();
        foreach (var dir in new[] {draft.Client,draft.Server})
        {
            string mods = Path.Combine(dir,"mods");
            if (!Directory.Exists(mods) || !BuildFiles.Files(mods).Any(p=>p.EndsWith(".jar",StringComparison.OrdinalIgnoreCase))) continue;
            var side = ModHistoryScanner.Scan(dir,share,token:token);
            foreach (var group in side.Jars.GroupBy(j=>j.File.Hash))
            {
                if (!hashes.Add(group.Key)) continue;
                foreach (var mod in group)
                {
                    if (ModExclusion.IsBlocked(mod.File.Id) || ModExclusion.IsBlocked(mod.File.Jar)) throw new InvalidDataException(ModExclusion.Message);
                    if (draft.Routes.TryGetValue(mod.File.Hash,out var route))
                        mod.File = mod.File with { Compatibility = route };
                    scan.Jars.Add(mod);
                }
            }
        }
        if (scan.Count == 0) throw new InvalidDataException("登録する MOD がありません。");
        if(!Directory.Exists(r.Server) && Directory.Exists(r.Existing))
            RevisionTools.Backup(r.Existing,token,r.Base);
        PackBuilder.PreserveServer(draft,token);
        RevisionTools.KeepVerified(draft,token);
        File.WriteAllText(Path.Combine(draft.Directory,"verified.json"),JsonSerializer.Serialize(new {Verified=DateTime.UtcNow, r.Minecraft,r.LoaderId,Mods=scan.Jars.Select(j=>j.File)}));
        File.WriteAllText(Path.Combine(draft.Client,"manifest_host.json"),JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(draft.Directory,"routes.json"),JsonSerializer.Serialize(draft.Routes));
        File.WriteAllLines(Path.Combine(draft.Directory,"report.txt"),draft.Warnings.Concat(draft.Repairs));
        draft.CheckedHash = BuildFiles.Signature(draft,token);
        return scan;
    }
}
