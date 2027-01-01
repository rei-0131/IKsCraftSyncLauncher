using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal sealed class ManualModsRequired(List<FileEntry> files,string root) : IOException($"{files.Count} 件のMODを手動で確認してください。")
{
    public List<FileEntry> Files { get; } = files;
    public string Root { get; } = root;
}

public partial class SyncClient
{
    private static Dictionary<string,string> InstalledJars(string folder,CancellationToken token)
    {
        var index=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var parent=Directory.GetParent(folder);
        if(parent==null || !parent.Exists) return index;
        foreach(var pack in parent.EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            if(pack.FullName.Equals(Path.GetFullPath(folder),StringComparison.OrdinalIgnoreCase) ||
                pack.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                var saved=new FileInfo(GetSafePath(pack.FullName,"manifest_local.json"));
                if(!saved.Exists || saved.Length>32*1024*1024) continue;
                using var stream=saved.OpenRead();
                var manifest=JsonSerializer.Deserialize<ModpackManifest>(stream);
                if(manifest==null) continue;
                ValidateManifest(manifest);
                foreach(var f in manifest.Files.Where(f=>ModExclusion.IsModJar(f.Path)))
                    if(!index.ContainsKey(f.Hash))
                    {
                        var path=GetSafePath(pack.FullName,f.Path);
                        if(File.Exists(path)) index.Add(f.Hash,path);
                    }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException) { }
        }
        return index;
    }

    // Always copy to a private temporary file. Linked installations must never share a writable JAR.
    internal static async Task<bool> StageCopyAsync(FileEntry f,string candidate,string destination,CancellationToken token)
    {
        string temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            if(!ModDistribution.Jar(candidate) || new FileInfo(candidate).Length!=f.Size) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input=File.OpenRead(candidate);
            if(!Convert.ToHexString(await SHA256.HashDataAsync(input,token)).Equals(f.Hash,StringComparison.OrdinalIgnoreCase)) return false;
            input.Position=0;
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                await input.CopyToAsync(output,token);
            File.Move(temp,destination,true);
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return false; }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
}
