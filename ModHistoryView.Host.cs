using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using MessageBox = System.Windows.MessageBox;
using TextBox = System.Windows.Controls.TextBox;
using Orientation = System.Windows.Controls.Orientation;

namespace IKsCraftSyncLauncher;

public partial class ModHistoryView
{
    private Window Owner => Window.GetWindow(this);
    private void Error(Exception ex) => MessageBox.Show(Owner, ex.Message, "MODプレイ記録", MessageBoxButton.OK, MessageBoxImage.Warning);

    public bool CancelIfBusy()
    {
        _import?.Cancel();
        return _import != null;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelIfBusy();

    private async void Detect_Click(object sender, RoutedEventArgs e)
    {
        using var cts = new CancellationTokenSource();
        _import = cts;
        HostTools.IsEnabled = EditTools.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        try
        {
            var next = _store.LoadHost();
            var unknown = next.History.SelectMany(s => s.Files).Where(f => f.Side == ModSide.Unknown)
                .DistinctBy(f => f.Hash).Select(f => new ScannedMod(f, next.Mods[f.Id], "", null)).ToList();
            if (unknown.Count == 0) { Status.Text = "対応先が不明なJARはありません。"; return; }
            Status.Text = $"{unknown.Count} 件のJARをModrinthと照合しています…";
            var warnings = await new ModMetadataService().IdentifySidesAsync(unknown, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var sides = unknown.Where(j => j.File.Side != ModSide.Unknown).ToDictionary(j => j.File.Hash, j => j.File.Side);
            foreach (var snapshot in next.History)
            for (int i = 0; i < snapshot.Files.Count; i++)
            {
                var file = snapshot.Files[i];
                if (file.Side == ModSide.Unknown && sides.TryGetValue(file.Hash, out var side))
                    snapshot.Files[i] = file with { Side = side };
            }
            string message = $"対応先を判定できたJAR {sides.Count} 件、判定できなかったJAR {unknown.Count - sides.Count} 件。{string.Join(" ", warnings)}";
            if (sides.Count > 0) Commit(next, message);
            else Status.Text = message;
        }
        catch (OperationCanceledException) { Status.Text = "照合を中止しました。"; }
        catch (Exception ex) { Status.Text = "照合できませんでした。"; Error(ex); }
        finally
        {
            _import = null;
            HostTools.IsEnabled = EditTools.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void Commit(ModHistory next, string message)
    {
        _store.Translator.ApplyCached(next);
        ModHistoryStore.Save(_store.HostFile, next);
        ShowData(next);
        DetectButton.IsEnabled = ImportButton.IsEnabled = ExportButton.IsEnabled = true;
        Status.Text = message;
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "mods フォルダを含むパックを選択（Ctrl / Shift で複数選択）", Multiselect = true
        };
        if (picker.ShowDialog(Owner) != true) return;
        var folders = picker.FolderNames;
        var registered = _registered.ToArray();
        using var cts = new CancellationTokenSource();
        _import = cts;
        HostTools.IsEnabled = EditTools.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        var progress = new Progress<string>(s => { if (_import == cts) Status.Text = s; });
        try
        {
            string? key = Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY");
            var packs = new List<ScannedPack>();
            var warnings = new List<string>();
            await Task.Run(() =>
            {
                foreach (var folder in folders)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var match = registered.FirstOrDefault(p => Path.TrimEndingDirectorySeparator(p.FolderPath)
                            .Equals(Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase));
                        var pack = ModHistoryScanner.Scan(folder, match, !string.IsNullOrWhiteSpace(key), cts.Token, progress);
                        if (_data.Revisions(pack.Name).FirstOrDefault() is { } last)
                        {
                            if (pack.Minecraft == "" && last.Minecraft != "不明")
                            {
                                pack.Minecraft = last.Minecraft;
                                pack.Warnings.Add("Minecraftの版は前回値です。必要に応じて修正してください。");
                            }
                            if (pack.Loader == "" && last.Loader != "不明") pack.Loader = last.Loader;
                            if (pack.LoaderVersion == "" && pack.Loader == last.Loader && pack.Minecraft == last.Minecraft)
                                pack.LoaderVersion = last.LoaderVersion;
                        }
                        packs.Add(pack);
                        warnings.AddRange(pack.Warnings.Select(w => $"{pack.Name}   {w}"));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        warnings.Add($"対象外  ·  {Path.GetFileName(folder)}   {ex.Message}");
                    }
                }
            }, cts.Token);
            if (packs.Count == 0) throw new InvalidDataException(string.Join(Environment.NewLine, warnings));
            warnings.AddRange(await Task.Run(() => new ModMetadataService().EnrichAsync(packs, key, cts.Token, progress), cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            if (!ConfirmPacks(packs, warnings)) { Status.Text = "取り込みを取り消しました。"; return; }
            var next = _store.LoadHost();
            int changed = packs.Count(next.Import);
            Commit(next, $"{packs.Count} パックを処理しました。新しい履歴 {changed} 件、構成変更なし {packs.Count - changed} 件。");
            Reset_Click(this, new());
            if (packs.Count == 1) Pack.SelectedItem = next.Revisions(packs[0].Name).First().Pack;
        }
        catch (OperationCanceledException) { Status.Text = "取り込みを中止しました。"; }
        catch (Exception ex) { Status.Text = "取り込みに失敗しました。"; Error(ex); }
        finally
        {
            _import = null;
            HostTools.IsEnabled = EditTools.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private Window Dialog(string title, int width, int height, out DockPanel content, out Button save)
    {
        content = new DockPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Content = content, Owner = Owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = title, Width = width, Height = height, MinWidth = 560, MinHeight = 420,
            Background = Owner.Background, Resources = Owner.Resources, FontSize = 14
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0,14,0,0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        content.Children.Add(actions);
        actions.Children.Add(new Button { Content = "キャンセル", Width = 100, Height = 33, IsCancel = true, Background = System.Windows.Media.Brushes.DimGray });
        save = new Button { Content = "保存", Width = 115, Height = 33, Margin = new Thickness(10,0,0,0) };
        actions.Children.Add(save);
        return dialog;
    }

    private bool ConfirmPacks(List<ScannedPack> packs, List<string> warnings)
    {
        var dialog = Dialog("パックの取り込み確認", 850, 560, out var panel, out var save);
        var intro = new TextBlock
        {
            Text = "Minecraft・ローダー・版はダブルクリックで修正できます。空欄は不明として保存します。\n同名パックは履歴に追加します。構成に変更がなければ履歴は増えません。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,14)
        };
        DockPanel.SetDock(intro, Dock.Top);
        panel.Children.Add(intro);
        int mr = packs.Sum(p => p.Jars.Count(j => j.Info.Modrinth.Length > 0));
        int cf = packs.Sum(p => p.Jars.Count(j => j.Info.CurseForge.Length > 0));
        var report = new TextBox
        {
            Text = $"リンク取得  ·  Modrinth {mr} 件  /  CurseForge {cf} 件     注意 {warnings.Count} 件\n" + string.Join("\n", warnings),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(8), Margin = new Thickness(0,12,0,0),
            Height = warnings.Count == 0 ? 42 : 132
        };
        DockPanel.SetDock(report, Dock.Bottom);
        panel.Children.Add(report);
        var grid = new System.Windows.Controls.DataGrid
        {
            ItemsSource = packs, CanUserAddRows = false, CanUserDeleteRows = false, AutoGenerateColumns = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, RowHeight = 35, ColumnHeaderHeight = 30,
            Background = System.Windows.Media.Brushes.White, Foreground = System.Windows.Media.Brushes.Black
        };
        grid.Resources[typeof(TextBlock)] = new Style(typeof(TextBlock))
        {
            Setters = { new Setter(TextBlock.ForegroundProperty, System.Windows.Media.Brushes.Black), new Setter(VerticalAlignmentProperty, VerticalAlignment.Center) }
        };
        grid.Resources[typeof(TextBox)] = new Style(typeof(TextBox));
        foreach (var (caption, key, readOnly, size) in new[] {
            ("パック", "Name", true, 2.0), ("MOD数", "Count", true, 0.65), ("Minecraft", "Minecraft", false, 1.0),
            ("ローダー", "Loader", false, 1.1), ("ローダー版", "LoaderVersion", false, 1.3) })
            grid.Columns.Add(new System.Windows.Controls.DataGridTextColumn
            {
                Header = caption, IsReadOnly = readOnly, Width = new System.Windows.Controls.DataGridLength(size, DataGridLengthUnitType.Star),
                Binding = new System.Windows.Data.Binding(key) { Mode = readOnly ? BindingMode.OneWay : BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
            });
        panel.Children.Add(grid);
        save.Content = "取り込む";
        save.Click += (_, _) => { if (grid.CommitEdit()) dialog.DialogResult = true; };
        return dialog.ShowDialog() == true;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON|*.json", FileName = $"MODプレイ記録-{DateTime.Now:yyyyMMdd-HHmm}.json"
        };
        if (picker.ShowDialog(Owner) != true) return;
        try
        {
            ModHistoryStore.Save(picker.FileName, _data);
            Status.Text = $"全パックの記録を出力しました。 {picker.FileName}";
        }
        catch (Exception ex) { Error(ex); }
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Filter = "MODプレイ記録|*.json;*.json.bak" };
        if (picker.ShowDialog(Owner) != true) return;
        try
        {
            var restored = ModHistoryStore.Read(picker.FileName);
            if (MessageBox.Show(Owner, $"現在の全記録をファイルの内容（{restored.Mods.Count} MOD・{restored.History.Count} 履歴）で置き換えますか？\n現在の記録は .bak に退避します。",
                "JSON復元", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            Commit(restored, "JSONから記録を復元しました。");
            Reset_Click(this, new());
        }
        catch (Exception ex) { Error(ex); }
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not ModHistoryRow row) return;
        try
        {
            var next = _store.LoadHost();
            next.Mods[row.Id].Favorite = !row.Mod.Favorite;
            Commit(next, "お気に入りを更新しました。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not ModHistoryRow row) return;
        var mod = row.Mod;
        var dialog = Dialog($"MOD情報の編集  ·  {row.Id}", 690, 780, out var panel, out var save);
        var form = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        void Label(string name) => form.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0,8,0,4) });
        TextBox Field(string label, string text, int height = 29)
        {
            Label(label);
            var box = new TextBox { Text = text, Height = height, AcceptsReturn = height > 30,
                TextWrapping = height > 30 ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            form.Children.Add(box);
            return box;
        }

        var name = Field("MOD名", mod.Name);
        var authors = Field("作者", mod.Authors);
        Label("カテゴリ  ·  複数選択可");
        var categories = new WrapPanel();
        form.Children.Add(categories);
        foreach (string tag in ModCategories.All.Except([ModCategories.Unknown])
            .Union(_data.Mods.Values.SelectMany(m => m.Categories)))
            categories.Children.Add(new CheckBox { Content = tag, IsChecked = mod.Categories.Contains(tag),
                Foreground = System.Windows.Media.Brushes.White, Margin = new Thickness(0,3,14,3) });
        var custom = Field("新しいカテゴリ  ·  複数は読点区切り", "");
        var notes = Field("ホストのメモ（全員に公開）", mod.Notes, 64);
        var summary = Field("概要", mod.Description, 75);
        var mr = Field("Modrinth URL", mod.Modrinth);
        var cf = Field("CurseForge URL", mod.CurseForge);
        var icon = Field("アイコンURL（Modrinth / CurseForge の画像配信先）", mod.Icon);
        save.Click += (_, _) =>
        {
            try
            {
                var next = _store.LoadHost();
                var item = next.Mods[row.Id];
                item.Name = name.Text.Trim();
                item.Authors = authors.Text.Trim();
                if (item.Description != summary.Text.Trim()) item.JapaneseDescription = "";
                item.Description = summary.Text.Trim();
                item.Modrinth = mr.Text.Trim();
                item.CurseForge = cf.Text.Trim();
                item.Icon = icon.Text.Trim();
                item.Notes = notes.Text.Trim();
                item.Categories = categories.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
                    .Select(c => (string)c.Content).Union(custom.Text.Split(['、', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Where(c => c != ModCategories.Unknown).ToList();
                item.Edited = true;
                Commit(next, "全パックのMOD情報を更新しました。手動編集した内容は再取り込みでも保持します。");
                dialog.DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "保存できません"); }
        };
        dialog.ShowDialog();
    }
}
