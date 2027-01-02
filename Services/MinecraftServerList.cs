using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace IKsCraftSyncLauncher.Services;

/// <summary>Java 版の非圧縮 NBT を編集する。対象外のタグは文字列を含め元のバイト列を維持する。</summary>
internal static class MinecraftServerList
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1,1);

    internal static string Address(string hostUrl)
    {
        if (string.IsNullOrWhiteSpace(hostUrl) ||
            !Uri.TryCreate(HostConnectionService.NormalizeUrl(hostUrl), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo != "" ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new InvalidDataException("ホスト URL を確認してください。");
        // 9123 等は配信用。ゲームではホストだけを登録し、IPv6 は角括弧を残す。
        return uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
    }

    internal static async Task<string> UpdateAsync(string folder, string hostUrl)
    {
        string address = Address(hostUrl);
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string path = SyncClient.GetSafePath(folder, "servers.dat");
            bool exists = File.Exists(path);
            byte[] original;
            if (exists)
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                if (stream.Length > MaxBytes) throw new InvalidDataException("servers.dat が大きすぎます。");
                original = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(original).ConfigureAwait(false);
            }
            else original = [10, 0, 0, 0];

            byte[] updated = new Editor(original, address).Run();
            if (updated.AsSpan().SequenceEqual(original)) return address;

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, updated).ConfigureAwait(false);
                if (exists)
                {
                    var backup = SyncClient.GetSafePath(folder, "servers.dat.craftsync.bak");
                    File.Replace(temp, path, backup);
                }
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return address;
        }
        finally { Gate.Release(); }
    }

    private sealed class Editor(byte[] data, string address)
    {
        private int pos;
        private int budget = 1_000_000;
        private readonly MemoryStream output = new();

        private static InvalidDataException Invalid() => new("servers.dat の形式を確認できません。");
        private ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > data.Length - pos) throw Invalid();
            var slice = data.AsSpan(pos,length);
            pos += length;
            return slice;
        }
        private int Byte() => Take(1)[0];
        private int Count()
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(Take(4));
            if (n < 0 || n > data.Length - pos) throw Invalid();
            return n;
        }
        private ReadOnlySpan<byte> StringBytes() => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));

        private void Skip(int type, int depth = 0)
        {
            if (depth > 64 || --budget < 0) throw Invalid();
            switch (type)
            {
                case 1: Take(1); break;
                case 2: Take(2); break;
                case 3 or 5: Take(4); break;
                case 4 or 6: Take(8); break;
                case 7: Take(Count()); break;
                case 8: StringBytes(); break;
                case 9:
                    int item = Byte(), count = Count();
                    for (int i=0; i<count; i++) Skip(item,depth+1);
                    break;
                case 10:
                    while (Byte() is int tag && tag != 0)
                    {
                        StringBytes();
                        Skip(tag,depth+1);
                    }
                    break;
                case 11: Take(Count()*4); break;
                case 12: Take(Count()*8); break;
                default: throw Invalid();
            }
        }

        private void WriteString(string value)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            Span<byte> length = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length,checked((ushort)bytes.Length));
            output.Write(length);
            output.Write(bytes);
        }

        private void WriteTarget()
        {
            output.WriteByte(8); WriteString("name"); WriteString("IKs");
            output.WriteByte(8); WriteString("ip"); WriteString(address);
            output.WriteByte(1); WriteString("hidden"); output.WriteByte(0);
            output.WriteByte(0);
        }

        private void ServerList(bool existing)
        {
            int type = existing ? Byte() : 10;
            int count = existing ? Count() : 0;
            if (type != 10 && !(type == 0 && count == 0) || count > 100_000) throw Invalid();
            output.WriteByte(9); WriteString("servers"); output.WriteByte(10);
            int countAt = (int)output.Position;
            output.Write(new byte[4]);
            bool found = false;
            for (int i=0; i<count; i++)
            {
                int start = pos;
                long mark = output.Position;
                bool target = false;
                while (true)
                {
                    int field = pos;
                    int tag = Byte();
                    if (tag == 0) break;
                    var key = StringBytes();
                    if (tag == 8 && key.SequenceEqual("name"u8))
                    {
                        var name = StringBytes();
                        target = name.Length == 3 && Encoding.ASCII.GetString(name).Equals("IKs",StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    Skip(tag);
                    if (!key.SequenceEqual("ip"u8) && !key.SequenceEqual("hidden"u8))
                        output.Write(data,field,pos-field);
                }
                if (target && !found)
                {
                    WriteTarget();
                    found=true;
                }
                else
                {
                    output.Position=mark;
                    output.SetLength(mark);
                    output.Write(data,start,pos-start);
                }
            }
            if (!found) { WriteTarget(); count++; }
            BinaryPrimitives.WriteInt32BigEndian(output.GetBuffer().AsSpan(countAt,4),count);
        }

        internal byte[] Run()
        {
            if (Byte()!=10) throw Invalid();
            StringBytes();
            output.Write(data,0,pos);
            bool listed=false;
            while (true)
            {
                int start=pos;
                int tag=Byte();
                if (tag==0) break;
                if (StringBytes().SequenceEqual("servers"u8))
                {
                    if (listed || tag!=9) throw Invalid();
                    ServerList(true);
                    listed=true;
                }
                else
                {
                    Skip(tag);
                    output.Write(data,start,pos-start);
                }
            }
            if (pos!=data.Length) throw Invalid();
            if (!listed) ServerList(false);
            output.WriteByte(0);
            return output.ToArray();
        }
    }
}
