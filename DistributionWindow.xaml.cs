using System.Diagnostics;
using System.IO;
using System.Windows;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

namespace IKsCraftSyncLauncher;

public partial class DistributionWindow : Window
{
    sealed record Row(FileEntry File)
    {
        public string Path => File.Path;
        public string Provider => File.Origin?.Provider ?? "手動";
        public string Author => string.IsNullOrWhiteSpace(File.Origin?.Author) ? "不明" : File.Origin.Author;
        public string Page => File.Origin?.Page ?? "";
        public string Size => $"{File.Size/1048576d:N2} MB";
    }

    readonly List<Row> rows;
    readonly string? root;
    bool importing;
    internal DistributionWindow(string pack,IEnumerable<FileEntry> files,string? root=null,bool host=false)
    {
        this.root=root;
        rows=files.Where(f=>ModDistribution.Jar(f.Path)).Select(f=>new Row(f))
            .OrderByDescending(x=>x.Provider=="手動").ThenBy(x=>x.Path).ToList();
        InitializeComponent();
        Heading.Text=(root==null ? "MOD の取得先" : "手動での確認が必要です")+"  /  "+pack;
        Intro.Text=root!=null ? "公式ページから該当する版を入手し、JAR をまとめて選択してください。名前が違っても SHA-256 が一致すれば取り込めます。すべて揃うと同期を再開します。" :
            "JAR は公式配布元から取得します。手動の項目は、端末に同じファイルがない場合に選択が必要です。"+
            (host ? (string.IsNullOrWhiteSpace(ModDistribution.Key) ? "  CurseForge API キー未設定" : "  CurseForge API キー設定あり") : "");
        Import.Visibility=root==null ? Visibility.Collapsed : Visibility.Visible;
        OnlyManual.Visibility=root==null ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    void Filter(object sender,RoutedEventArgs e) { if(IsInitialized) Refresh(); }
    void Refresh()
    {
        var items=rows.Where(r=>(OnlyManual.IsChecked!=true || r.Provider=="手動") &&
            (r.Path+" "+r.Author).Contains(Query.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToList();
        Count.Text=$"全 {rows.Count} 件    Modrinth {rows.Count(r=>r.Provider=="Modrinth")}    CurseForge {rows.Count(r=>r.Provider=="CurseForge")}    手動 {rows.Count(r=>r.Provider=="手動")}";
        Rows.ItemsSource=items;
        Rows.SelectedIndex=items.Count==0 ? -1 : 0;
        UpdateDetails();
    }
    void Selected(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
        => UpdateDetails();
    void UpdateDetails()
    {
        var row=Rows.SelectedItem as Row;
        Open.IsEnabled=row!=null && ModDistribution.Page(row.Page);
        Detail.Text=row==null?"該当する MOD はありません。":row.Path+"\n"+(row.File.Origin?.Note??"公式配布元を特定できません。ホストに入手先を確認してください。");
        Digest.Text=row==null?"":"SHA-256  "+row.File.Hash;
    }
    void Open_Click(object sender,RoutedEventArgs e)
    {
        if(Rows.SelectedItem is not Row row || !ModDistribution.Page(row.Page)) return;
        try { Process.Start(new ProcessStartInfo(row.Page){UseShellExecute=true}); }
        catch(Exception ex) { Detail.Text=ex.Message; }
    }
    void Copy_Click(object sender,RoutedEventArgs e)
    {
        var text=string.Join(Environment.NewLine,Rows.Items.OfType<Row>().Select(r=>$"{r.Path}\t{r.Provider}\t{r.Author}\t{r.Page}\t{r.File.Hash}"));
        if(text!="") Detail.Text=BuildFailureWindow.Copy(text)?"一覧をコピーしました。":"クリップボードが使用中です。";
    }
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if(importing) e.Cancel=true;
        base.OnClosing(e);
    }
    async void Import_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog {Filter="Minecraft MOD (*.jar)|*.jar",Multiselect=true};
        if(root==null || dialog.ShowDialog(this)!=true) return;
        importing=true;
        Import.IsEnabled=CloseButton.IsEnabled=false;
        try
        {
            int before=rows.Count;
            var staging=SyncClient.GetSafePath(root,".craftsync-staging");
            foreach(string path in dialog.FileNames)
            {
                Detail.Text="照合中  "+Path.GetFileName(path);
                foreach(var row in rows.Where(r=>r.File.Size==new FileInfo(path).Length).ToList())
                {
                    var dest=SyncClient.GetSafePath(staging,row.Path);
                    if(await Task.Run(()=>SyncClient.StageCopyAsync(row.File,path,dest,default))) rows.Remove(row);
                }
            }
            Refresh();
            Detail.Text=$"{before-rows.Count} 件が一致しました。残り {rows.Count} 件の版と SHA-256 を確認してください。";
        }
        catch(Exception ex) { Detail.Text=ex.Message; }
        finally { importing=false; Import.IsEnabled=CloseButton.IsEnabled=true; }
        if(rows.Count==0) DialogResult=true;
    }
}
