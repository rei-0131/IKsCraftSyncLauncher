using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using IKsCraftSyncLauncher.Services;
using Brushes=System.Windows.Media.Brushes;
using Path=System.IO.Path;
using Color=System.Windows.Media.Color;

namespace IKsCraftSyncLauncher;

public partial class MainWindow
{
    bool _graph;
    string ClientsReport()
    {
        if(_server==null) return "ホストで配信を開始してください。";
        var clients=_server.GetConnectedClients();
        var lines=new List<string>{$"接続 {clients.Count} 台   配信 {_settings.SharedPacks.Count(p=>p.IsSharing)} パック\n"};
        foreach(var c in clients)
        {
            var host=_settings.SharedPacks.FirstOrDefault(p=>p.Name==c.PackName && p.IsSharing);
            var current=ClientPackDownloads.Where(x=>x.ClientId==c.ClientId).MaxBy(x=>x.LastUpdatedUtc);
            var label=host==null?"対象外":host.PackVersion==c.PackVersion?"版一致":$"要更新 → v{host.PackVersion}";
            lines.Add($"{c.ClientName}   {c.PackName} v{c.PackVersion}   {label}   {c.LastSeen:HH:mm:ss}");
            if(current!=null) lines.Add($"    {current.PackName}  {current.PercentageText}  {current.StatusText}   {current.SpeedText}");
        }
        lines.Add("\n同期セッション");
        lines.AddRange(ClientPackDownloads.OrderByDescending(x=>x.LastUpdatedUtc).Select(x=>$"{x.ClientDisplay}   {x.PackName}   {x.PercentageText}   {x.StatusText}   {x.FilesProgressText}"));
        lines.Add("\n接続履歴");
        lines.AddRange(_settingsService.LoadSettings().KnownClients.Where(x=>!clients.Any(c=>c.ClientId==x.ClientId)).OrderByDescending(x=>x.LastSeenUtc).Select(x=>x.ToString()));
        return string.Join("\n",lines);
    }
    void ServerTools()
    {
        OpsHint.Text="配信中はパック構築のダッシュボード URL を約12秒ごとに確認します。参加時間は名前を取得できた区間の推計です。";
        var password=new PasswordBox{Height=29,MaxLength=250,VerticalContentAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,0,10),
            ToolTip="Discord Webhook URL（登録済みなら空欄）"};
        var row=new DockPanel();
        row.Children.Add(new TextBlock{Text="Webhook 変更",Width=120,Margin=new Thickness(0,4,0,0)});
        row.Children.Add(password);OpsFields.Children.Add(row);
        Command("負荷グラフ",async ct=>{
            await _watch.Poll(_settings.Builder.Dashboard,_server!=null && _settings.DiscordEnabled);
            _graph=true;Plot();return "";
        });
        Command("プレイヤー統計",ct=>{
            _graph=false;OpsChart.Visibility=Visibility.Collapsed;
            _watch.Load();
            return Task.FromResult(_watch.Status+"\n\n累計観測時間   参加回数   最終確認\n"+string.Join("\n",_watch.Current.Players.OrderByDescending(p=>p.Seconds).Select(p=>
                $"{p.Profile}   {p.Name}   {TimeSpan.FromSeconds(p.Seconds).TotalHours:F2} 時間   {p.Visits} 回   {p.Last.ToLocalTime():yyyy/MM/dd HH:mm}")));
        });
        Command("Discord 通知 ON",ct=>{
            string hook=password.Password.Trim();password.Clear();
            if(hook!="") ServerWatch.Set(hook);
            if(!ServerWatch.HasHook) throw new IOException("Webhook URL を入力してください。");
            _settings.DiscordEnabled=true;_settingsService.SaveSettings(_settings);
            return Task.FromResult("通知を有効にしました。");
        });
        Command("通知 OFF",ct=>{_settings.DiscordEnabled=false;_settingsService.SaveSettings(_settings);return Task.FromResult("通知を停止しました。");});
        OpsReport.Text=DiscordStatus()+"\n配信中の起動・停止・クラッシュ検出とパックの公開・更新を通知します。ログ本文やユーザー名は送りません。\n\n負荷グラフは最新のサーバーの直近120点を表示します。取得できない値は欠測扱いです。";
    }
    string DiscordStatus()=>$"Discord   {(ServerWatch.HasHook?"登録済み":"未登録")}   通知 {(_settings.DiscordEnabled?"ON":"OFF")}   {ServerWatch.Delivery}";
    void Plot()
    {
        OpsChart.Children.Clear();
        var points=_watch.Current.Points;
        var samples=points.Where(p=>p.Profile==points.LastOrDefault()?.Profile).TakeLast(120).ToList();
        OpsChart.Visibility=samples.Count==0?Visibility.Collapsed:Visibility.Visible;
        static string F(double? n)=>n?.ToString("0.0")??"—";
        OpsReport.Text=_watch.Status+"\n"+DiscordStatus()+"\n\n時刻                 TPS           MSPT          Java MB\n"+
            string.Join("\n",samples.AsEnumerable().Reverse().Select(p=>$"{p.At.ToLocalTime():HH:mm:ss}           {F(p.Tps),6}          {F(p.Mspt),7}           {F(p.Mb),8}"));
        if(samples.Count==0)return;
        void Series(int index,string name,Func<ServerWatch.Point,double?> get,double min,string hex)
        {
            var brush=new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
            var max=Math.Max(min,samples.Max(get)??0);
            double y=index*51;
            var label=new TextBlock{Text=name+"\n"+F(get(samples.Last())),Foreground=brush,FontSize=13};
            OpsChart.Children.Add(label);Canvas.SetLeft(label,10);Canvas.SetTop(label,y+7);
            System.Windows.Point? prev=null;
            for(int i=0;i<samples.Count;i++)
            {
                if(get(samples[i]) is not double v){prev=null;continue;}
                var pt=new System.Windows.Point(100+Math.Max(1,OpsChart.ActualWidth-112)*i/Math.Max(1,samples.Count-1),y+45-37*Math.Clamp(v/max,0,1));
                if(i>0 && (samples[i].At-samples[i-1].At).TotalSeconds>45) prev=null;
                var a=prev??new System.Windows.Point(pt.X-2,pt.Y);
                OpsChart.Children.Add(new Line{X1=a.X,Y1=a.Y,X2=pt.X,Y2=pt.Y,Stroke=brush,StrokeThickness=2});
                prev=pt;
            }
        }
        Series(0,"TPS",p=>p.Tps,20,"#77E7CB");
        Series(1,"MSPT",p=>p.Mspt,50,"#FFCA77");
        Series(2,"Java MB",p=>p.Mb,1024,"#96B9FF");
    }
    void StorageTools()
    {
        OpsHint.Text="導入済みパックの容量と最終更新、再開用データ、旧版 MOD を確認します。ゲームのワールドは削除しません。";
        Command("容量を調べる",ct=>{
            var root=_settings.ClientInstancesFolder;
            var recent=_settings.RecentPacks.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Task.Run(()=>{
                if(!Directory.Exists(root)) throw new IOException("クライアントの保存先を設定してください。");
                var rows=new List<string>();
                foreach(string dir in Directory.GetDirectories(root))
                {
                    ct.ThrowIfCancellationRequested();
                    var manifest=Path.Combine(dir,"manifest_local.json");
                    if(!File.Exists(manifest) && !Directory.Exists(Path.Combine(dir,".craftsync-staging"))) continue;
                    var files=BuildFiles.Files(dir).Select(f=>new FileInfo(f)).ToArray();
                    long Size(string path)=>files.Where(f=>f.FullName.StartsWith(Path.Combine(dir,path)+"\\",StringComparison.OrdinalIgnoreCase)).Sum(f=>f.Length)/1048576;
                    string name=Path.GetFileName(dir);
                    rows.Add($"{name}   {files.Sum(f=>f.Length)/1048576:N0} MB   {(recent.Contains(name)?"最近使用":"最近の一覧外")}\n"+
                        $"  MOD {Size("mods")} MB   再開用 {Size(".craftsync-staging")} MB   旧版 {Size(".craftsync/replaced-mods")} MB\n  "+
                        (File.Exists(manifest)?"同期記録 "+File.GetLastWriteTime(manifest).ToString("yyyy/MM/dd HH:mm"):"未完了"));
                }
                string cache=Path.Combine(_settingsService.DataDirectory,"mod-cache");
                var old=BuildFiles.Files(cache).Select(f=>new FileInfo(f)).Where(f=>f.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-30)).ToList();
                return $"30日以上前の MOD キャッシュ   {old.Count} 件  {old.Sum(x=>x.Length)/1048576:N1} MB\n\n"+string.Join("\n\n",rows);
            },ct);
        });
        Command("古い画像を整理",async ct=>{
            var cache=Path.Combine(_settingsService.DataDirectory,"mod-cache","icons");
            var files=BuildFiles.Files(cache).Where(f=>f.EndsWith(".img") && File.GetLastWriteTimeUtc(f)<DateTime.UtcNow.AddDays(-30)).ToArray();
            if(files.Length==0 || !AskOps($"30日以上前のキャッシュ画像 {files.Length} 件を削除しますか？"))return "削除なし";
            await Task.Run(()=>{foreach(var f in files){ct.ThrowIfCancellationRequested(); File.Delete(f);}},ct);
            return $"画像 {files.Length} 件を削除しました。";
        });
        Command("ワールドを保管",async ct=>{
            var pack=SharedPacksListBox.SelectedItem as Models.SharedPack??throw new IOException("ホストタブでパックを選択してください。");
            if(!AskOps(pack.Name+" のサーバーを停止した状態でワールドを保管します。直近2世代を保持します。続行しますか？")) return "中止";
            var result=await Task.Run(()=>RevisionTools.Backup(pack.ServerFolderPath,ct),ct);
            return result==""?"サーバーフォルダまたはワールドが見つかりません。":result;
        });
    }
}
