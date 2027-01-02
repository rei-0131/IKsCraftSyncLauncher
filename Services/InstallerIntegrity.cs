using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace IKsCraftSyncLauncher.Services;

internal static class InstallerIntegrity
{
    internal static string Parse(string? checksum, int digits)
    {
        string hex = checksum?.Trim() ?? "";
        if (hex.Length != digits || !hex.All(Uri.IsHexDigit))
            throw new InvalidDataException("配布元のチェックサムが空または不正です。インストールを中止しました。");
        return hex;
    }

    internal static async Task<string> LoaderChecksumAsync(HttpClient http, string url, CancellationToken token)
    {
        if (!Regex.IsMatch(url, @"\Ahttps://(?:maven\.fabricmc\.net/net/fabricmc/|maven\.minecraftforge\.net/net/minecraftforge/|maven\.neoforged\.net/releases/net/neoforged/)[A-Za-z0-9_+./-]+\.jar\z")
            || url.Contains(".."))
            throw new InvalidDataException("ローダーの配布URLが不正です。");

        foreach (int bits in new[] { 512, 256 })
        {
            string? checksum = await BuildDownload.GetAsync(http, $"{url}.sha{bits}", token, async (response, t) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                await response.Content.LoadIntoBufferAsync(4096, t);
                return Parse(await response.Content.ReadAsStringAsync(t), bits / 4);
            }, allowNotFound: true);
            if (checksum != null) return checksum;
        }
        throw new InvalidDataException("配布元にSHA-512またはSHA-256がありません。ローダーを実行しません。");
    }

    // Keep the file open read-only through extraction or installer execution.
    internal static async Task<FileStream> OpenVerifiedAsync(string path, string expected, CancellationToken token)
    {
        int digits = expected.Length == 128 ? 128 : 64;
        Parse(expected, digits);
        var file = File.OpenRead(path);
        try
        {
            byte[] actual = digits == 128 ? await SHA512.HashDataAsync(file, token) : await SHA256.HashDataAsync(file, token);
            if (!expected.Equals(Convert.ToHexString(actual), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{Path.GetFileName(path)} のSHA-{digits * 4}が配布元と一致しません。インストールを中止しました。");
            file.Position = 0;
            return file;
        }
        catch { await file.DisposeAsync(); throw; }
    }
}
