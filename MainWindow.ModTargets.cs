using System.IO;
using System.Text;
using System.Windows;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using MessageBox = System.Windows.MessageBox;

namespace IKsCraftSyncLauncher;

public partial class MainWindow
{
    private void CheckServerFolder(string server, string client) =>
        ModSidePolicy.ValidateServerPath(server, _settings.SharedPacks.Select(p => p.FolderPath).Append(client));

    private void SetServerFolder(string path)
    {
        ServerFolderBox.Text = path;
        if (SharedPacksListBox.SelectedItem is SharedPack selected)
        {
            selected.ServerFolderPath = path;
            _settingsService.SaveSettings(_settings);
        }
    }

    private void SelectServerFolder_Click(object sender, RoutedEventArgs e)
    {
        if (PackFolderTextBox.Text == "")
        {
            MessageBox.Show("先にクライアント用の配信パックを選択してください。");
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "同じMinecraft・ローダーのサーバーのルートを選択（modsの親）" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            CheckServerFolder(dialog.FolderName, PackFolderTextBox.Text);
            SetServerFolder(dialog.FolderName);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "サーバーの選択"); }
    }

    private void ClearServerFolder_Click(object sender, RoutedEventArgs e) => SetServerFolder("");

    private void IncludeWaystones_Click(object sender, RoutedEventArgs e)
    {
        if (SharedPacksListBox.SelectedItem is not SharedPack pack) return;
        pack.IncludeWaystones = IncludeWaystonesBox.IsChecked == true;
        _settingsService.SaveSettings(_settings);
    }

    private void RecommendMods_Click(object sender, RoutedEventArgs e)
    {
        var entries = _settings.BasicModInstallations;
        int start = entries.Count;
        ModSidePolicy.AddDefaults(entries);
        _settingsService.SaveSettings(_settings);
        RefreshBasicModList();
        MessageBox.Show($"既定の候補を {entries.Count - start} 件追加しました。既存の設定は維持します。\n" +
            "ForgeではEmbeddium、Fabric・NeoForgeではSodiumを候補にします。対応版がない場合はスキップします。\n" +
            "チェックを確認して「指定先へ導入」を押すか、パック登録・更新時の自動導入を使用してください。", "おすすめMOD");
    }

    private CancellationTokenSource? _modInstallCts;
    private void StopBasicMods_Click(object sender, RoutedEventArgs e)
    {
        _modInstallCts?.Cancel();
        StopBasicMods.Visibility = Visibility.Collapsed;
    }

    private async Task<List<BasicModImportResult>> ImportBasicModsAsync(string packFolder, string minecraftVersion, string loaderType)
    {
        using var cts = new CancellationTokenSource();
        _modInstallCts = cts;
        StopBasicMods.Visibility = Visibility.Visible;
        try { return await InstallForTargetsAsync(packFolder, minecraftVersion, loaderType, cts.Token); }
        finally
        {
            _modInstallCts = null;
            StopBasicMods.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<List<BasicModImportResult>> InstallForTargetsAsync(string packFolder, string minecraftVersion, string loaderType, CancellationToken token)
    {
        var results = new List<BasicModImportResult>();
        var installer = new BasicModImportService();
        string server = ServerFolderBox.Text;
        string loaderVersion = LoaderVersionComboBox.Text;
        foreach (var target in new[] { ModTarget.Client, ModTarget.Server })
        {
            if (token.IsCancellationRequested) break;
            var names = ModSidePolicy.Names(_settings.BasicModInstallations, target, loaderType, IncludeWaystonesBox.IsChecked == true);
            if (names.Length == 0) continue;
            try
            {
                if (target == ModTarget.Client)
                {
                    var servers = _settings.SharedPacks.Select(p => p.ServerFolderPath).Append(server);
                    ModSidePolicy.CheckSeparateFolders(packFolder, servers);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(server))
                    {
                        results.Add(new() { Target = target, Status = BasicModImportStatus.Skipped,
                            ModName = $"{names.Length} 件", Message = "サーバーフォルダ未指定のため導入しません。" });
                        continue;
                    }
                    CheckServerFolder(server, packFolder);
                    await Task.Run(()=>RevisionTools.Backup(server,token),token);
                }
                results.AddRange(await Task.Run(() => installer.ImportAsync(target == ModTarget.Client ? packFolder : server,
                    minecraftVersion, loaderType, names, new UiProgress(this), token, target, loaderVersion)));
            }
            catch (Exception ex)
            {
                results.Add(new() { Target = target, Status = BasicModImportStatus.Failed,
                    ModName = "導入先", Message = ex.Message });
            }
        }
        return results;
    }

    private async void AuditMods_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PackFolderTextBox.Text)) { MessageBox.Show("配信パックを選択してください。"); return; }
        var report = new StringBuilder("JARの対応先を検査しました。ファイルは変更していません。\n");
        var folders = new[] { (ModTarget.Client, PackFolderTextBox.Text), (ModTarget.Server, ServerFolderBox.Text) };
        SetBusy("導入済みMODの対応先を確認中…");
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            foreach (var (target, folder) in folders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                report.AppendLine($"\n【{target.Label()}】 {folder}");
                try
                {
                    var pack = await Task.Run(() => ModHistoryScanner.Scan(folder));
                    var warnings = await new ModMetadataService().IdentifySidesAsync(pack.Jars);
                    foreach (string warning in warnings) report.AppendLine(warning);
                    var rows = pack.Jars.Select(j => (j.File.Jar, j.File.Side)).Distinct().ToList();
                    foreach (var group in rows.GroupBy(r => r.Side == ModSide.Unknown ? "要確認" :
                        r.Side.Allows(target) ? "対応" : "非対応").OrderBy(g => g.Key == "非対応" ? 0 : g.Key == "要確認" ? 1 : 2))
                    {
                        report.AppendLine($"\n{group.Key}  {group.Count()} 件");
                        foreach (var row in group) report.AppendLine($"  [{row.Side.Label()}]  {row.Jar}");
                    }
                }
                catch (Exception ex) { report.AppendLine(ex.Message); }
            }
        }
        finally { BusyOverlay.Visibility = Visibility.Collapsed; }
        ShowCopyableWindow("MODの対応先チェック", report.ToString(), false);
    }
}
