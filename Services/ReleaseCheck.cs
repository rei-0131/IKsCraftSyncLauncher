using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace IKsCraftSyncLauncher.Services;

internal static class ReleaseCheck
{
    internal const string TrustKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEVBDeA6UlkDF4E0NdkMR4aLs75YbFZXcQDYdhnyYXxS6qWHK6EF9Gm+GDQCT+dT7+3+edxpnWiUJmTvwr8hpd2w==";
    internal static string Read(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path+".sig") && new FileInfo(path+".sig").Length < 256 ? File.ReadAllText(path+".sig").Trim() : "";

    internal static bool Verify(string version,string hash,string signature,string key=TrustKey)
    {
        if(!Version.TryParse(version,out _) || hash.Length!=64 || signature.Length!=88) return false;
        try
        {
            using var verifier=ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key),out _);
            return verifier.VerifyData(Encoding.UTF8.GetBytes($"CraftSync/{version}/{hash.ToUpperInvariant()}"),
                Convert.FromBase64String(signature),HashAlgorithmName.SHA256);
        }
        catch(Exception e) when(e is FormatException or CryptographicException){return false;}
    }
}
