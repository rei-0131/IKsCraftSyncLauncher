using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using ComboBox=System.Windows.Controls.ComboBox;
using CheckBox=System.Windows.Controls.CheckBox;

namespace IKsCraftSyncLauncher;

public partial class MainWindow
{
    string _requestUrl="";
    static readonly HttpClient RequestClient=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(10)};
    void DiscoveryTools()
    {
        OpsHint.Text="履歴の名前・ID・URLで既出候補を除外します。おすすめはお気に入りと履歴のカテゴリを重視します。";
        var query=Input("名前・検索語");
        var shared=new CheckBox{Content="接続先ホストのプレイ記録を使う（オフでこの PC のホスト記録）",IsChecked=_server==null,
            Foreground=System.Windows.Media.Brushes.White,Margin=new Thickness(0,0,0,8)};
        OpsFields.Children.Add(shared);
        var mc=Input("Minecraft 版","1.20.1");
        var loader=Input("ローダー","Forge");
        var results=new ComboBox{Height=30,Margin=new Thickness(0,0,0,8),DisplayMemberPath="Title",Visibility=Visibility.Collapsed};
        OpsFields.Children.Add(results);
        async Task<ModHistory> History(CancellationToken ct)
        {
            var store=new ModHistoryStore(_settingsService.DataDirectory);
            return shared.IsChecked==true?await store.FetchAsync(HostUrlTextBox.Text,ct):store.LoadHost();
        }
        async Task<string> Search(bool rank,CancellationToken ct)
        {
            results.Visibility=Visibility.Collapsed;
            var h=await History(ct);
            var r=await Discovery.Search(h,query.Text.Trim(),mc.Text.Trim(),loader.Text.Trim(),rank,ct);
            results.ItemsSource=r.Hits;
            if(r.Hits.Count>0){results.Visibility=Visibility.Visible;results.SelectedIndex=0;}
            return $"候補 {r.Hits.Count} 件   履歴 {h.Mods.Count} MOD   {r.Note}\n\n"+
                string.Join("\n\n",r.Hits.Select(x=>x.Title+"    "+x.Category+(rank?"   相性 "+x.Score:"")+"\n"+x.Url));
        }
        Command("未プレイ検索",ct=>Search(false,ct));
        Command("おすすめ",ct=>Search(true,ct));
        Command("年表",async ct=>{
            results.Visibility=Visibility.Collapsed;
            return Discovery.Timeline(await History(ct),query.Text.Trim());
        });
        Command("配布ページ",ct=>{
            if(results.SelectedItem is not Discovery.Hit h || !Discovery.Valid(h.Url)) throw new IOException("検索結果を選択してください。");
            Process.Start(new ProcessStartInfo(h.Url){UseShellExecute=true});
            return Task.FromResult("");
        });
        Command("申請に転記",ct=>{
            if(results.SelectedItem is not Discovery.Hit h) throw new IOException("検索結果を選択してください。");
            _requestUrl=h.Url;OpsNav.SelectedIndex=7;return Task.FromResult("");
        });
    }
    void RequestTools()
    {
        OpsHint.Text="Modrinth または CurseForge の MOD ページを指定してください。受信した URL は自動で開いたり導入したりしません。";
        var url=Input("MOD の URL",_requestUrl);
        var from=Input("表示名",_settings.ClientDisplayName);
        Command("ホストに申請",async ct=>{
            var link=url.Text.Trim();
            if(!Discovery.Valid(link))throw new IOException("公式の MOD ページ URL を指定してください。");
            var endpoint=new Uri(HostUrlTextBox.Text.TrimEnd('/')+"/mod-request");
            if(endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo!="") throw new IOException("接続先を確認してください。");
            var sender=from.Text.Trim();
            if(!AskOps($"{endpoint.Authority} に以下の内容を送信しますか？\n{sender}\n{link}")) return "中止";
            using var req=new HttpRequestMessage(HttpMethod.Post,endpoint);
            req.Headers.Add("X-CraftSync-Action","request");
            req.Content=new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Discovery.Request(DateTime.UtcNow,sender,link)));
            using var response=await RequestClient.SendAsync(req,ct);
            return (int)response.StatusCode switch{201=>"ホストが受け付けました。",409=>"24時間以内に申請済みです。",429=>"時間をおいて再試行してください。",_=>"受付失敗  "+(int)response.StatusCode};
        });
        Command("この PC の受信箱",ct=>{
            var rows=Discovery.Read(_settingsService.DataDirectory);
            return Task.FromResult($"受信 {rows.Count} 件   表示名は申告情報です。\n\n"+string.Join("\n\n",rows.Select(r=>$"{r.Time.ToLocalTime():yyyy/MM/dd HH:mm}  {r.From}\n{r.Url}")));
        });
    }
}
