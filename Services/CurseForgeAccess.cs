using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace IKsCraftSyncLauncher.Services;

internal sealed class CurseForgeAccess(string path)
{
    public static readonly CurseForgeAccess Local=new(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData),"IKsCraftSyncLauncher","credentials","curseforge.bin"));
    public bool HasFile=>File.Exists(path);
    public string? Read()
    {
        try
        {
            if(HasFile)
            {
                var data=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(data); }
                finally { CryptographicOperations.ZeroMemory(data); }
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException) { return null; }
        return Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY")?.Trim();
    }

    public async Task<bool> VerifyAsync(ModMetadataService service,string key,bool save,CancellationToken token)
    {
        if(key.Length is 0 or >512 || key.Any(c=>c<'!' || c>'~')) return false;
        var project=await service.CurseForgeDataAsync("mods/242818",key,token);
        if(project.Text("id")!="242818" || project.Text("gameId")!="432") return false;
        if(!save) return true;
        var data=Encoding.UTF8.GetBytes(key);
        string temp=path+"."+Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp,ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser),token);
            File.Move(temp,path,true);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            if(File.Exists(temp)) File.Delete(temp);
        }
    }

    public void Remove() { if(HasFile) File.Delete(path); }
}
