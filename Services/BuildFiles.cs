using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public static class BuildFiles
{
    public static void Validate(BuildRecipe r, string template, bool restoring = false)
    {
        if (!PackPathService.IsValidPackName(r.Name) || r.Name.Length > 70 || !Guid.TryParseExact(r.Id, "N", out _) ||
            !Regex.IsMatch(r.Minecraft, @"^1\.\d{1,2}(\.\d{1,2})?$") || !LoaderInfoService.IsSupportedType(r.Loader) ||
            !Regex.IsMatch(r.Version, @"^\d[\w.+-]{0,64}$") || r.Version.Contains("..") ||
            r.Port is < 1 or > 65535 || r.ServerMemory is < 1 or > 128 || r.ClientMemory is < 1 or > 64)
            throw new InvalidDataException("パック名・バージョン・メモリ・ポートを確認してください。");
        if (!restoring && !Directory.Exists(Path.Combine(r.Source, "mods"))) throw new DirectoryNotFoundException("元パックの mods がありません。");
        if (!restoring && r.Existing != "" && (!Directory.Exists(Path.Combine(r.Existing, "mods")) ||
            !File.Exists(Path.Combine(r.Existing, "server.properties"))))
            throw new InvalidDataException("取り込み元は mods と server.properties のあるサーバーを選んでください。");
        if (!Path.IsPathFullyQualified(r.Base) || !Path.GetFileName(r.Base).Equals(r.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("生成先の指定が不正です。");
        ModSidePolicy.CheckSeparateFolders(r.Base, [r.Source, r.Existing, template]);
        if (r.Existing != "") ModSidePolicy.CheckSeparateFolders(r.Source, [r.Existing]);
        foreach (var path in new[] {r.Base, r.Source, r.Existing, template,r.Live, r.Server, r.Client, Path.Combine(r.Base,"Backups"),
            Path.Combine(r.Base,"Drafts"),Path.Combine(r.Base,"Tests")}.Where(s => s != ""))
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("リンク先は使用できません " + dir.FullName);
        CheckOwner(r);
    }

    public static string? UnpublishedId(string folder)
    {
        var marker = Path.Combine(folder,".craftsync-build");
        if (!File.Exists(marker) || Directory.Exists(Path.Combine(folder,"Published")) ||
            Directory.Exists(Path.Combine(folder,"Backups")) ||
            File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint) || new FileInfo(marker).Length != 32) return null;
        var id = File.ReadAllText(marker);
        return Guid.TryParseExact(id,"N",out _) ? id : null;
    }

    public static void CheckOwner(BuildRecipe r)
    {
        if (!Directory.Exists(r.Base)) return;
        if (File.GetAttributes(r.Base).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("リンクは使用できません。");
        var marker = Path.Combine(r.Base, ".craftsync-build");
        if (File.Exists(marker) && !File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint) &&
            File.ReadAllText(marker) == r.Id) return;
        if (Directory.EnumerateFileSystemEntries(r.Base).Any())
            throw new IOException("生成先に別のデータがあります。空の保存先を指定してください。");
    }

    public static IEnumerable<string> Files(string root)
    {
        if (!Directory.Exists(root)) yield break;
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("リンクを検出 " + root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("リンクを検出 " + path);
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var child in Files(path)) yield return child;
            }
            else yield return path;
        }
    }

    public static void Copy(string from, string to, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, true);
    }

    public static void CopyTree(string from, string to, CancellationToken token, Func<string,bool>? filter = null)
    {
        foreach (string file in Files(from))
        {
            string relative = Path.GetRelativePath(from, file);
            if (filter?.Invoke(relative) != false) Copy(file, Path.Combine(to, relative), token);
        }
    }

    public static bool IncludeAsset(string relative, bool server)
    {
        string file = relative.Replace('\\','/').ToLowerInvariant();
        if (file.StartsWith("mods/") || file.EndsWith(".jar") || file.EndsWith(".bat") || file.EndsWith(".exe") ||
            file.EndsWith(".ps1") || file.EndsWith(".cmd") || file.EndsWith(".tmp") || file.EndsWith(".bak")) return false;
        if (server && (file.StartsWith("resourcepacks/") || file.StartsWith("shaderpacks/") ||
            file.StartsWith("kubejs/client_scripts/") || file.Contains("-client."))) return false;
        if (!server && (file.Contains("-server.") || file.Contains("rcon_password") || file.Contains("secrets/"))) return false;
        return true;
    }

    public static Dictionary<string,string> Snapshot(string source, CancellationToken token = default)
    {
        var files = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in PackSyncPolicy.Folders)
        foreach (var path in Files(Path.Combine(source, dir)))
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            files[Path.GetRelativePath(source, path)] = $"{info.Length}/{info.LastWriteTimeUtc.Ticks}";
        }
        return files;
    }

    public static string Difference(BuildRecipe recipe, Dictionary<string,string> actual)
    {
        var last = recipe.SourceState;
        var changes = actual.Keys.Except(last.Keys).Select(p => "＋ " + p)
            .Concat(last.Keys.Except(actual.Keys).Select(p => "－ " + p))
            .Concat(actual.Keys.Intersect(last.Keys).Where(p => last[p] != actual[p]).Select(p => "更新 " + p)).ToList();
        return changes.Count == 0 ? "" : $"元パックに変更 {changes.Count} 件\n" + string.Join("\n", changes.Take(80));
    }

    public static string Signature(BuildDraft draft, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string dir in new[] {draft.Client, draft.Server})
        foreach (var path in Files(dir).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(draft.Directory, path)));
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string[] Backups(BuildRecipe recipe)
    {
        string root = Path.Combine(recipe.Base, "Backups");
        if (!Directory.Exists(root)) return [];
        return Directory.GetDirectories(root).Where(d => Regex.IsMatch(Path.GetFileName(d), @"^\d{8}-\d{9}-[a-f0-9]{8}$") &&
            !File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint) &&
            File.Exists(Path.Combine(d,".revision")) && File.ReadAllText(Path.Combine(d,".revision")) == recipe.Id)
            .OrderDescending(StringComparer.Ordinal).ToArray();
    }

    public static void EnsureStopped(string server)
    {
        foreach (string file in Files(server).Where(f => Path.GetFileName(f) == "session.lock"))
        {
            try
            {
                using var handle = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                handle.Lock(0,1);
                handle.Unlock(0,1);
            }
            catch (IOException) { throw new IOException("サーバーを停止してから再試行してください。 " + file); }
        }
    }

    public static string Inventory(string server) => !Directory.Exists(server) ? "" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Files(server).Order().Select(p =>
        {
            var info = new FileInfo(p);
            return $"{p}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        })))));

    // Only a verified, owned revision is rotated. External source and imported servers stay untouched.
    public static async Task RotateAsync(BuildDraft draft, Func<Task> register, Action<string> log)
    {
        var r = draft.Recipe;
        CheckOwner(r);
        if (!File.Exists(Path.Combine(r.Base, ".craftsync-build"))) throw new IOException("管理情報がありません。");
        if (Directory.Exists(r.Live) && File.ReadAllText(Path.Combine(r.Live, ".revision")) != r.Id)
            throw new IOException("管理外の公開先です。");
        string archive = Path.Combine(r.Base, "Backups", DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        File.WriteAllText(Path.Combine(draft.Directory, ".revision"), r.Id);
        File.WriteAllText(Path.Combine(draft.Directory, "recipe.json"), JsonSerializer.Serialize(r));
        bool previous = Directory.Exists(r.Live);
        if (previous) Directory.Move(r.Live, archive);
        bool moved = false;
        try
        {
            Directory.Move(draft.Directory, r.Live);
            moved = true;
            await register();
        }
        catch
        {
            if (moved) Directory.Move(r.Live, draft.Directory);
            if (previous) Directory.Move(archive, r.Live);
            throw;
        }
        try
        {
            foreach (var obsolete in Backups(r).Skip(2))
            {
                _ = Files(obsolete).Count();
                Directory.Delete(obsolete, true);
            }
        }
        catch (IOException ex) { log("旧バックアップの整理を保留 " + ex.Message); }
        catch (UnauthorizedAccessException ex) { log("旧バックアップの整理を保留 " + ex.Message); }
    }
}
