using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace IKsCraftSyncLauncher.Services;

internal sealed class ServerWatch(string data)
{
    static readonly HttpClient Http=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(8),MaxResponseContentBufferSize=8*1024*1024};
    static string Secret=>Path.Combine(PackAudit.Home,"credentials","discord.bin");
    internal static bool HasHook=>File.Exists(Secret);
    internal static string Delivery {get;private set;}="未送信";
    static bool Valid(string hook)=>Regex.IsMatch(hook,@"\Ahttps://discord\.com/api/webhooks/\d{16,22}/[a-zA-Z0-9_-]{40,160}\z");
    internal static void Set(string hook)
    {
        if(!Valid(hook)) throw new InvalidDataException("Discord Webhook の形式を確認してください。");
        Directory.CreateDirectory(Path.GetDirectoryName(Secret)!);
        File.WriteAllBytes(Secret,ProtectedData.Protect(Encoding.UTF8.GetBytes(hook),null,DataProtectionScope.CurrentUser));
    }
    internal static async Task NotifyAsync(string text)
    {
        try
        {
            var hook=Encoding.UTF8.GetString(ProtectedData.Unprotect(await File.ReadAllBytesAsync(Secret),null,DataProtectionScope.CurrentUser));
            using var response=await Send(Http,hook,text);
            Delivery=DateTime.Now.ToString("HH:mm:ss")+"  HTTP "+(int)response.StatusCode;
        }
        catch {Delivery="送信失敗  Webhook と接続を確認してください。";}
    }
    internal static Task<HttpResponseMessage> Send(HttpClient client,string hook,string text)
    {
        if(!Valid(hook)) throw new InvalidDataException();
        return client.PostAsJsonAsync(hook,new {content="CraftSync  "+BuildDiagnostics.Mask(text),allowed_mentions=new {parse=Array.Empty<string>()}});
    }
    internal record Point(string Profile,DateTime At,double? Tps,double? Mspt,double? Mb);
    internal record Player(string Profile,string Name,DateTime Last,double Seconds,int Visits);
    internal sealed class Stats
    {
        public List<Player> Players {get;set;}=[];
        public List<Point> Points {get;set;}=[];
    }
    readonly string file=Path.Combine(data,"server-statistics.json");
    internal Stats Current {get;private set;}=new();
    readonly Dictionary<string,string> states=[];
    readonly Dictionary<string,HashSet<string>> present=[];
    DateTime started=DateTime.UtcNow;
    readonly HashSet<string> crashes=[];
    internal string Status="配信開始後にローカルダッシュボードを監視します。";
    bool loaded,busy;

    internal void Load()
    {
        if(loaded) return;
        if(File.Exists(file)) Current=JsonSerializer.Deserialize<Stats>(File.ReadAllText(file))??new();
        loaded=true;
    }
    internal async Task Poll(string url,bool notify)
    {
        if(busy) return;
        busy=true;
        try
        {
            Load();
            if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)|| !uri.IsLoopback || uri.Scheme!="http" || uri.UserInfo!="")
                throw new IOException("同じ PC のダッシュボードを設定してください。");
            using var response=await Http.GetAsync(new Uri(uri,"/api/state"));
            response.EnsureSuccessStatusCode();
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            var messages=Observe(json.RootElement,DateTime.UtcNow);
            if(notify) foreach(var msg in messages) _=NotifyAsync(msg);
            Directory.CreateDirectory(data);
            await File.WriteAllTextAsync(file+".tmp",JsonSerializer.Serialize(Current));
            File.Move(file+".tmp",file,true);
        }
        catch(Exception ex) {Status="ダッシュボードの取得・記録失敗  "+ex.Message;}
        finally {busy=false;}
    }
    internal List<string> Observe(JsonElement root,DateTime at)
    {
        var messages=new List<string>();
        var active=new List<string>();
        foreach(var p in root.Field("profiles").Items())
        {
            string name=p.Text("name"), id=p.Text("id"),state=p.Text("state");
            if(states.TryGetValue(id,out var old) && state!=old)
            {
                if(state=="running") messages.Add(name+"  起動完了");
                if(state=="stopped") messages.Add(name+(p.Text("startup_error").Length>0?"  起動失敗":"  停止"));
            }
            states[id]=state;
            foreach(var e in p.Field("events").Items())
                if(e.Text("kind")=="error" && Regex.IsMatch(e.Text("text"),"(?i)crash report|exception in server tick loop|failed to start the minecraft server") &&
                    e.Field("at").GetDouble()>=new DateTimeOffset(started).ToUnixTimeSeconds() && crashes.Add(id+e.Text("at")))
                    messages.Add(name+"  クラッシュの兆候を検出しました。サーバーログを確認してください。");
            if(state!="running"){present.Remove(id);continue;}
            static double? Number(JsonElement value)=>value.ValueKind==JsonValueKind.Number && value.TryGetDouble(out double v) && double.IsFinite(v)?v:null;
            var t=p.Field("tps");
            Current.Points.Add(new(name,at,Number(t.Field("tps")),Number(t.Field("mspt")),Number(p.Field("java").Field("rss_mb"))));
            var names=p.Field("players");
            active.Add(name+(names.ValueKind==JsonValueKind.Array?"":"  参加者情報なし"));
            if(names.ValueKind!=JsonValueKind.Array) continue;
            var now=names.Items().Select(n=>n.ToString()).Where(s=>s.Length is >0 and <=64).ToHashSet();
            foreach(var user in now)
            {
                int i=Current.Players.FindIndex(x=>x.Profile==name && x.Name==user);
                var last=i<0?new Player(name,user,at,0,0):Current.Players[i];
                double gap=(at-last.Last).TotalSeconds;
                bool same=present.TryGetValue(id,out var set) && set.Contains(user) && gap is >=0 and <=45;
                var value=new Player(name,user,at,last.Seconds+(same?gap:0),last.Visits+(same?0:1));
                if(i<0) Current.Players.Add(value);else Current.Players[i]=value;
            }
            present[id]=now;
        }
        Current.Points=Current.Points.TakeLast(720).ToList();
        Status=at.ToLocalTime().ToString("HH:mm:ss")+"  "+(active.Count==0?"稼働中のサーバーなし":string.Join(" / ",active));
        return messages;
    }
}
