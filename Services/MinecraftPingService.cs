using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    public class PingResult
    {
        public int OnlinePlayers { get; set; } = 0;
        public int MaxPlayers { get; set; } = 0;
        public List<string> PlayerNames { get; set; } = new List<string>();
    }

    public class MinecraftPingService
    {
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
        private const int MaxPacketLength = 1024 * 1024;
        private const int MaxJsonLength = 1024 * 1024;

        // サーバーにPingを送り、人数やプレイヤー名を取得する
        public async Task<PingResult?> PingAsync(
            string host = "127.0.0.1",
            int port = 25565,
            CancellationToken cancellationToken = default)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DefaultTimeout);
            CancellationToken operationToken = timeoutCts.Token;

            try
            {
                if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("ホスト名が空です。", nameof(host));
                if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

                using var tcp = new TcpClient();
                await tcp.ConnectAsync(host, port, operationToken).ConfigureAwait(false);
                using var stream = tcp.GetStream();

                // 1. ハンドシェイク要求 (マイクラ特有のプロトコル)
                using var handshakeData = new MemoryStream();
                WriteVarInt(handshakeData, 0x00);
                WriteVarInt(handshakeData, -1);
                byte[] hostBytes = Encoding.UTF8.GetBytes(host);
                WriteVarInt(handshakeData, hostBytes.Length);
                handshakeData.Write(hostBytes, 0, hostBytes.Length);
                handshakeData.WriteByte((byte)(port >> 8));
                handshakeData.WriteByte((byte)port);
                WriteVarInt(handshakeData, 1);

                using var requestData = new MemoryStream();
                WriteVarInt(requestData, checked((int)handshakeData.Length));
                handshakeData.Position = 0;
                handshakeData.CopyTo(requestData);

                // 2. ステータス要求 (packet length = 1, packet id = 0)
                WriteVarInt(requestData, 1);
                WriteVarInt(requestData, 0x00);
                await stream.WriteAsync(requestData.ToArray(), operationToken).ConfigureAwait(false);

                // 3. 応答(JSON)の受信
                (int packetLength, _) = await ReadVarIntAsync(stream, operationToken).ConfigureAwait(false);
                if (packetLength <= 0 || packetLength > MaxPacketLength)
                    throw new InvalidDataException($"不正なステータス応答長です: {packetLength}");

                (int packetId, int packetIdBytes) = await ReadVarIntAsync(stream, operationToken).ConfigureAwait(false);
                if (packetId != 0x00) throw new InvalidDataException($"不正なパケットIDです: {packetId}");

                (int jsonLength, int jsonLengthBytes) = await ReadVarIntAsync(stream, operationToken).ConfigureAwait(false);
                if (jsonLength < 0 || jsonLength > MaxJsonLength)
                    throw new InvalidDataException($"不正なJSON長です: {jsonLength}");
                if (packetIdBytes + jsonLengthBytes + jsonLength != packetLength)
                    throw new InvalidDataException("ステータス応答のパケット長が一致しません。");

                byte[] jsonBytes = new byte[jsonLength];
                await ReadExactlyAsync(stream, jsonBytes, operationToken).ConfigureAwait(false);

                var result = new PingResult();
                using var doc = JsonDocument.Parse(jsonBytes);
                var playersObj = doc.RootElement.GetProperty("players");

                result.OnlinePlayers = playersObj.GetProperty("online").GetInt32();
                result.MaxPlayers = playersObj.GetProperty("max").GetInt32();

                // 参加中のプレイヤー名リストがあれば取得
                if (playersObj.TryGetProperty("sample", out var sampleArray))
                {
                    foreach (var player in sampleArray.EnumerateArray())
                    {
                        result.PlayerNames.Add(player.GetProperty("name").GetString() ?? "");
                    }
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 接続失敗、タイムアウト、または不正な応答は「取得不能」として扱う。
                return null;
            }
        }

        // --- マイクラ用通信ヘルパー (VarInt変換) ---
        private static void WriteVarInt(Stream stream, int value)
        {
            while ((value & 128) != 0)
            {
                stream.WriteByte((byte)(value & 127 | 128));
                value = (int)((uint)value >> 7);
            }
            stream.WriteByte((byte)value);
        }

        private static async ValueTask<(int Value, int BytesRead)> ReadVarIntAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            int value = 0;
            byte[] singleByte = new byte[1];

            for (int byteIndex = 0; byteIndex < 5; byteIndex++)
            {
                await ReadExactlyAsync(stream, singleByte, cancellationToken).ConfigureAwait(false);
                byte current = singleByte[0];
                value |= (current & 0x7F) << (byteIndex * 7);
                if ((current & 0x80) == 0) return (value, byteIndex + 1);
            }

            throw new InvalidDataException("VarIntが5バイトを超えています。");
        }

        private static async ValueTask ReadExactlyAsync(
            Stream stream,
            Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer[totalRead..], cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("ステータス応答の途中で接続が切断されました。");
                totalRead += read;
            }
        }
    }
}
