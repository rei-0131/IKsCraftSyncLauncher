using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services
{
    public sealed class ClientReportService
    {
        private static readonly HttpClient HttpClient = new(new HttpClientHandler { AllowAutoRedirect=false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        public async Task<ReportReceipt> SendAsync(
            string hostUrl,
            ClientReportPayload payload,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(payload);
            if (!Uri.TryCreate(hostUrl, UriKind.Absolute, out Uri? hostUri) ||
                (hostUri.Scheme != Uri.UriSchemeHttp && hostUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"ホストURLの形式が正しくありません: {hostUrl}");
            }

            string endpoint = payload.ReportType.Equals("Crash", StringComparison.OrdinalIgnoreCase)
                ? "crashreport"
                : "clienterror";
            string requestUrl = $"{hostUrl.TrimEnd('/')}/{endpoint}";
            payload.Log = BuildDiagnostics.Mask(payload.Log);
            payload.Summary = BuildDiagnostics.Mask(payload.Summary);
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
            {
                Content = content
            };
            using HttpResponseMessage response = await HttpClient.SendAsync(
                request,
                cancellationToken);
            string responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"ホストがレポートを受理しませんでした (HTTP {(int)response.StatusCode} {response.StatusCode})。",
                    null,
                    response.StatusCode);
            }

            ReportReceipt? receipt = null;
            if (!string.IsNullOrWhiteSpace(responseJson))
            {
                try { receipt = JsonSerializer.Deserialize<ReportReceipt>(responseJson); }
                catch (JsonException) { }
            }

            return receipt ?? new ReportReceipt
            {
                ReportId = "(旧ホストのため不明)",
                ReportType = payload.ReportType,
                HostName = "(旧ホストのため取得不可)",
                HostIp = hostUri.Host,
                ReceivedAtUtc = DateTime.UtcNow
            };
        }

        public static string BuildDetailedError(
            string operation,
            Exception exception,
            string hostUrl,
            string clientName,
            string packName)
        {
            ArgumentNullException.ThrowIfNull(exception);
            string cause = GetFriendlyCause(exception);
            string action = GetSuggestedAction(exception);
            var chain = new List<string>();
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                chain.Add($"{current.GetType().Name}: {current.Message}");
            }

            var builder = new StringBuilder();
            builder.AppendLine("【何が起きたか】");
            builder.AppendLine(operation);
            builder.AppendLine();
            builder.AppendLine("【考えられる原因】");
            builder.AppendLine(cause);
            builder.AppendLine();
            builder.AppendLine("【確認・対処】");
            builder.AppendLine(action);
            builder.AppendLine();
            builder.AppendLine("【発生情報】");
            builder.AppendLine($"日時: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            builder.AppendLine($"ランチャー: {AppUpdater.CurrentAppVersion}");
            builder.AppendLine($"クライアントPC: {clientName}");
            builder.AppendLine($"対象ホスト: {hostUrl}");
            builder.AppendLine($"対象パック: {(string.IsNullOrWhiteSpace(packName) ? "(未選択)" : packName)}");
            builder.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            builder.AppendLine();
            builder.AppendLine("【例外の連鎖】");
            foreach (string item in chain) builder.AppendLine($"- {item}");
            builder.AppendLine();
            builder.AppendLine("【技術情報（ホストへ送信される内容）】");
            builder.AppendLine(exception.ToString());
            return builder.ToString();
        }

        public static string FormatReceipt(
            ReportReceipt receipt,
            ClientReportPayload payload)
        {
            var builder = new StringBuilder();
            builder.AppendLine("ホストへのレポート送信が完了しました。");
            builder.AppendLine();
            builder.AppendLine("【送信先】");
            builder.AppendLine($"ホストPC名: {receipt.HostName}");
            builder.AppendLine($"ホストIP: {receipt.HostIp}");
            builder.AppendLine($"レポートID: {receipt.ReportId}");
            builder.AppendLine($"受信日時: {receipt.ReceivedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine();
            builder.AppendLine("【送信したレポート】");
            builder.AppendLine($"種類: {GetReportTypeLabel(payload.ReportType)}");
            builder.AppendLine($"クライアントPC名: {payload.ClientName}");
            builder.AppendLine($"クライアントID: {payload.ClientId}");
            builder.AppendLine($"ランチャー: {payload.LauncherVersion}");
            builder.AppendLine($"対象パック: {(string.IsNullOrWhiteSpace(payload.PackName) ? "(未選択)" : payload.PackName)}");
            builder.AppendLine($"発生日時: {payload.OccurredAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine($"概要: {payload.Summary}");
            builder.AppendLine();
            builder.AppendLine("【送信内容】");
            builder.AppendLine(payload.Log);
            return builder.ToString();
        }

        private static string GetFriendlyCause(Exception exception)
        {
            Exception root = GetRootException(exception);
            return root switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                    "ホストまたは外部配布サーバーに、要求したファイル・APIが存在しません（HTTP 404）。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
                    "ホスト側の設定でこの操作が許可されていません（HTTP 403）。",
                HttpRequestException http when http.StatusCode != null =>
                    $"通信先がエラーを返しました（HTTP {(int)http.StatusCode.Value} {http.StatusCode.Value}）。",
                TimeoutException =>
                    "通信または外部プログラムの処理が制限時間内に完了しませんでした。",
                OperationCanceledException =>
                    "処理がキャンセルされたか、通信がタイムアウトしました。",
                UnauthorizedAccessException =>
                    "対象ファイル・フォルダ・機能へのアクセス権限が不足しています。",
                InvalidDataException =>
                    "取得したデータ、manifest、ZIP、またはハッシュの内容が想定形式と一致しません。",
                IOException =>
                    "ファイルが使用中、保存先容量不足、または読み書きに失敗した可能性があります。",
                _ => "処理中に予期しない例外が発生しました。下部の例外情報から具体的な原因を確認できます。"
            };
        }

        private static string GetSuggestedAction(Exception exception)
        {
            Exception root = GetRootException(exception);
            return root switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                    "ホストとクライアントが同じ最新版か、ホストの配信設定・対象ファイル・外部配布URLが有効か確認してください。",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
                    "ホスト側で該当機能をONにしてから再実行してください。",
                HttpRequestException =>
                    "ホストURL、VPN接続、ホストの配信状態を確認してから再実行してください。",
                TimeoutException or OperationCanceledException =>
                    "回線状態とホストの稼働状態を確認し、少し待ってから再実行してください。",
                UnauthorizedAccessException =>
                    "対象ファイルを使用しているアプリを閉じ、必要ならランチャーを管理者として起動してください。",
                IOException =>
                    "Minecraft・公式ランチャーなど対象ファイルを使用するアプリを閉じ、空き容量を確認してください。",
                InvalidDataException =>
                    "再同期してください。繰り返す場合はホスト側でパックmanifestを更新してください。",
                _ => "詳細をコピーしてホスト側の受信ログと照合してください。自動レポート送信結果も続けて表示されます。"
            };
        }

        private static Exception GetRootException(Exception exception)
        {
            while (exception.InnerException != null) exception = exception.InnerException;
            return exception;
        }

        private static string GetReportTypeLabel(string reportType)
        {
            return reportType.Equals("Crash", StringComparison.OrdinalIgnoreCase)
                ? "Minecraftクラッシュレポート"
                : "ランチャーエラーログ";
        }
    }
}
