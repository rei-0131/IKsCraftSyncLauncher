using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public sealed class DescriptionTranslator(string dataDirectory, HttpClient? http = null)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 256 * 1024
    };
    private readonly string _folder = Path.Combine(dataDirectory, "mod-cache", "ja");
    private DateTime _retryAfter;
    private static bool IsJapanese(string text) => Regex.IsMatch(text, @"[\u3041-\u3096\u30A1-\u30FA]");
    public static bool NeedsTranslation(string text) =>
        !string.IsNullOrWhiteSpace(text) && !IsJapanese(text) && Regex.IsMatch(text, "[a-zA-Z]{2}");

    private string CachePath(string text) => Path.Combine(_folder,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim()))) + ".txt");

    public string Cached(string original)
    {
        if (!NeedsTranslation(original)) return "";
        try
        {
            var file = new FileInfo(CachePath(original));
            if (file.Exists && file.Length is > 0 and <= 65536) return File.ReadAllText(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "";
    }

    public void ApplyCached(ModHistory data)
    {
        foreach (var mod in data.Mods.Values)
            if (mod.JapaneseDescription == "") mod.JapaneseDescription = Cached(mod.Description);
    }

    // Each MyMemory request allows 500 UTF-8 bytes. Prefer whole sentences, then words.
    public static IEnumerable<string> Split(string text)
    {
        while (text.Length > 0)
        {
            int end = Math.Min(text.Length, 500);
            while (end > 0 && (char.IsHighSurrogate(text[end - 1]) || Encoding.UTF8.GetByteCount(text.AsSpan(0, end)) > 500)) end--;
            if (end < text.Length)
            {
                int cut = text.LastIndexOfAny(['.', '!', '?', '\n'], end - 1, end);
                if (cut < end / 2) cut = text.LastIndexOf(' ', end - 1, end);
                if (cut > 0) end = cut + 1;
            }
            string part = text[..end].Trim();
            if (part.Length > 0) yield return part;
            text = text[end..].TrimStart();
        }
    }

    public async Task<string> TranslateAsync(string original, CancellationToken token)
    {
        if (!NeedsTranslation(original)) return original;
        if (Cached(original) is { Length: > 0 } hit) return hit;
        if (original.Length > 5000) throw new InvalidDataException("説明が長すぎるため原文を表示しています。");
        if (DateTime.UtcNow < _retryAfter) throw new InvalidDataException("翻訳の利用上限に達しました。");
        var pieces = new List<string>();
        foreach (string part in Split(original.Trim()))
        {
            string url = "https://api.mymemory.translated.net/get?langpair=en%7Cja&q=" + Uri.EscapeDataString(part);
            using var response = await (http ?? Client).GetAsync(url, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) _retryAfter = DateTime.UtcNow.AddMinutes(30);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.Text("responseStatus") == "429" || root.Field("quotaFinished").ValueKind == JsonValueKind.True)
            {
                _retryAfter = DateTime.UtcNow.AddMinutes(30);
                throw new InvalidDataException("翻訳の利用上限に達しました。");
            }
            string translated = WebUtility.HtmlDecode(root.Field("responseData").Text("translatedText"));
            if (root.Text("responseStatus") != "200" || translated == "" || translated.StartsWith("MYMEMORY WARNING"))
                throw new InvalidDataException("翻訳を取得できません。");
            pieces.Add(translated);
        }
        token.ThrowIfCancellationRequested();
        string result = string.Join("\n", pieces);
        if (result == original || !Regex.IsMatch(result, @"[ぁ-ヿ一-龯]")) throw new InvalidDataException("日本語訳がありません。");
        try
        {
            Directory.CreateDirectory(_folder);
            string path = CachePath(original);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, result);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }
}
