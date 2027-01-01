using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public sealed class ModHistoryStore(string directory)
{
    public string HostFile => Path.Combine(directory, "mod-history.json");
    private static string CacheKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public string ClientFile(string endpoint) => Path.Combine(directory, "mod-cache",
        CacheKey(HostConnectionService.NormalizeUrl(endpoint)) + ".json");
    public string IconFile(string url) => Path.Combine(directory, "mod-cache", "icons", CacheKey(url) + ".img");

    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = MaxBytes };

    public DescriptionTranslator Translator { get; } = new(directory);
    public ModHistory LoadHost()
    {
        var history = File.Exists(HostFile) ? Read(HostFile) : new();
        Translator.ApplyCached(history);
        return history;
    }
    public static ModHistory Read(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        CheckSize(input.Length);
        return ReadDefaults(Validate(JsonSerializer.Deserialize<ModHistory>(input, Options)));
    }

    private static ModHistory ReadDefaults(ModHistory history)
    {
        foreach (var (id, mod) in history.Mods)
            if (!mod.Edited && mod.Categories.Count == 0) ModCategories.Classify(mod, id, []);
        foreach (var snapshot in history.History)
        {
            for (int i = 0; i < snapshot.Files.Count; i++)
            {
                var file = snapshot.Files[i];
                if (file.Side == ModSide.Unknown && CurseForgePresets.ByHash(file.Hash) is { } pin)
                    snapshot.Files[i] = file with { Side = pin.Side };
            }
        }
        return history;
    }

    public static void Save(string path, ModHistory history)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(Validate(history), Options);
        CheckSize(data.Length);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task<ModHistory> FetchAsync(string endpoint, CancellationToken token = default)
    {
        endpoint = HostConnectionService.NormalizeUrl(endpoint);
        var data = await Client.GetByteArrayAsync(endpoint + "/mod-history", token).ConfigureAwait(false);
        var history = ReadDefaults(Validate(JsonSerializer.Deserialize<ModHistory>(data, Options)));
        token.ThrowIfCancellationRequested();
        Save(ClientFile(endpoint), history);
        return history;
    }

    private static void CheckSize(long size)
    {
        if (size > MaxBytes) throw new InvalidDataException("MODプレイ記録が64 MiBを超えています。");
    }

    public static bool ValidLink(string link, params string[] domains) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo == "" && domains.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    public static bool ValidIcon(string link) => ValidLink(link, "cdn.modrinth.com", "cdn-raw.modrinth.com",
        "media.forgecdn.net", "mediafilez.forgecdn.net", "edge.forgecdn.net");

    private static ModHistory Validate(ModHistory? history)
    {
        if (history?.Schema != 1) throw new InvalidDataException("未対応のMODプレイ記録です。");
        foreach (var (id, mod) in history.Mods)
        {
            if (string.IsNullOrWhiteSpace(id) || mod == null || string.IsNullOrWhiteSpace(mod.Name) ||
                mod.Categories.Any(string.IsNullOrWhiteSpace) ||
                (mod.Modrinth != "" && !ValidLink(mod.Modrinth, "modrinth.com", "www.modrinth.com")) ||
                (mod.CurseForge != "" && !ValidLink(mod.CurseForge, "curseforge.com", "www.curseforge.com")) ||
                (mod.Icon != "" && !ValidIcon(mod.Icon)))
                throw new InvalidDataException($"MOD情報またはリンクが不正です ({id})。アイコンにはModrinth・CurseForgeの画像配信URLを指定してください。");
        }
        foreach (var snapshot in history.History)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Pack) || snapshot.Imported == default ||
                snapshot.Files.Any(f => f == null || !history.Mods.ContainsKey(f.Id) ||
                    string.IsNullOrWhiteSpace(f.Jar) || f.Jar != Path.GetFileName(f.Jar) ||
                    f.Hash.Length != 128 || !f.Hash.All(Uri.IsHexDigit)))
                throw new InvalidDataException("パックの履歴またはMODの参照が不正です。");
        }
        return history;
    }
}
