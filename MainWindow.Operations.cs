using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Diagnostics;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using Button=System.Windows.Controls.Button;
using TextBox=System.Windows.Controls.TextBox;
using ComboBox=System.Windows.Controls.ComboBox;
using Brushes=System.Windows.Media.Brushes;
using Color=System.Windows.Media.Color;
using MessageBox=System.Windows.MessageBox;

namespace IKsCraftSyncLauncher;

public partial class MainWindow
{
    internal MainWindow(AppSettings preview,SettingsService service)
    {
        InitializeComponent();
        _settings=preview;
        _settingsService=service;
        _watch=new ServerWatch(service.DataDirectory);
        _pingTimer=new System.Windows.Threading.DispatcherTimer();
        _isShuttingDown=true;
        OperationsTab.IsSelected=true;
        OpsLoaded(this,new RoutedEventArgs());
    }
    ServerWatch _watch=null!;
    DateTime _nextPoll;
    CancellationTokenSource? _opsCts;
    (string Host,string Pack)? _reservation;
    string _cause="";
    readonly string[] _pages=["MOD 構成診断","障害・解決履歴","参加準備・予約","配信・同期状況","サーバー負荷","ストレージ","MOD 探索・年表","導入リクエスト","日本語化"];
    void OpsTick()
    {
        if(_server!=null && DateTime.UtcNow>=_nextPoll)
        {
            _nextPoll=DateTime.UtcNow.AddSeconds(12);
            _=_watch.Poll(_settings.Builder.Dashboard,_settings.DiscordEnabled);
        }
        if(!OperationsTab.IsSelected || _opsCts!=null) return;
        if(OpsNav.SelectedIndex==3) OpsReport.Text=ClientsReport();
        if(OpsNav.SelectedIndex==4 && _graph) Plot();
    }
    async void OfferReservedPack()
    {
        if(_reservation is not {} target || target.Host!=HostUrlTextBox.Text || _syncCts!=null) return;
        _reservation=null;
        ShowTrayNotification("予約したサーバーが起動しました",target.Pack);
        if(AskOps(target.Pack+" の参加予約です。同期・起動画面へ進みますか？")) await RunPackFlowAsync(target.Pack);
    }
    bool AskOps(string question)=>MessageBox.Show(this,question,"CraftSync",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
    void OpsLoaded(object sender,RoutedEventArgs e)
    {
        if(OpsNav.ItemsSource==null){OpsNav.ItemsSource=_pages;OpsNav.SelectedIndex=0;}
        var paths=_settings.SharedPacks.SelectMany(p=>new[]{p.FolderPath,p.ServerFolderPath})
            .Concat(_settings.Builder.Recipes.Select(p=>p.Source)).ToList();
        if(Directory.Exists(_settings.ClientInstancesFolder))
        {
            try{paths.AddRange(Directory.GetDirectories(_settings.ClientInstancesFolder).Where(p=>Directory.Exists(Path.Combine(p,"mods"))));}
            catch(Exception ex){OpsState.Text=ex.Message;}
        }
        string before=OpsPath.Text;
        OpsPath.ItemsSource=paths.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if(!string.IsNullOrEmpty(before)) OpsPath.Text=before;
        else if(OpsPath.Items.Count>0) OpsPath.SelectedIndex=0;
    }
    void OpsBrowse(object sender,RoutedEventArgs e)
    {
        var picker=new Microsoft.Win32.OpenFolderDialog{Title="mods または logs があるフォルダを選択"};
        if(picker.ShowDialog(this)==true) OpsPath.Text=picker.FolderName;
    }
    void OpsCancel(object sender,RoutedEventArgs e)=>_opsCts?.Cancel();
    void OpsCopy(object sender,RoutedEventArgs e)=>OpsState.Text=BuildFailureWindow.Copy(BuildDiagnostics.Mask(OpsReport.Text))?"コピーしました":"コピーできません。";
    TextBox Input(string label,string initial="")
    {
        var row=new DockPanel{Margin=new Thickness(0,0,0,8)};
        row.Children.Add(new TextBlock{Text=label,Width=124,VerticalAlignment=VerticalAlignment.Center});
        var box=new TextBox{Text=initial,Height=30};
        row.Children.Add(box);OpsFields.Children.Add(row);
        return box;
    }
    void Command(string name,Func<CancellationToken,Task<string>> job)
    {
        var button=new Button{Content=name,MinWidth=Math.Max(90,name.Length*15+28),Height=34,Margin=new Thickness(0,0,8,7),
            Background=new SolidColorBrush(OpsActions.Children.Count==0?Color.FromRgb(22,115,103):Color.FromRgb(55,72,101))};
        button.Click+=async (_,_)=>{
            if(_opsCts!=null) return;
            using var cts=new CancellationTokenSource();
            _opsCts=cts;
            OpsControls.IsEnabled=OpsNav.IsEnabled=false;
            OpsStop.IsEnabled=true;
            OpsState.Text=name+"  処理中…";
            try
            {
                string result=await job(cts.Token);
                if(result.Length>0){OpsReport.Text=BuildDiagnostics.Mask(result);OpsReport.ScrollToHome();}
                OpsState.Text=name+"  完了";
            }
            catch(OperationCanceledException){OpsState.Text="中止またはタイムアウト";}
            catch(Exception ex){OpsState.Text="処理できませんでした";OpsReport.Text=BuildDiagnostics.Mask(ex.Message);}
            finally{OpsControls.IsEnabled=OpsNav.IsEnabled=true;OpsStop.IsEnabled=false;_opsCts=null;}
        };
        OpsActions.Children.Add(button);
    }
    string Folder()
    {
        string p=OpsPath.Text.Trim().Trim('"');
        return Directory.Exists(p)?Path.GetFullPath(p):throw new IOException("対象フォルダを選択してください。");
    }
    void OpsPage(object sender,SelectionChangedEventArgs e)
    {
        if(OpsNav.SelectedIndex<0) return;
        int index=OpsNav.SelectedIndex;
        OpsTitle.Text=_pages[index];
        OpsLocation.Visibility=index is 0 or 1 or 8?Visibility.Visible:Visibility.Collapsed;
        OpsChart.Visibility=Visibility.Collapsed;
        _graph=false;
        OpsFields.Children.Clear(); OpsActions.Children.Clear();
        OpsState.Text="";OpsReport.Text="";
        switch(index)
        {
            case 0:
                OpsHint.Text="mods の親フォルダを指定します。依存先・未参照の前提・競合候補を表示します。";
                Command("依存関係を表示",ct=>{string root=Folder();return Task.Run(()=>PackAudit.Tree(PackAudit.Read(root,ct)),ct);});
                Command("JAR 安全検査",ct=>{
                    string root=Folder();
                    return Task.Run(()=>{
                        var issues=new List<string>();int count=0;
                        foreach(string f in BuildFiles.Files(Path.Combine(root,"mods")).Where(ModDistribution.Jar))
                        {
                            ct.ThrowIfCancellationRequested();count++;
                            try{PackAudit.Inspect(f);}catch(Exception ex){issues.Add(Path.GetFileName(f)+"  "+ex.Message);}
                        }
                        return $"検査 {count} 件  要確認 {issues.Count} 件\n拒否ハッシュ、実行ファイル、異常な展開先とサイズの検査です。安全性は保証されません。\n"+string.Join("\n",issues);
                    },ct);
                });
                Command("競合・拒否リスト",ct=>{
                    Directory.CreateDirectory(PackAudit.Home);
                    if(!File.Exists(PackAudit.Rules)) File.WriteAllText(PackAudit.Rules,"# MOD ID を半角空白で区切り、任意で理由を追加\n# first_mod second_mod 競合内容\n# 拒否する JAR の SHA-256 は1行に1件（64桁）\n");
                    Process.Start(new ProcessStartInfo("notepad.exe"){ArgumentList={PackAudit.Rules}});
                    return Task.FromResult("保存後の検査から反映されます。\n"+PackAudit.Rules);
                });
                OpsReport.Text="パック構築の解析時にも競合候補を表示します。\n自動修正で解決できないサーバー起動エラーは、一時環境で最大8回の切り分けを選べます。";
                break;
            case 1:
                OpsHint.Text="直近の latest.log、debug.log とクラッシュレポートをまとめて解析します。";
                _cause="";
                var fix=Input("解決方法");
                Command("ログを解析",async ct=>{
                    string root=Folder();_cause="";
                    var report=await Task.Run(()=>RevisionTools.Logs(root),ct);
                    PackAudit.Learn(_settingsService.DataDirectory,report.Log);
                    _cause=report.Cause;
                    string solution=RevisionTools.Remember(_settingsService.DataDirectory,_cause,"",false);
                    return (solution!=""?"前回の対処  "+solution+"\n\n":"")+report.Report;
                });
                Command("解決方法を保存",ct=>{
                    if(_cause=="" || fix.Text.Trim()=="") throw new IOException("ログを解析し、解決方法を入力してください。");
                    return Task.FromResult(_cause+"\n"+RevisionTools.Remember(_settingsService.DataDirectory,_cause,fix.Text.Trim(),true));
                });
                Command("履歴一覧",ct=>Task.FromResult("保存した対処\n"+RevisionTools.Remember(_settingsService.DataDirectory,"","",false)));
                Command("正常起動構成",ct=>Task.FromResult("公開前の両側テストを通過した構成です。復元は「パック構築」で対象と世代を選んで実行します。\n"+
                    string.Join("\n",_settings.Builder.Recipes.SelectMany(r=>new[]{r.Live}.Concat(BuildFiles.Backups(r)).Select(path=>
                        r.Name+"   "+(path==r.Live?"公開中":Path.GetFileName(path))+"   "+(File.Exists(Path.Combine(path,"verified.json"))?"確認済み":"旧世代・記録なし")+"\n"+path)))));
                break;
            case 2:
                OpsHint.Text="クライアントタブで選んだパックと接続先を使います。予約はこのアプリの終了まで有効です。";
                Command("参加準備チェック",async ct=>{
                    var pack=GetSelectedPackName()??throw new IOException("クライアントタブでパックを選択してください。");
                    var host=HostUrlTextBox.Text;
                    var m=await CreateSyncClient().GetManifestAsync(host,pack,true)??throw new IOException("配信情報なし");
                    string folder=GetClientPackFolder(pack);
                    string check=await Task.Run(()=>RevisionTools.Ready(folder,m,ct),ct);
                    return McServerStatusIndicator.Text+"\n"+check+"\n\n更新内容\n"+m.Changes;
                });
                Command("起動を予約",ct=>{
                    var pack=GetSelectedPackName()??throw new IOException("クライアントタブでパックを選択してください。");
                    _reservation=(HostUrlTextBox.Text,pack);
                    return Task.FromResult(pack+"  起動待ち。稼働を確認したら通知し、同期・起動の確認を表示します。");
                });
                Command("予約解除",ct=>{_reservation=null;return Task.FromResult("予約を解除しました。");});
                OpsReport.Text=_reservation is {} t?"予約中   "+t.Pack:"予約なし";
                break;
            case 3:
                OpsHint.Text="直近5分の接続、配信版との差、同期の進捗と失敗を確認します。自動更新は約3秒ごとです。";
                OpsReport.Text=ClientsReport();break;
            case 4: ServerTools(); break;
            case 5: StorageTools();break;
            case 6: DiscoveryTools();break;
            case 7: RequestTools();break;
            case 8:
                OpsHint.Text="MOD 内の英語と日本語のキーを比較します。既存の日本語訳と元の JAR は維持します。";
                var mc=Input("Minecraft 版","1.20.1");
                Command("不足を調べる",ct=>{
                    string root=Folder();
                    return Task.Run(()=>string.Join("\n",JapanesePack.Missing(root,ct).GroupBy(x=>x.Domain).Select(g=>g.Key+"   "+g.Count()+" 件").Prepend("未翻訳キー")),ct);
                });
                Command("日本語パックを生成",ct=>{
                    string root=Folder(),version=mc.Text.Trim();
                    if(!AskOps("未翻訳の英文を MyMemory に最大80回送信します。resourcepacks の CraftSync-ja_JP.zip は再生成で置換されます。続行しますか？")) return Task.FromResult("中止しました。");
                    var progress=new Progress<string>(s=>OpsState.Text=s);
                    return Task.Run(()=>JapanesePack.Generate(root,version,new DescriptionTranslator(_settingsService.DataDirectory),progress,ct),ct);
                });
                break;
        }
    }
}
