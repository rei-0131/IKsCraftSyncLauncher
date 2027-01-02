using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace IKsCraftSyncLauncher.Services;

internal sealed class ManifestTrustException(string message, Exception? inner = null) : Exception(message, inner);

// The update key belongs to the publisher. Each host has its own unrelated signing key.
internal sealed class ManifestTrust(string directory)
{
    internal static ManifestTrust Local { get; } = new(Path.Combine(PackAudit.Home, "credentials"));
    internal const string ChallengeHeader = "X-CraftSync-Challenge";
    internal const string KeyHeader = "X-CraftSync-Key";
    internal const string SignatureHeader = "X-CraftSync-Signature";
    private static readonly object KeyLock = new();

    internal static bool IsId(string? id) => id is { Length: 64 } && id.All(Uri.IsHexDigit);
    private static string Id(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private ECDsa OpenKey()
    {
        string path = Path.Combine(directory, "manifest-key.bin");
        lock (KeyLock)
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(path))
            {
                using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                byte[] secret = generated.ExportPkcs8PrivateKey();
                try
                {
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    output.Write(ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser));
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
            }
            byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(bytes, out _);
                return key;
            }
            catch { key.Dispose(); throw; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    internal string HostId()
    {
        using var key = OpenKey();
        return Id(key.ExportSubjectPublicKeyInfo());
    }

    private string PinPath(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new ManifestTrustException("接続先URLを確認してください。");
        return Path.Combine(directory, $"manifest-trust-{Id(Encoding.UTF8.GetBytes(uri.AbsoluteUri.TrimEnd('/')))}.txt");
    }

    internal string? RegisteredId(string url)
    {
        string path = PinPath(url);
        if (!File.Exists(path)) return null;
        string id = File.ReadAllText(path).Trim();
        if (!IsId(id)) throw new ManifestTrustException("保存済みの署名IDが不正です。");
        return id;
    }

    internal void Register(string url, string id)
    {
        if (!IsId(id)) throw new ManifestTrustException("署名IDは64桁の16進数で入力してください。");
        Directory.CreateDirectory(directory);
        File.WriteAllText(PinPath(url), id.ToUpperInvariant());
    }

    // Bind the selected pack and this request to the exact UTF-8 response body.
    private static byte[] Payload(string challenge, string pack, byte[] body)
    {
        if (!IsId(challenge)) throw new ManifestTrustException("要求の確認番号が不正です。");
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes(pack));
        return [.. Encoding.ASCII.GetBytes($"CraftSync.Manifest.v1\n{challenge}\n{name}\n"), .. body];
    }

    internal (string PublicKey, string Signature) Sign(string challenge, string pack, byte[] body)
    {
        using var key = OpenKey();
        byte[] signature = key.SignData(Payload(challenge, pack, body), HashAlgorithmName.SHA256);
        return (Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(signature));
    }

    internal static void Verify(string pin, string challenge, string pack, byte[] body, string? publicKey, string? signature)
    {
        if (string.IsNullOrEmpty(publicKey) || string.IsNullOrEmpty(signature))
            throw new ManifestTrustException("署名のない配信情報を拒否しました。ホストも v4.5.0 以降に更新してください。");
        try
        {
            byte[] spki = Convert.FromBase64String(publicKey);
            if (!Id(spki).Equals(pin, StringComparison.OrdinalIgnoreCase))
                throw new ManifestTrustException("ホストの署名IDが登録内容と異なります。別経路でホスト本人に確認してください。");
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length || key.KeySize != 256 ||
                !key.VerifyData(Payload(challenge, pack, body), Convert.FromBase64String(signature), HashAlgorithmName.SHA256))
                throw new ManifestTrustException("配信情報の署名が一致しません。同期を中止しました。");
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new ManifestTrustException("配信情報の署名形式が不正です。", ex);
        }
    }
}
