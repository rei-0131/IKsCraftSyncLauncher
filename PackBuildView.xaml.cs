using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;
using MessageBox = System.Windows.MessageBox;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;

namespace IKsCraftSyncLauncher;

public partial class PackBuildView : System.Windows.Controls.UserControl
{
    AppSettings _settings = null!;
    SettingsService _store = null!;
    BuildPreferences Options => _settings.Builder;
    ModHistoryStore History => new(_store.DataDirectory);
    Action _refresh = null!;
    Action<string> _notify = null!;
    readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(35) };
    readonly Dictionary<string,string> _noticed = [];
    bool _checking;
    CancellationTokenSource? _cts;
    BuildRecipe _current = new();
    List<BuildMod> _rows = [];
    ModrinthService _api = new();
    BuildDraft? _draft;
    BuildDiagnostics? _failure;
    string _signature = "";
    public bool Publishing { get; private set; }

    public PackBuildView()
    {
        InitializeComponent();
        Loader.ItemsSource = new[] {"Forge","NeoForge","Fabric"};
    }

    public void Configure(AppSettings settings, SettingsService store, Action refresh, Action<string> notify)
    {
        _settings = settings;
        _settings.Builder ??= new();
        _store = store;
        _refresh = refresh;
        _notify = notify;
        TemplatePath.Text = Options.Template;
        Dashboard.Text = Options.Dashboard;
        Retries.Text = Options.Retries.ToString();
        Recipes.ItemsSource = Options.Recipes;
        Show(new());
        _watch.Tick += async (_,_) => await CheckChangesAsync();
        _watch.Start();
    }

    public void Shutdown() { _watch.Stop(); _cts?.Cancel(); }
    static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    async Task CheckChangesAsync()
    {
        if (_checking || _cts != null) return;
        _checking = true;
        try
        {
            foreach (var recipe in Options.Recipes.ToArray())
            {
                if (!Directory.Exists(recipe.Source)) continue;
                try
                {
                    string changes = await Task.Run(()=>BuildFiles.Difference(recipe,BuildFiles.Snapshot(recipe.Source)));
                    if (changes != "" && _noticed.GetValueOrDefault(recipe.Id) != changes)
                    {
                        _notify(recipe.Name + "  " + changes.Split('\n')[0] + "。パック構築から確認してください。");
                        if (_current.Id == recipe.Id) Log(changes);
                    }
                    _noticed[recipe.Id] = changes;
                }
                catch (Exception ex) { Log(ex.Message); }
            }
        }
        finally { _checking = false; }
    }

    void Show(BuildRecipe r)
    {
        _current = Clone(r);
        _failure = null;
        LastFailure.IsEnabled = false;
        _rows = [];
        _signature = "";
        _draft = null;
        SourcePath.Text = r.Source;
        ExistingPath.Text = r.Existing;
        PackName.Text = r.Name;
        PackName.IsReadOnly = RootPath.IsReadOnly = r.Base != "";
        RootPath.Text = r.Base == "" ? Options.Root : Path.GetDirectoryName(r.Base);
        Mc.Text = r.Minecraft;
        Loader.SelectedItem = r.Loader;
        LoaderVer.ItemsSource = null;
        LoaderVer.Text = r.Version;
        Ram.Text = r.ServerMemory.ToString();
        ClientRam.Text = r.ClientMemory.ToString();
        Port.Text = r.Port.ToString();
        Utilities.IsChecked = r.Utilities;
        Performance.IsChecked = r.Performance;
        Dependencies.IsChecked = r.Dependencies;
        Waystones.IsChecked = r.Waystones;
        JavaPath.Text = r.Java;
        ModGrid.ItemsSource = null;
        LogBox.Clear();
        Backups.ItemsSource = r.Base == "" ? Array.Empty<string>() : (File.Exists(Path.Combine(r.Live,"verified-files.json"))?new[]{RevisionTools.VerifiedLabel}:Array.Empty<string>()).Concat(BuildFiles.Backups(r).Select(Path.GetFileName)).ToArray();
        Backups.SelectedIndex = 0;
        Summary.Text = "解析後に、配信・サーバーへの配置を変更できます。";
        Status.Text = "元パックと生成先を選択してください。公開承認まで配信には反映されません。";
        if (_noticed.TryGetValue(r.Id,out string? message)) Log(message);
        Buttons();
    }

    void Buttons()
    {
        bool idle = _cts == null;
        Editor.IsEnabled = Recipes.IsEnabled = NewButton.IsEnabled = Analyze.IsEnabled = Backups.IsEnabled = idle;
        RestoreButton.IsEnabled = idle && Backups.Items.Count > 0;
        Build.IsEnabled = idle && _rows.Count > 0;
        Verify.IsEnabled = idle && _draft is { ServerPassed:true, ClientPassed:false };
        Relaunch.IsEnabled = Verify.IsEnabled && _draft!.TrialJava.Length > 0;
        Publish.IsEnabled = idle && _draft is { ServerPassed:true, ClientPassed:true };
        Stop.IsEnabled = !idle && !Publishing;
        ModGrid.IsEnabled = idle && _draft == null;
        Bar.IsIndeterminate = !idle;
    }

    void Log(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(()=>Log(text)); return; }
        if (text.Length == 0) return;
        LogBox.AppendText(BuildDiagnostics.Mask(text) + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    bool Ask(string text) => Dispatcher.Invoke(()=>MessageBox.Show(Window.GetWindow(this),text,"パック構築",
        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) == MessageBoxResult.Yes);

    void CopyLog_Click(object sender,RoutedEventArgs e)
    {
        if (LogBox.Text.Length == 0) return;
        if (!BuildFailureWindow.Copy(LogBox.Text))
        {
            LogBox.Focus();
            LogBox.SelectAll();
            MessageBox.Show("クリップボードが使用中です。Ctrl+C でコピーしてください。");
        }
        else if (_cts == null) Status.Text = "解析・構築ログをコピーしました。";
    }

    void LastFailure_Click(object sender,RoutedEventArgs e)
    {
        if (_failure != null) new BuildFailureWindow(_failure) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    async Task Run(string title, Func<CancellationToken,Task> work)
    {
        if (_cts != null) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        Status.Text = title;
        Buttons();
        try
        {
            await work(cts.Token);
            if (Status.Text == title) Status.Text = "完了";
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested || ex is not TaskCanceledException && ex.InnerException == null)
        { Status.Text = "処理を中止しました。公開構成は変更していません。"; }
        catch (Exception ex)
        {
            string context = $"{PackName.Text}   Minecraft {Mc.Text} / {Loader.Text} {LoaderVer.Text}\n{Status.Text}";
            string history = LogBox.Text;
            _failure = await Task.Run(()=>BuildDiagnostics.Create(title,context,ex,history));
            try
            {
                PackAudit.Learn(_store.DataDirectory,_failure.Log);
                var previous=RevisionTools.Remember(_store.DataDirectory,_failure.Cause,"",false);
                if(previous!="") _failure=_failure with { Advice=_failure.Advice+"\n前回の対処  "+previous };
            }
            catch(IOException) { }
            Log("停止  " + _failure.Cause + "\n" + _failure.Advice);
            Status.Text = "処理を停止しました。「前回のエラー」で原因とログを確認できます。";
            LastFailure.IsEnabled = true;
            LastFailure_Click(this,new RoutedEventArgs());
        }
        finally { Publishing = false; _cts = null; Buttons(); }
    }

    IProgress<SyncProgressInfo> Progress() => new Progress<SyncProgressInfo>(p =>
    {
        if (_cts == null) return;
        Status.Text = p.Message + "  " + p.CurrentFileName;
        Bar.IsIndeterminate = p.IsIndeterminate;
        Bar.Value = p.Percentage;
    });

    static int Number(TextBox field, string label) => int.TryParse(field.Text,out var n) ? n :
        throw new InvalidDataException(label + " は数値で指定してください。");

    void SaveOptions()
    {
        int n = Number(Retries,"修正回数");
        if (n is < 0 or > 20) throw new InvalidDataException("修正回数は0〜20で指定してください。");
        if (!Path.IsPathFullyQualified(RootPath.Text.Trim())) throw new InvalidDataException("生成先の親フォルダを選んでください。");
        Options.Retries = n;
        Options.Root = Path.GetFullPath(RootPath.Text.Trim());
        Options.Template = TemplatePath.Text.Trim();
        Options.Dashboard = Dashboard.Text.Trim();
        _store.SaveSettings(_settings);
        if (_store.LastError != null) throw new IOException("設定の保存先を確認してください。",_store.LastError);
    }

    BuildRecipe Read(bool restoring = false)
    {
        SaveOptions();
        var r = Clone(_current);
        r.Name = PackName.Text.Trim();
        r.Source = Path.TrimEndingDirectorySeparator(SourcePath.Text.Trim());
        r.Existing = Path.TrimEndingDirectorySeparator(ExistingPath.Text.Trim());
        if (!Path.IsPathFullyQualified(r.Source) || r.Existing != "" && !Path.IsPathFullyQualified(r.Existing))
            throw new InvalidDataException("元フォルダを絶対パスで指定してください。");
        r.Base = PackPathService.GetPackFolder(Options.Root, r.Name);
        r.Minecraft = Mc.Text.Trim();
        r.Loader = Loader.Text;
        r.Version = LoaderVer.Text.Trim();
        r.ServerMemory = Number(Ram,"サーバーメモリ");
        r.ClientMemory = Number(ClientRam,"配信用メモリ");
        r.Port = Number(Port,"ポート");
        r.Java = JavaPath.Text.Trim();
        r.Utilities = Utilities.IsChecked == true;
        r.Performance = Performance.IsChecked == true;
        r.Dependencies = Dependencies.IsChecked == true;
        r.Waystones = Waystones.IsChecked == true;
        var existing = _settings.SharedPacks.FirstOrDefault(p=>p.Name.Equals(r.Name,StringComparison.OrdinalIgnoreCase));
        if (existing != null && existing.Id != r.Id)
        {
            if (r.Existing == "" || !existing.FolderPath.TrimEnd('\\').Equals(r.Source,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("同名の配信パックがあります。既存パックの取り込みには現在の配信先とサーバーを指定してください。");
            r.Id = existing.Id;
        }
        if (existing == null && _current.Base == "" && BuildFiles.UnpublishedId(r.Base) is string id &&
            _settings.SharedPacks.All(p=>p.Id != id) && Options.Recipes.All(p=>p.Id != id))
            r.Id = id;
        BuildFiles.Validate(r,Options.Template,restoring);
        return r;
    }

    void New_Click(object sender,RoutedEventArgs e) { Recipes.SelectedIndex = -1; Show(new()); }
    void Recipe_Changed(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (Recipes.SelectedItem is BuildRecipe r) Show(r);
    }
    void Filter_Click(object sender,RoutedEventArgs e) => ModGrid.ItemsSource =
        OnlyNew.IsChecked == true ? _rows.Where(m => m.Played == "初回").ToList() : _rows;
    void Stop_Click(object sender,RoutedEventArgs e) => _cts?.Cancel();
    void Eula_Click(object sender,RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://www.minecraft.net/eula") {UseShellExecute = true});
    async void Save_Click(object sender,RoutedEventArgs e) =>
        await Run("共通設定を保存中",_=> { SaveOptions(); Status.Text = "保存先・テンプレート・URL・修正回数を保存しました。"; return Task.CompletedTask; });

    async Task Versions(CancellationToken token, string selected = "")
    {
        var versions = await new LoaderVersionService().GetLoaderVersionsAsync(Mc.Text.Trim(),Loader.Text,token);
        LoaderVer.ItemsSource = versions;
        LoaderVer.Text = selected != "" ? selected : versions.FirstOrDefault(v=>!v.Contains('-')) ?? versions.FirstOrDefault() ?? "";
        Status.Text = "ローダーのバージョンを確認してください。";
    }
    async void Versions_Click(object sender,RoutedEventArgs e) => await Run("候補を取得中",t=>Versions(t));
    async void Browse_Click(object sender,RoutedEventArgs e)
    {
        var field = (TextBox)FindName((string)((Button)sender).Tag);
        if (field.IsReadOnly) return;
        var picker = new Microsoft.Win32.OpenFolderDialog();
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        field.Text = picker.FolderName;
        if (field == ExistingPath)
        {
            await Run("既存設定を確認中",_ =>
            {
                var p = BuildRuntime.ReadProperties(field.Text);
                if (p.TryGetValue("server-port",out string? port)) Port.Text = port;
                var bat = Path.Combine(field.Text,"run.bat");
                if (File.Exists(bat))
                {
                    var s = File.ReadAllText(bat);
                    var memory = Regex.Match(s,@"(?i)-Xmx(\d+)G");
                    if (memory.Success) Ram.Text = memory.Groups[1].Value;
                    var ver = Regex.Match(s,@"(?i)forge[/\\](1\.\d+\.\d+)-([\d.]+)/win_args");
                    if (ver.Success) { Mc.Text = ver.Groups[1].Value; Loader.SelectedItem = "Forge"; LoaderVer.Text = ver.Groups[2].Value; }
                    var java = Regex.Match(s,"\"([A-Za-z]:[^\"]+java.exe)\"");
                    if (java.Success) JavaPath.Text = java.Groups[1].Value;
                }
                Log("既存サーバーを参照します。元の設定・ワールドには書き込みません。");
                return Task.CompletedTask;
            });
        }
        if (field != SourcePath) return;
        if (!PackName.IsReadOnly) PackName.Text = new DirectoryInfo(field.Text).Name;
        if (_current.Base != "") return;
        await Run("Minecraft・ローダーを推定中",async token =>
        {
            string source = field.Text;
            var pack = await Task.Run(()=>ModHistoryScanner.Scan(source,token:token),token);
            string hint = pack.Jars.Select(m=>BuildAnalyzer.GameHint(m.File.Jar,m.File.Version)).Where(h=>h!="").GroupBy(h=>h)
                .OrderByDescending(g=>g.Count()).Select(g=>g.Key).FirstOrDefault() ?? "";
            if (pack.Minecraft != "" || hint != "") Mc.Text = pack.Minecraft != "" ? pack.Minecraft : hint;
            if (LoaderInfoService.IsSupportedType(pack.Loader)) Loader.SelectedItem = pack.Loader;
            if (pack.Jars.Any(m=>m.File.Jar.StartsWith("legacyconnector-",StringComparison.OrdinalIgnoreCase)))
            { Mc.Text = "1.21.1"; Loader.SelectedItem = "NeoForge"; }
            await Versions(token, pack.LoaderVersion);
        });
    }

    async void Analyze_Click(object sender,RoutedEventArgs e) => await Run("構成を解析中",async token =>
    {
        _draft = null;
        _rows = [];
        _signature = "";
        ModGrid.ItemsSource = null;
        LogBox.Clear();
        var recipe = Read();
        _api = new();
        var snapshot = await Task.Run(()=>BuildFiles.Snapshot(recipe.Source,token),token);
        if (recipe.SourceState.Count > 0) Log(BuildFiles.Difference(recipe,snapshot));
        recipe.SourceState = snapshot;
        _rows = await Task.Run(()=>BuildAnalyzer.AnalyzeAsync(recipe,Options,History.LoadHost(),_api,Log,token),token);
        _current = recipe;
        _signature = JsonSerializer.Serialize(recipe);
        Filter_Click(sender,e);
        foreach(var warning in PackAudit.Warnings(_rows)) Log("注意  "+warning);
        Summary.Text = $"全 {_rows.Count} 件   初回 {_rows.Count(m=>m.Played=="初回")} 件   互換候補 {_rows.Count(m=>m.Route is BuildAnalyzer.Legacy or BuildAnalyzer.Sinytra)} 件   除外 {_rows.Count(m=>!m.Client && !m.Server)} 件";
        foreach (var m in _rows.Where(m=>m.Route!=BuildAnalyzer.Normal || m.Needs.Count>0))
            Log($"{m.Name}  {m.Route}  {string.Join(", ",m.Needs.Select(n=>n.Id+" "+n.Range).Distinct())}");
        foreach (var target in new[] {ModTarget.Client,ModTarget.Server})
            Log(target.Label()+"の追加候補  "+string.Join(", ",ModSidePolicy.Names(_settings.BasicModInstallations.Where(e=>
                e.Utility ? recipe.Utilities : !e.Preset || recipe.Performance),target,recipe.Loader,recipe.Waystones)));
        Status.Text = "解析完了。配信先を確認し、EULAに同意して一括構築を開始してください。";
    });

    PackBuilder Service() => new(Options,_api,Log,Ask,Progress());

    async void Build_Click(object sender,RoutedEventArgs e) => await Run("構築中",token=>StartAsync(null,token));
    async void Restore_Click(object sender,RoutedEventArgs e) => await Run("復元準備中",async token =>
    {
        if(Backups.SelectedItem?.ToString()==RevisionTools.VerifiedLabel)
        {
            if(Ask("現在のワールドと設定を維持し、最後の公開テスト時の MOD 構成を再テストしますか？")) await StartAsync(_current.Live,token);
            return;
        }
        var folder = BuildFiles.Backups(_current).Single(p=>Path.GetFileName(p) == Backups.SelectedItem?.ToString());
        if (Ask("選択した世代のワールドも復元対象です。公開承認前に再テストしますか？")) await StartAsync(folder,token);
    });

    async Task StartAsync(string? restore,CancellationToken token)
    {
        if (Eula.IsChecked != true) throw new InvalidOperationException("Minecraft EULA を確認してください。");
        var recipe = Read(restore != null);
        if (restore == null)
        {
            if (JsonSerializer.Serialize(recipe) != _signature) throw new InvalidOperationException("構築条件が変更されています。もう一度解析してください。");
            if (!_rows.Any(m=>m.Client)) throw new InvalidDataException("配信用 MOD がありません。");
        }
        else
        {
            var saved = JsonSerializer.Deserialize<BuildRecipe>(File.ReadAllText(Path.Combine(restore,"recipe.json")))!;
            if (recipe.Id != saved.Id || recipe.Base != saved.Base) throw new IOException("復元元が一致しません。");
            saved.Source = recipe.Source;
            saved.Existing = recipe.Existing;
            saved.Java = recipe.Java;
            saved.ProfileId = recipe.ProfileId;
            recipe = saved;
        }
        if (!Ask($"{recipe.Name}  {recipe.LoaderId}  / サーバー {recipe.ServerMemory} GB\nテストでは選んだMODとインストーラーをこのPCで実行し、公式ランチャーに確認用プロフィールを登録します。\n本番サーバーと公式ランチャーを終了し、信頼できるMODのみで開始してください。\n\n構築を開始しますか？")) return;
        _draft = null;
        var svc = Service();
        var entries = Clone(_settings.BasicModInstallations);
        _draft = await Task.Run(()=>svc.BuildAsync(recipe,_rows,entries,token,restore),token);
        foreach (var text in _draft.Warnings) Log("注意  " + text);
        if (_draft.LaunchError != null) throw _draft.LaunchError;
        Status.Text = _draft.LaunchMessage;
    }

    async void Relaunch_Click(object sender,RoutedEventArgs e) => await Run("今回のテスト用構成を再登録中",async token =>
    {
        var draft = _draft!;
        await Task.Run(()=>BuildRuntime.RegisterTrial(draft),token);
        Log("テスト用構成  " + draft.TrialClient);
        Log(draft.LaunchMessage);
        if (draft.LaunchError != null) throw draft.LaunchError;
        Status.Text = draft.LaunchMessage;
    });

    async void Verify_Click(object sender,RoutedEventArgs e) => await Run("クライアントを検証中",async token =>
    {
        var draft = _draft!;
        var svc = Service();
        if (!await Task.Run(()=>svc.CheckClientAsync(draft,token),token))
        {
            if (draft.LaunchError != null) throw draft.LaunchError;
            Status.Text = draft.LaunchMessage;
            return;
        }
        if (!Ask("テスト用構成のタイトル画面まで到達し、ゲームを終了しましたか？\n「いいえ」の場合は公開できません。")) return;
        draft.ClientPassed = true;
        Log(string.Join("\n",draft.Warnings.Concat(draft.Repairs)));
        Status.Text = "起動確認済み。警告・退避内容を確認し、公開を承認してください。";
    });

    async void Publish_Click(object sender,RoutedEventArgs e) => await Run("公開を準備中",async token =>
    {
        var draft = _draft!;
        if (!draft.Restored && JsonSerializer.Serialize(Read()) != _signature)
            throw new InvalidOperationException("構築条件が変更されています。再度解析、構築してください。");
        var recipe = draft.Recipe;
        var register = Register.IsChecked == true;
        SaveOptions();
        if (draft.Warnings.Count > 0) Log(string.Join("\n",draft.Warnings));
        var risk=await Task.Run(()=>RevisionTools.Risk(Directory.Exists(recipe.Server)?recipe.Server:recipe.Existing,draft.Server,token),token);
        if(risk!="")
        {
            Log(risk);
            if(!Ask("既存ワールドからブロックや地形が失われる可能性があります。\n"+string.Join("\n",risk.Split('\n').Take(12))+"\n更新前の世代を保管して続行しますか？")) return;
        }
        if (!Ask($"{recipe.Name}  {recipe.Minecraft} / {recipe.LoaderId}\nサーバー・クライアント起動確認済み\n" +
            $"注意 {draft.Warnings.Count} 件  修正 {draft.Repairs.Count} 件\n" +
            string.Join("\n",draft.Warnings.Concat(draft.Repairs).Take(7)) +
            (draft.ModsOnly ? "\nワールドを維持し MOD を復元します。" : draft.Restored ? "\nワールドも選択した世代に戻ります。" : "") +
            (register ? "\nダッシュボードの起動先も登録・更新します。" : "\nダッシュボード登録なし") +
            "\n配信パックとプレイ記録を更新しますか？")) return;
        var prior = _settings.SharedPacks.FirstOrDefault(p=>p.Id == recipe.Id);
        if (_settings.SharedPacks.Any(p=>p.Id != recipe.Id && p.Name.Equals(recipe.Name,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("同じ名前が登録されています。");
        var share = recipe.Share((prior?.PackVersion ?? 0)+1);
        if (prior != null) share.InitialSyncOnlyPatterns = prior.InitialSyncOnlyPatterns;
        var historyStore = History;
        var scan = await Task.Run(()=>BuildPublication.PrepareAsync(draft,share,token),token);
        token.ThrowIfCancellationRequested();
        Publishing = true;
        Buttons();
        var oldRecipes = Options.Recipes.ToList();
        var oldPacks = _settings.SharedPacks.ToList();
        var oldSides = Clone(Options.SideOverrides);
        var history = historyStore.LoadHost();
        var oldHistory = Clone(history);
        bool savedHistory = false;
        try
        {
            await BuildFiles.RotateAsync(draft,async () =>
            {
                history.Import(scan);
                ModHistoryStore.Save(historyStore.HostFile,history);
                savedHistory = true;
                _settings.SharedPacks.RemoveAll(p=>p.Id == recipe.Id);
                _settings.SharedPacks.Add(share);
                Options.Recipes.RemoveAll(p=>p.Id == recipe.Id);
                Options.Recipes.Add(recipe);
                if (!draft.Restored)
                    foreach (var m in _rows.Where(m=>m.Route is not (BuildAnalyzer.Blocked or BuildAnalyzer.Unsupported)))
                        Options.SideOverrides[m.Key(recipe)] = (m.Client?"C":"") + (m.Server?"S":"");
                _store.SaveSettings(_settings);
                if (_store.LastError != null) throw new IOException("ランチャー設定を保存できませんでした。");
                if (register)
                {
                    await BuildDashboard.RegisterAsync(recipe,Options.Dashboard,CancellationToken.None);
                    _store.SaveSettings(_settings);
                }
            },Log);
        }
        catch
        {
            _settings.SharedPacks = oldPacks;
            Options.Recipes = oldRecipes;
            Options.SideOverrides = oldSides;
            _store.SaveSettings(_settings);
            if (savedHistory) ModHistoryStore.Save(historyStore.HostFile,oldHistory);
            Recipes.ItemsSource = oldRecipes;
            throw;
        }
        if(_settings.DiscordEnabled) _=ServerWatch.NotifyAsync($"パック公開  {recipe.Name} v{share.PackVersion}");
        _noticed.Remove(recipe.Id);
        Recipes.ItemsSource = null;
        Recipes.ItemsSource = Options.Recipes;
        Recipes.SelectedItem = recipe;
        _refresh();
        Status.Text = $"{recipe.Name} v{share.PackVersion} を配信一覧・プレイ記録に登録しました。";
        Log("サーバー  "+recipe.Server+"\n配信  "+recipe.Client);
    });
}


