using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;

namespace IKsCraftSyncLauncher;

public partial class ModHistoryView : System.Windows.Controls.UserControl
{
    private ModHistoryStore _store = null!;
    private ModHistory _data = new();
    private ModHistoryIndex _index = new(new());
    private Func<string>? _endpoint;
    private List<SharedPack> _registered = [];
    private bool _updating = true;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _import;
    private record Choice(string Label, PackSnapshot? Snapshot, bool Previous = false);

    public ModHistoryView()
    {
        InitializeComponent();
        Unloaded += (_, _) => { _translation?.Cancel(); _iconRequest?.Cancel(); };
    }

    public void ConfigureClient(ModHistoryStore store, Func<string> endpoint)
    {
        _store = store;
        _endpoint = endpoint;
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible) await SyncAsync();
            else _refresh?.Cancel();
        };
    }

    public void ConfigureHost(ModHistoryStore store, List<SharedPack> registered)
    {
        _store = store;
        _registered = registered;
        RefreshButton.Visibility = Visibility.Collapsed;
        HostTools.Visibility = EditTools.Visibility = Visibility.Visible;
        try
        {
            ShowData(_store.LoadHost());
            Status.Text = "ホストの記録  ·  配信中はメモやお気に入りを含む全記録が共有されます。元のパックは変更しません。";
        }
        catch (Exception ex)
        {
            Status.Text = "記録が読めません。JSON復元を使用してください。 " + ex.Message;
            DetectButton.IsEnabled = ImportButton.IsEnabled = ExportButton.IsEnabled = false;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await SyncAsync();
    private async Task SyncAsync()
    {
        if (_endpoint == null) return;
        _refresh?.Cancel();
        using var cts = new CancellationTokenSource();
        _refresh = cts;
        string url = HostConnectionService.NormalizeUrl(_endpoint());
        string path = _store.ClientFile(url);
        RefreshButton.IsEnabled = false;
        bool cached = false;
        try
        {
            Status.Text = $"{url}  ·  同期中…";
            if (File.Exists(path))
            {
                try
                {
                    ShowData(ModHistoryStore.Read(path));
                    cached = true;
                }
                catch (Exception) { ShowData(new()); }
            }
            else ShowData(new());
            var data = await _store.FetchAsync(url, cts.Token);
            if (cts.IsCancellationRequested) return;
            ShowData(data);
            Status.Text = $"{url}  ·  最終同期 {DateTime.Now:yyyy/MM/dd HH:mm:ss}  ·  ホスト共通の記録";
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            Status.Text = cached
                ? $"オフライン  ·  {url}  ·  {File.GetLastWriteTime(path):yyyy/MM/dd HH:mm} の保存分を表示中  ·  {ex.Message}"
                : $"同期できません。接続先とホストの配信状態を確認してください。 {url}  ·  {ex.Message}";
        }
        catch (Exception) when (cts.IsCancellationRequested) { }
        finally
        {
            if (_refresh == cts) { _refresh = null; RefreshButton.IsEnabled = true; }
        }
    }

    private static string? Value(ComboBox box) => box.SelectedIndex > 0 ? box.SelectedItem as string : null;

    private static void Options(ComboBox box, string first, IEnumerable<string> values)
    {
        string? old = Value(box);
        var options = values.Distinct().Order(StringComparer.OrdinalIgnoreCase).Prepend(first).ToList();
        box.ItemsSource = options;
        box.SelectedIndex = Math.Max(0, options.FindIndex(1, x => x == old));
    }

    private void ShowData(ModHistory data)
    {
        _updating = true;
        _data = data;
        _index = new(data);
        Options(Pack, "全パック・全履歴", data.History.Select(s => s.Pack));
        Options(Category, "全カテゴリ", data.Mods.Values.SelectMany(m => m.Categories).Append(ModCategories.Unknown));
        Options(Minecraft, "全MC版", data.History.Select(s => s.Minecraft));
        Options(Loader, "全ローダー", data.History.Select(s => s.Loader));
        Totals.Text = $"{data.Mods.Count:N0} MOD   /   {Pack.Items.Count - 1} パック   /   {data.History.Count} 履歴";
        SetRevisions();
    }

    private void PackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) SetRevisions();
    }

    private void SetRevisions()
    {
        _updating = true;
        var revisions = Value(Pack) is string pack ? _data.Revisions(pack).ToList() : [];
        Revision.IsEnabled = revisions.Count > 0;
        Revision.ItemsSource = revisions.Count == 0 ? [new Choice("全履歴", null)] :
            revisions.Select((s, i) => new Choice($"{(i == 0 ? "最新" : "#" + (revisions.Count - i))}  ·  {s.Imported.LocalDateTime:yyyy/MM/dd HH:mm}", s)).ToList();
        Revision.SelectedIndex = 0;
        SetComparisons();
    }

    private void RevisionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) SetComparisons();
    }

    private void SetComparisons()
    {
        _updating = true;
        var choices = new List<Choice> { new("比較なし", null) };
        if (Value(Pack) is string pack)
        {
            if (_data.Revisions(pack).ElementAtOrDefault(Revision.SelectedIndex + 1) is { } prior)
                choices.Add(new("直前の履歴との差分", prior, true));
            foreach (var s in _data.History.AsEnumerable().Reverse().DistinctBy(s => s.Pack).OrderBy(s => s.Pack))
                if (s.Pack != pack) choices.Add(new($"B  ·  {s.Pack}", s));
        }
        Compare.ItemsSource = choices;
        Compare.SelectedIndex = 0;
        Compare.IsEnabled = choices.Count > 1;
        _updating = false;
        FilterChanged(this, new());
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        var selected = (Revision.SelectedItem as Choice)?.Snapshot;
        var other = Compare.SelectedItem as Choice;
        Changes.IsEnabled = other?.Snapshot != null;
        if (!Changes.IsEnabled) Changes.IsChecked = false;
        string? id = (Rows.SelectedItem as ModHistoryRow)?.Id;
        var rows = _index.Query(selected, other?.Snapshot, other?.Previous == true, Search.Text.Trim(),
            Value(Category), Value(Minecraft), Value(Loader), Favorites.IsChecked == true,
            HideLibraries.IsChecked == true, Order.SelectedIndex == 1, Changes.IsChecked == true, ClientOnly.IsChecked == true);
        Rows.ItemsSource = rows;
        Rows.SelectedItem = rows.FirstOrDefault(r => r.Id == id) ?? rows.FirstOrDefault();
        if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Details.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Empty.Text = _data.History.Count == 0
            ? _endpoint == null ? "「＋ パックを取り込む」から、mods を含むフォルダを選択してください。" : "表示できる記録がありません。下部の同期状態を確認してください。"
            : "条件に合うMODがありません。";
        string env = selected == null ? "全履歴" : selected.EnvironmentLabel;
        if (other?.Snapshot != null) env += $"  /  {other.Snapshot.EnvironmentLabel}";
        Results.Text = $"{env}    ·    {rows.Count:N0} 件";
        Results.ToolTip = Results.Text;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _updating = true;
        Pack.SelectedIndex = Category.SelectedIndex = Minecraft.SelectedIndex = Loader.SelectedIndex = Order.SelectedIndex = 0;
        Search.Clear();
        Favorites.IsChecked = HideLibraries.IsChecked = Changes.IsChecked = ClientOnly.IsChecked = false;
        SetRevisions();
    }

    private static readonly HttpClient Images = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 2 * 1024 * 1024
    };
    private readonly Dictionary<string, BitmapImage> _icons = new();
    private CancellationTokenSource? _iconRequest;
    private CancellationTokenSource? _translation;

    private async void Translate_Click(object sender, RoutedEventArgs e) => await ShowDescriptionAsync();

    private async Task ShowDescriptionAsync()
    {
        _translation?.Cancel();
        TranslateStatus.Text = "";
        if (Rows.SelectedItem is not ModHistoryRow row) return;
        var mod = row.Mod;
        DescriptionText.Text = mod.Description;
        if (AutoJapanese.IsChecked != true || !DescriptionTranslator.NeedsTranslation(mod.Description)) return;
        if (mod.JapaneseDescription.Length > 0)
        {
            DescriptionText.Text = mod.JapaneseDescription;
            TranslateStatus.Text = "オフで原文を表示";
            return;
        }
        using var cts = new CancellationTokenSource();
        _translation = cts;
        try
        {
            TranslateStatus.Text = "翻訳中…";
            await Task.Delay(400, cts.Token);
            string text = await _store.Translator.TranslateAsync(mod.Description, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (_endpoint == null) mod.JapaneseDescription = text;
            DescriptionText.Text = text;
            TranslateStatus.Text = "オフで原文を表示";
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                TranslateStatus.Text = ex is InvalidDataException ? ex.Message : "翻訳できないため原文を表示中";
        }
        finally { if (_translation == cts) _translation = null; }
    }

    private async void SelectRow(object sender, SelectionChangedEventArgs e)
    {
        _ = ShowDescriptionAsync();
        _iconRequest?.Cancel();
        Details.DataContext = Rows.SelectedItem;
        Details.ScrollToTop();
        Icon.Visibility = Visibility.Collapsed;
        if (Rows.SelectedItem is not ModHistoryRow row) return;
        MrButton.IsEnabled = row.Mod.Modrinth != "";
        CfButton.IsEnabled = row.Mod.CurseForge != "";
        FavoriteButton.Content = row.Mod.Favorite ? "★ 登録解除" : "☆ お気に入り";
        string url = row.Mod.Icon;
        if (!ModHistoryStore.ValidIcon(url)) return;
        using var cts = new CancellationTokenSource();
        _iconRequest = cts;
        try
        {
            if (!_icons.TryGetValue(url, out var bitmap))
            {
                await Task.Delay(150, cts.Token);
                string path = _store.IconFile(url);
                bool cached = File.Exists(path);
                byte[] bytes = cached ? await File.ReadAllBytesAsync(path, cts.Token) :
                    await Images.GetByteArrayAsync(url, cts.Token);
                using var buffer = new MemoryStream(bytes);
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 96;
                bitmap.StreamSource = buffer;
                bitmap.EndInit();
                bitmap.Freeze();
                _icons[url] = bitmap;
                if (!cached)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.WriteAllBytes(path, bytes);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            if (!cts.IsCancellationRequested) { Icon.Source = bitmap; Icon.Visibility = Visibility.Visible; }
        }
        catch (Exception) { /* Icons are optional, including when offline. */ }
        finally { if (_iconRequest == cts) _iconRequest = null; }
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not ModHistoryRow row) return;
        string url = sender == MrButton ? row.Mod.Modrinth : row.Mod.CurseForge;
        if (!ModHistoryStore.ValidLink(url, "modrinth.com", "www.modrinth.com", "curseforge.com", "www.curseforge.com")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "リンクを開けません"); }
    }
}
