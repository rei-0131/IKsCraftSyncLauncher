using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// ホストが「これを指定する」でクリップボードへコピーする共有コード(JSON)。
    /// クライアントはそれを貼りてこの形式を読むので、形式と検証の所有者はここだけにする。
    /// </summary>
    public sealed class PackShareCode
    {
        public const string KindValue = "craftsync-pack-share";
        public const int CurrentFormatVersion = 1;

        private const int MaximumTextLength = 8_192;

        private static readonly JsonSerializerOptions ShareJsonOptions = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = KindValue;

        [JsonPropertyName("v")]
        public int FormatVersion { get; set; } = CurrentFormatVersion;

        /// <summary>接続方式(Porthole / Hamachi)。共有コードを作成した側の指定。</summary>
        [JsonPropertyName("mode")]
        public string Mode { get; set; } = HostConnectionService.PortholeMode;

        /// <summary>クライアントが入力すべきホストURL。Portholeは参加側のlocalhost、Hamachiはホストの25.x。</summary>
        [JsonPropertyName("url")]
        public string Url { get; set; } = HostConnectionService.DefaultPortholeUrl;

        [JsonPropertyName("pack")]
        public string PackName { get; set; } = string.Empty;

        /// <summary>パックの実体ID(SharedPack.Id)。同名再登録を検出できるようにする。</summary>
        [JsonPropertyName("packId")]
        public string PackId { get; set; } = string.Empty;

        [JsonPropertyName("packVersion")]
        public int PackVersion { get; set; }

        [JsonPropertyName("minecraft")]
        public string MinecraftVersion { get; set; } = string.Empty;

        [JsonPropertyName("loader")]
        public string Loader { get; set; } = string.Empty;

        [JsonPropertyName("fileCount")]
        public int FileCount { get; set; }

        /// <summary>初回導入時に必要になるダウンロード量の目安(バイト)。配信側の容量表示にも使う。</summary>
        [JsonPropertyName("initialBytes")]
        public long InitialDownloadBytes { get; set; }

        [JsonPropertyName("issuedAtUtc")]
        public string IssuedAtUtc { get; set; } = string.Empty;

        /// <summary>配信中のmanifestから共有コードを作る。パック名・版本・容量はmanifestを権威にする。</summary>
        public static PackShareCode Create(
            string mode,
            string url,
            ModpackManifest manifest,
            string packId,
            DateTime issuedAtUtc)
        {
            if (manifest == null) throw new InvalidDataException("共有するパックのmanifestがありません。");
            if (!PackPathService.IsValidPackName(manifest.PackName))
                throw new InvalidDataException($"パック名を共有コードにできません: {manifest.PackName}");

            long totalBytes = 0;
            int fileCount = 0;
            foreach (FileEntry file in PackSyncPolicy.GetFilesForSync(manifest, isInitialInstall: true))
            {
                totalBytes += file.Size;
                fileCount++;
            }

            return new PackShareCode
            {
                Mode = HostConnectionService.NormalizeMode(mode, url),
                Url = HostConnectionService.NormalizeUrl(url),
                PackName = manifest.PackName,
                PackId = string.IsNullOrWhiteSpace(packId) ? manifest.PackId : packId,
                PackVersion = manifest.PackVersion,
                MinecraftVersion = manifest.MinecraftVersion,
                Loader = manifest.Loader,
                FileCount = fileCount,
                InitialDownloadBytes = totalBytes,
                IssuedAtUtc = issuedAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };
        }

        public static string ToClipboardText(PackShareCode code)
        {
            if (code == null) throw new ArgumentNullException(nameof(code));
            return JsonSerializer.Serialize(code, ShareJsonOptions);
        }

        /// <summary>
        /// 貼り付けたテキストを読む。失敗理由は「何がダメだったか」を1文で返して
        /// クライアントにそのまま表示できる状態にする(握り潰して無反応にならない)。
        /// </summary>
        public static (PackShareCode? Code, string? Error) Parse(string? text)
        {
            string trimmed = text?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
                return (null, "共有コードがありません。ホストの「これを指定する」でコピーしたテキストを貼り付けてください。");
            if (trimmed.Length > MaximumTextLength)
                return (null, $"共有コードが長すぎます({trimmed.Length} 文字)。コピー漏れ・貼り付けの途中切れを確認してください。");

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(trimmed);
            }
            catch (JsonException)
            {
                return (null, "貼り付けたテキストがJSONとして読めません。ホストの「これを指定する」でコピーしたコードをそのまま貼り付けてください。");
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return (null, "共有コードの形が不正です(JSONのオブジェクトではありません)。");
                if (!root.TryGetProperty("kind", out JsonElement kindElement) ||
                    kindElement.ValueKind != JsonValueKind.String ||
                    !string.Equals(kindElement.GetString(), KindValue, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, "そのテキストはCraftSyncの共有コードではありません。ホストの「これを指定する」でコピーしたコードを貼り付けてください。");
                }

                int formatVersion = 0;
                if (root.TryGetProperty("v", out JsonElement versionElement) &&
                    versionElement.ValueKind == JsonValueKind.Number)
                {
                    versionElement.TryGetInt32(out formatVersion);
                }
                if (formatVersion > CurrentFormatVersion)
                    return (null, $"この共有コードは新しい版(v{formatVersion})です。このランチャーを更新してから貼り付けてください。");
                if (formatVersion < CurrentFormatVersion)
                    return (null, $"このランチャーでは読めない古い版の共有コードです(v{formatVersion})。ホスト側で作り直してください。");

                PackShareCode? code;
                try
                {
                    code = JsonSerializer.Deserialize<PackShareCode>(root.GetRawText());
                }
                catch (JsonException ex)
                {
                    return (null, $"共有コードの中身を解析できませんでした: {ex.Message}");
                }
                if (code == null)
                    return (null, "共有コードの内容が空でした。");

                if (string.IsNullOrWhiteSpace(code.Url))
                    return (null, "共有コードに接続先URLがありません。ホスト側で作り直してください。");

                string url = HostConnectionService.NormalizeUrl(code.Url);
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return (null, $"共有コードのURLがHTTPアドレスとして読めません: {code.Url}");
                }

                if (!PackPathService.IsValidPackName(code.PackName))
                    return (null, $"共有コードのパック名をフォルダ名にできません: {code.PackName}");
                if (code.PackVersion < 0)
                    return (null, $"共有コードのパック版本が不正です(v{code.PackVersion})。");

                code.Mode = HostConnectionService.NormalizeMode(code.Mode, url);
                code.Url = url;
                return (code, null);
            }
        }
    }
}
