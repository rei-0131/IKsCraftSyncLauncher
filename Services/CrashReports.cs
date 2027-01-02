using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal static class CrashReports
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    const string Omitted = "\n… 容量制限のため中略 …\n";
    static readonly Regex Chat = new(@"\[(?:CHAT|System CHAT|Not Secure|チャット)\]|(?:^|\s)/(?:login|register|l|msg|tell|w)\s",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    static readonly Regex Signal = new(@"caused by:|failure message:|mod id:|exception|error|fatal|invalid dist|requires |incompatible|description:|failed to|insufficient memory|could not reserve enough space",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    static string Clean(string text)
    {
        if(string.IsNullOrEmpty(text)) return "";
        using var reader=new StringReader(text);
        var filtered=new StringBuilder();
        while(reader.ReadLine() is {} line)
            if(!Chat.IsMatch(line)) filtered.AppendLine(line);
        return BuildDiagnostics.Mask(filtered.ToString().TrimEnd());
    }

    // Bound disk reads even if Minecraft is still appending. Don't send a partial first line from a tail.
    internal static async Task<string> ReadAsync(FileStream stream,bool crash)
    {
        long length=stream.Length;
        int count=(int)Math.Min(length,MaxBytes);
        var buffer=new byte[count];
        int head=length<=count?count:crash?count/2:0;
        if(head>0) await stream.ReadExactlyAsync(buffer.AsMemory(0,head));
        if(head==count) return Encoding.UTF8.GetString(buffer);
        stream.Position=length-(count-head);
        await stream.ReadExactlyAsync(buffer.AsMemory(head));
        int next=Array.IndexOf(buffer,(byte)'\n',head);
        string tail=next<0?"":Encoding.UTF8.GetString(buffer.AsSpan(next+1));
        return head==0?"[容量制限のため末尾のみ]\n"+tail:Encoding.UTF8.GetString(buffer,0,head)+Omitted+tail;
    }

    internal static async Task<string> LatestAsync(string packFolder,DateTime startedUtc)
    {
        try
        {
            string path=SyncClient.GetSafePath(packFolder,"logs/latest.log");
            if(!File.Exists(path)) return "[latest.log がありません]";
            if(File.GetLastWriteTimeUtc(path)<startedUtc.AddSeconds(-3)) return "[起動前の古い latest.log は送信しません]";
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,65536,true);
            if(file.Length==0) return "[latest.log は空です]";
            return await ReadAsync(file,false);
        }
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return "[latest.log を読み取れませんでした]";
        }
    }

    internal static void Sanitize(ClientReportPayload payload)
    {
        payload.Summary=BuildDiagnostics.Mask(payload.Summary??"");
        payload.Log=Clean(payload.Log);
        payload.LatestLog=Clean(payload.LatestLog);
        payload.Cause=payload.Advice="";
    }

    internal static byte[] Serialize(ClientReportPayload payload)
    {
        Sanitize(payload);
        // The host limits the complete serialized JSON, including UTF-8 escapes and metadata.
        while(true)
        {
            var body=JsonSerializer.SerializeToUtf8Bytes(payload);
            if(body.Length<=MaxBytes) return body;
            if(Math.Max(payload.Log.Length,payload.LatestLog.Length)<512)
                throw new InvalidDataException("レポートの付加情報が大きすぎます。");
            if(payload.LatestLog.Length>=payload.Log.Length)
                payload.LatestLog="[容量制限のため末尾のみ]\n"+payload.LatestLog[(payload.LatestLog.Length/3)..];
            else
            {
                int keep=payload.Log.Length/3;
                payload.Log=payload.Log[..keep]+Omitted+payload.Log[^keep..];
            }
        }
    }

    internal static string Logs(ClientReportPayload report) =>
        $"【クラッシュレポート】\n{report.Log}\n\n【logs/latest.log】\n"+
        (string.IsNullOrWhiteSpace(report.LatestLog)?"[添付なし]":report.LatestLog);

    static string Evidence(string text)
    {
        using var reader=new StringReader(text);
        var lines=new Queue<string>();
        while(reader.ReadLine() is {} line)
        {
            if(!Signal.IsMatch(line)) continue;
            if(lines.Count>=100) lines.Dequeue();
            lines.Enqueue(line[..Math.Min(line.Length,600)].Trim());
        }
        return string.Join('\n',lines);
    }

    internal static void Analyze(ClientReportPayload report,string directory)
    {
        const string unknown="ログから原因を特定できませんでした。";
        string cause=unknown,advice="パックの参加準備チェックを実行し、直前の変更と最初の Caused by 行を確認してください。";
        var sources=new[]{("クラッシュレポート",Evidence(report.Log)),("latest.log",Evidence(report.LatestLog))};
        foreach(var (name,lines) in sources)
        {
            if(lines=="") continue;
            var (reason,action)=BuildDiagnostics.Diagnose(new InvalidDataException(unknown),lines);
            if(reason==unknown && Regex.IsMatch(lines,@"(?i)glfw error|opengl error|pixel format not accelerated"))
            {
                reason="グラフィック環境の初期化または描画でエラーが発生しました。";
                action="GPU ドライバーの対応状況を確認し、シェーダーや描画系 MOD を外したテスト構成で確認してください。";
            }
            if(reason==unknown && Regex.IsMatch(lines,@"(?i)ModLoadingException|ModResolutionException|Mod loading error|Failed to load mods|incompatible mod"))
            {
                // Keep looking for the exact missing dependency in the companion log.
                cause="MOD の読み込みに失敗しました。";
                advice="関連行にある MOD と前提ライブラリの対応版を確認し、パックを再同期してください。\n判定元  "+name;
                continue;
            }
            if(reason==unknown) continue;
            cause=reason;
            advice=action+"\n判定元  "+name;
            break;
        }
        if(cause!=unknown)
        {
            try
            {
                var prior=RevisionTools.Remember(directory,cause,"",false);
                if(prior!="") advice+="\n過去に保存した対処  "+prior;
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        string evidence=string.Join("\n",sources.SelectMany(s=>s.Item2.Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Where(l=>Regex.IsMatch(l,@"(?i)caused by:|failure message:|mod id:|fatal|exception|error"))
            .Distinct().Take(3).Select(l=>s.Item1+"  "+l[..Math.Min(240,l.Length)])));
        report.Cause=cause;
        report.Advice=advice+(evidence==""?"":"\n\n【関連する行】\n"+evidence);
    }
}
