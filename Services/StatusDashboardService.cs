using System;
using System.Diagnostics;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// サーバー状況ダッシュボード(Minecraft_Server_Status)のURLを決める唯一の場所。
    /// 既定では接続先URLのホスト部だけを使い、ポートをダッシュボードの既定値に置き換える。
    /// 画面はURLを作らず、ここで決まったものをブラウザで開くだけ。
    /// </summary>
    public static class StatusDashboardService
    {
        /// <summary>ダッシュボードアプリの既定ポート(Minecraft_Server_Status の config.yaml の初期値と同じ)。</summary>
        public const int DefaultPort = DashboardUrl.DefaultPort;

        /// <summary>
        /// 開くURLを決める。explicitUrlがあればそれを、無ければhostUrlのホスト部＋既定ポートで作る。
        /// 読めない場合は Error に理由を1文入れる(画面に表示し、開かない)。
        /// </summary>
        public static StatusDashboardTarget Resolve(string? explicitUrl, string? hostUrl)
        {
            var target = new StatusDashboardTarget();
            bool auto = string.IsNullOrWhiteSpace(explicitUrl);
            string source = HostConnectionService.NormalizeUrl(auto ? hostUrl : explicitUrl);

            string? url = DashboardUrl.Resolve(source, auto);
            if (url == null)
            {
                target.Error = auto
                    ? "接続先URLが読み取れないため、サーバー状況のURLを作れません。接続先URLを直すか、この欄にURLを直接入力してください。"
                    : $"サーバー状況URLとして読み取れません: {explicitUrl!.Trim()}";
                return target;
            }

            target.Url = url;
            target.IsAuto = auto;
            target.IsLoopback = new Uri(url).IsLoopback;
            target.Note = BuildNote(target);
            return target;
        }

        /// <summary>標準ブラウザで開く。失敗時は理由を1文返す(URLも添えて、手動で開けるようにする)。</summary>
        public static bool TryOpenInBrowser(string url, out string? error)
        {
            error = null;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                error = $"標準ブラウザを起動できませんでした: {ex.Message}\nURL: {url}";
                return false;
            }
        }

        private static string BuildNote(StatusDashboardTarget target)
        {
            if (!target.IsAuto)
                return $"指定されたURLを標準ブラウザで開きます → {target.Url}";

            return target.IsLoopback
                ? $"自動設定  {target.Url}  ·  Portholeでは {DefaultPort} 番も共有してください。別の接続先は上の欄で指定できます。"
                : $"自動設定  {target.Url}  ·  接続先URLのホスト名を使用します。";
        }
    }

    /// <summary>Resolve の結果。Url が空の時は Error が理由。</summary>
    public sealed class StatusDashboardTarget
    {
        public string Url { get; set; } = string.Empty;
        public bool IsAuto { get; set; }
        public bool IsLoopback { get; set; }
        public string Note { get; set; } = string.Empty;
        public string? Error { get; set; }

        public bool CanOpen => Error == null && !string.IsNullOrWhiteSpace(Url);
    }
}
