using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace IKsCraftSyncLauncher.Services;

internal sealed record BuildDiagnostics(string Cause, string Advice, string Log)
{
    public string Report => $"【推定原因】\n{Cause}\n\n【対処】\n{Advice}\n\n{Log}";
    private static readonly Regex Secret = new(
        """(?i)(\b(?:authorization|x-api-key|access[_-]?token|refresh[_-]?token|client[_-]?token|api[_-]?key|token|session(?:id)?|password|passwd|signature|sig)\b["']?[\t ]*(?:[:=,][\t ]*|[\t ]+)(?:(?:bearer|basic)[\t ]+)?)(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s&,\]]+)""",
        RegexOptions.NonBacktracking);
    public static string Mask(string text)
    {
        text = Regex.Replace(text,@"(?i)CURSEFORGE_API_KEY\s*[:=]\s*[^\r\n]+","CURSEFORGE_API_KEY=***");
        text = Regex.Replace(text,@"(?i)https://(?:[\w-]+\.)?discord(?:app)?\.com/api/(?:v\d+/)?webhooks/[^\s""']+","[Webhook]");
        text = Secret.Replace(text,"$1***");
        return Regex.Replace(text,@"(?i)(https?://)[^\s/@]+@","$1***@");
    }

    private static string Excerpt(string text, int max)
    {
        var safe = Mask(text);
        return safe.Length <= max ? safe : safe[..(max/3)] + "\n… 中略 …\n" + safe[^(max*2/3)..];
    }

    public static BuildDiagnostics Create(string stage, string context, Exception ex, string history)
    {
        string detail = ex.ToString();
        var (cause,advice) = Diagnose(ex,detail);
        var evidence = detail.Split('\n').Where(line => Regex.IsMatch(line,
            @"(?i)Mod ID:|Failure message:|Caused by:|/FATAL\]|/ERROR\]|invalid dist|OutOfMemoryError|UnsupportedClassVersionError"))
            .Select(s=>s.Trim()).Distinct().Take(15);
        string highlights = string.Join("\n",evidence);
        string log = $"【処理】{stage}   IKsCraftSyncLauncher v{AppUpdater.CurrentAppVersion}\n{context}\n";
        if (highlights.Length > 0) log += "\n【関連する行】\n" + Excerpt(highlights,5000) + "\n";
        log += "\n【エラー・起動ログ】\n" + Excerpt(detail,64000);
        if (history.Length > 0) log += "\n\n【処理ログ】\n" + Excerpt(history,32000);
        return new(Mask(cause),Mask(advice),Mask(log));
    }

    internal static (string,string) Diagnose(Exception ex, string text)
    {
        bool Has(string pattern) => Regex.IsMatch(text,pattern,RegexOptions.IgnoreCase);
        if (ex is TimeoutException or OperationCanceledException || Has("タイムアウト|timed out"))
            return ("処理が制限時間内に完了しませんでした。","最後に進んだ工程を確認してください。起動中はサーバーの負荷、取得中は通信状況を確認して再試行してください。");
        if (Has("OutOfMemoryError|could not reserve enough space|insufficient memory|paging file is too small"))
            return ("Java が必要なメモリを確保できませんでした。","空きメモリと起動時の割り当てを確認してください。Java heap space の場合は空き容量の範囲で割り当てを増やしてください。");
        if (Has("UnsupportedClassVersionError|unsupported class file major|compiled by a more recent version|unrecognized VM option"))
            return ("Java のバージョンまたは起動オプションが合っていません。","起動に使用した Java と、Minecraft・ローダー・MOD が要求する Java を照合してください。");
        if (Has("failed to bind to port|address already in use|BindException"))
            return ("テスト用ポートを確保できませんでした。","他のサーバーの起動状況を確認し、再構築してください。");
        if (ex is IOException && (ex.HResult & 65535) is 39 or 112 || Has("no space left|ディスクの空き"))
            return ("保存先の空き容量が不足しています。","作業先と一時フォルダの空き容量を確認してください。");
        if (ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 65535) is 32 or 33)
            return ("ファイルが使用中か、アクセス権がありません。","ログにあるファイルを使用しているアプリと保存先の書き込み権限を確認してください。");
        if (Has("SHA-512が一致|SHA-256 が一致|公式APIのSHA-1とダウンロード内容が一致|同名ファイルの内容が異な"))
            return ("配布ファイルの内容が検証値と一致しません。","異なる版や破損したファイルが混在していないか、配布元とファイル名を確認してください。");
        if (ex is HttpRequestException || Has("HttpRequestException|配布ファイルを取得できません|HTTP [45][0-9]{2}|status code does not indicate"))
            return ("配布元からデータを取得できませんでした。","接続先と応答コードを確認してください。429 は利用制限、5xx は配布元側のエラーです。時間を置いて再試行してください。");
        if (Has("invalid dist DEDICATED_SERVER|Attempted to load class net/minecraft/client"))
            return ("サーバーでクライアント専用の処理が読み込まれました。","該当MODの導入先を確認し、クライアント専用ならサーバー側のチェックを外してください。");
        if (Has("duplicate mods|duplicate mod|MOD IDが重複|JAR名が重複|重複している"))
            return ("同じMODの複数の版、または同名のJARがあります。","解析一覧で配布先ごとに使用する版を一つに絞ってください。");
        var missing = PackBuilder.MissingDependencies(text);
        if (missing.Count > 0)
            return ("必須の依存関係を満たしていません。 " + string.Join("、",missing.Take(5).Select(d=>$"{d.Id} {d.Range}".Trim())),
                "要求元と必要な版を関連行で確認してください。前提MODの自動導入、対応ローダー、導入先と除外設定を確認して再解析してください。");
        if (Has("NoSuchMethodError|NoSuchFieldError|MixinApplyError|MixinTransformerError|InvalidMixinException|NoClassDefFoundError|Expected range:|要求範囲|指定版が競合"))
            return ("MOD・ライブラリの不足、版違い、または競合の可能性があります。","関連行のクラス名や要求範囲を確認し、対応するMODと前提MODの版を揃えてください。");
        if (Has("再登録・起動"))
            return ("公式ランチャーのテスト用構成が今回の設定と一致しません。","ゲームと公式ランチャーを完全に終了してから「再登録・起動」を押してください。");
        string first = ex.Message.Split('\n')[0].Trim();
        if (first.Length > 240) first = first[..240] + "…";
        return (first.Length == 0 ? "原因を特定できませんでした。" : first,
            "最後に実行した処理とエラー内容を確認してください。原因が分からない場合は「原因とログをコピー」で診断内容を共有できます。");
    }
}
