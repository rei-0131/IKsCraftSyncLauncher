using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// 接続方式に依存しないホストURLの正規化と表示補助。
    /// Portholeは参加側のlocalhost、Hamachiはホスト側の25.xアドレスを使用する。
    /// </summary>
    public static class HostConnectionService
    {
        public const string PortholeMode = "Porthole";
        public const string HamachiMode = "Hamachi";

        /// <summary>このアプリが使う配信ポート。ポートの数字の所有者はここ(他は参照のみ)。</summary>
        public const int DefaultPort = 9123;

        /// <summary>ホスト側 HttpListener の既定プレフィックス。</summary>
        public static string DefaultListenPrefix => $"http://*:{DefaultPort}/";

        /// <summary>Portholeで参加側が入力するURL(参加PC自身のlocalhostがホストへ転送される)。</summary>
        public static string DefaultPortholeUrl => $"http://localhost:{DefaultPort}";

        /// <summary>Hamachiで使うホスト側のURL(このPCの25.xアドレスが見つかった場合のみ)。</summary>
        public static string BuildHamachiUrl(string address) => $"http://{address}:{DefaultPort}";

        /// <summary>
        /// このPCのHamachiアドレス(25.x.x.x)を探す。見つからなければnull。
        /// ホスト側が「これを指定する」でHamachiのURLを作れるか判断するために使う。
        /// </summary>
        public static string? FindLocalHamachiAddress()
        {
            try
            {
                foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (network.OperationalStatus != OperationalStatus.Up) continue;
                    if (network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    foreach (UnicastIPAddressInformation address in network.GetIPProperties().UnicastAddresses)
                    {
                        if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] bytes = address.Address.GetAddressBytes();
                        if (bytes.Length == 4 && bytes[0] == 25)
                            return address.Address.ToString();
                    }
                }
            }
            catch
            {
                // 取得に失敗した場合は「Hamachiアドレスが無い」と同じ扱いにする(共有コード作成就否の判断にだけ使う)。
            }
            return null;
        }

        public static string NormalizeMode(string? mode, string? url = null)
        {
            if (string.Equals(mode, HamachiMode, StringComparison.OrdinalIgnoreCase))
                return HamachiMode;
            if (IsHamachiUrl(url))
                return HamachiMode;
            return PortholeMode;
        }

        public static string NormalizeUrl(string? url)
        {
            string normalized = string.IsNullOrWhiteSpace(url)
                ? DefaultPortholeUrl
                : url.Trim();
            if (!normalized.Contains("://", StringComparison.Ordinal))
                normalized = "http://" + normalized;
            return normalized.TrimEnd('/');
        }

        public static bool IsHamachiUrl(string? url)
        {
            if (!Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out Uri? uri))
                return false;
            if (!IPAddress.TryParse(uri.Host, out IPAddress? address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                return false;
            byte[] bytes = address.GetAddressBytes();
            return bytes.Length == 4 && bytes[0] == 25;
        }

        public static string GetHint(string? mode) =>
            NormalizeMode(mode) == HamachiMode
                ? $"Hamachi: ホストPCの25.x.x.x:{DefaultPort}を入力"
                : $"Porthole: 参加側の127.0.0.1:{DefaultPort}を入力";

        public static string GetDiagnosticLabel(string? mode) =>
            NormalizeMode(mode) == HamachiMode ? "Hamachi" : "Porthole";
    }
}
