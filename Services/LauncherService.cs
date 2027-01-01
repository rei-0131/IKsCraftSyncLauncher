using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IKsCraftSyncLauncher.Services
{
    public class LauncherService
    {
        private static readonly string[] ProfileFiles = ["launcher_profiles.json", "launcher_profiles_microsoft_store.json"];
        private readonly string minecraftDir;
        private readonly Func<bool> isRunning;

        public LauncherService() : this(Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData), ".minecraft"), IsOfficialLauncherRunning) { }

        internal LauncherService(string directory, Func<bool> running)
        {
            minecraftDir = directory;
            isRunning = running;
        }

        private void EnsureClosed()
        {
            if (isRunning())
                throw new InvalidOperationException("公式Minecraft Launcherが起動中です。タスクトレイを含めて完全に終了してください。");
        }

        public void RegisterProfile(
    string packName,
    string packPath,
    string loaderVersion,
    int memoryGb, string? javaPath = null)
        {
            if (string.IsNullOrWhiteSpace(packName))
                throw new ArgumentException("パック名が指定されていません。", nameof(packName));

            if (string.IsNullOrWhiteSpace(packPath))
                throw new ArgumentException("パックフォルダが指定されていません。", nameof(packPath));

            if (string.IsNullOrWhiteSpace(loaderVersion))
                throw new ArgumentException("起動バージョンIDが指定されていません。", nameof(loaderVersion));

            // 相対パスや末尾区切り文字による問題を防ぐ
            string normalizedPackPath = Path.GetFullPath(packPath)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

            if (!Directory.Exists(normalizedPackPath))
            {
                throw new DirectoryNotFoundException(
                    $"パックフォルダが見つかりません。\n{normalizedPackPath}");
            }

            /*
             * 公式ランチャーが起動中だと、プロフィールファイルを書き換えても
             * メモリ上の古い設定が使用されたり、終了時に上書きされたりする。
             */
            EnsureClosed();

            bool foundAtLeastOne = false;
            int successfulUpdates = 0;
            var errors = new List<Exception>();

            foreach (string fileName in ProfileFiles)
            {
                string filePath = Path.Combine(minecraftDir, fileName);

                if (!File.Exists(filePath))
                    continue;

                foundAtLeastOne = true;

                try
                {
                    RegisterInJson(
                        filePath,
                        packName,
                        normalizedPackPath,
                        loaderVersion,
                        memoryGb, javaPath);

                    successfulUpdates++;
                }
                catch (Exception ex)
                {
                    errors.Add(
                        new IOException(
                            $"{fileName} の更新に失敗しました。",
                            ex));

                    Trace.TraceError(
                        $"ランチャープロフィールの書き込みエラー ({filePath}): {ex}");
                }
            }

            if (!foundAtLeastOne)
            {
                throw new FileNotFoundException(
                    "公式ランチャーのプロフィールファイルが見つかりませんでした。\n" +
                    $"検索先: {minecraftDir}");
            }

            /*
             * 現在のコードは、2ファイル中1ファイルだけ成功しても成功扱いだった。
             * 実際に使用中のファイルだけ失敗した場合、プロフィールが反映されない。
             */
            if (errors.Count > 0)
            {
                throw new IOException(
                    $"公式ランチャーのプロフィールファイルを完全には更新できませんでした。\n" +
                    $"成功: {successfulUpdates} 件\n" +
                    $"失敗: {errors.Count} 件\n\n" +
                    "公式ランチャーを完全終了して再試行してください。",
                    errors.Count == 1
                        ? errors[0]
                        : new AggregateException(errors));
            }

            if (successfulUpdates == 0)
            {
                throw new IOException(
                    "公式ランチャーのプロフィールファイルを更新できませんでした。");
            }
        }

        private void RegisterInJson(
    string filePath,
    string packName,
    string packPath,
    string loaderVersion,
    int memoryGb, string? javaPath)
        {
            string jsonString = File.ReadAllText(filePath);

            var rootObject = JsonNode.Parse(jsonString) as JsonObject
                ?? throw new InvalidDataException(
                    "ランチャープロフィールJSONのルートがオブジェクトではありません。");

            JsonObject profiles;

            if (rootObject["profiles"] == null)
            {
                profiles = new JsonObject();
                rootObject["profiles"] = profiles;
            }
            else
            {
                profiles = rootObject["profiles"] as JsonObject
                    ?? throw new InvalidDataException(
                        "ランチャープロフィールJSONの profiles がオブジェクトではありません。");
            }

            string profileKey = $"CraftSync_{packName}";

            JsonObject profile;

            if (profiles[profileKey] == null)
            {
                profile = new JsonObject();
                profiles[profileKey] = profile;
            }
            else
            {
                profile = profiles[profileKey] as JsonObject
                    ?? throw new InvalidDataException(
                        $"プロフィール {profileKey} がオブジェクトではありません。");
            }

            string normalizedPackPath = Path.GetFullPath(packPath)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

            string now = DateTime.UtcNow.ToString("O");

            profile["name"] = $"CraftSync - {packName}";
            profile["gameDir"] = normalizedPackPath;
            profile["lastVersionId"] = loaderVersion;
            if (!string.IsNullOrWhiteSpace(javaPath)) profile["javaDir"] = javaPath;
            profile["type"] = "custom";
            profile["icon"] = "Chest";
            profile["lastUsed"] = now;

            if (profile["created"] == null)
                profile["created"] = now;

            string javaArgs =
                profile["javaArgs"]?.GetValue<string>()
                ?? "-Xmx2G " +
                   "-XX:+UnlockExperimentalVMOptions " +
                   "-XX:+UseG1GC " +
                   "-XX:G1NewSizePercent=20 " +
                   "-XX:G1ReservePercent=20 " +
                   "-XX:MaxGCPauseMillis=50 " +
                   "-XX:G1HeapRegionSize=32M";

            /*
             * -Xmx10G、-Xmx4096Mなどを置換する。
             * 大文字・小文字も区別しない。
             */
            if (Regex.IsMatch(
                javaArgs,
                @"(?<!\S)-Xmx\d+[GM](?!\S)",
                RegexOptions.IgnoreCase))
            {
                javaArgs = Regex.Replace(
                    javaArgs,
                    @"(?<!\S)-Xmx\d+[GM](?!\S)",
                    $"-Xmx{memoryGb}G",
                    RegexOptions.IgnoreCase);
            }
            else
            {
                javaArgs = $"-Xmx{memoryGb}G {javaArgs}";
            }

            profile["javaArgs"] = javaArgs;

            /*
             * 最重要修正:
             * 作成したCraftSyncプロフィールを、公式ランチャーの選択状態にする。
             */
            rootObject["selectedProfile"] = profileKey;

            string updatedJson = rootObject.ToJsonString(
                new JsonSerializerOptions
                {
                    WriteIndented = true
                });

            EnsureClosed();
            if (File.ReadAllText(filePath) != jsonString)
                throw new IOException("公式ランチャーの設定が他の操作で変更されました。もう一度登録してください。");
            WriteAtomically(filePath, updatedJson);

            // 書き込み後に、本当に保存されたか検証する
            VerifyRegisteredProfile(
                filePath,
                profileKey,
                normalizedPackPath,
                loaderVersion);
        }

        private static void VerifyRegisteredProfile(
    string filePath,
    string profileKey,
    string expectedGameDir,
    string expectedVersionId)
        {
            string savedJson = File.ReadAllText(filePath);

            var savedRoot = JsonNode.Parse(savedJson) as JsonObject
                ?? throw new InvalidDataException(
                    "書き込み後のプロフィールJSONを解析できませんでした。");

            var savedProfiles = savedRoot["profiles"] as JsonObject
                ?? throw new InvalidDataException(
                    "書き込み後のJSONに profiles がありません。");

            var savedProfile = savedProfiles[profileKey] as JsonObject
                ?? throw new InvalidDataException(
                    $"書き込み後のJSONにプロフィール {profileKey} がありません。");

            string? savedGameDir =
                savedProfile["gameDir"]?.GetValue<string>();

            string? savedVersionId =
                savedProfile["lastVersionId"]?.GetValue<string>();

            string? selectedProfile =
                savedRoot["selectedProfile"]?.GetValue<string>();

            if (string.IsNullOrWhiteSpace(savedGameDir) ||
                !PathsEqual(savedGameDir, expectedGameDir))
            {
                throw new InvalidDataException(
                    "起動構成のゲームフォルダを正しく保存できませんでした。\n" +
                    $"期待値: {expectedGameDir}\n" +
                    $"保存値: {savedGameDir ?? "(なし)"}\n" +
                    $"対象JSON: {filePath}");
            }

            if (!string.Equals(
                savedVersionId,
                expectedVersionId,
                StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "起動構成のバージョンIDを正しく保存できませんでした。\n" +
                    $"期待値: {expectedVersionId}\n" +
                    $"保存値: {savedVersionId ?? "(なし)"}");
            }

            if (!string.Equals(
                selectedProfile,
                profileKey,
                StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "作成した起動構成を選択状態にできませんでした。\n" +
                    $"期待値: {profileKey}\n" +
                    $"保存値: {selectedProfile ?? "(なし)"}");
            }
        }

        private static bool PathsEqual(string first, string second)
        {
            string normalizedFirst = Path.GetFullPath(first)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

            string normalizedSecond = Path.GetFullPath(second)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

            return string.Equals(
                normalizedFirst,
                normalizedSecond,
                StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsLauncherName(string name) =>
            name.Equals("MinecraftLauncher",StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Minecraft",StringComparison.OrdinalIgnoreCase);

        // Store installs run Minecraft.exe under Microsoft.4297127D64EC6_... .
        // The package path need not contain "Minecraft Launcher" or even be accessible.
        private static bool IsOfficialLauncherRunning()
        {
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    try { if (IsLauncherName(process.ProcessName)) return true; }
                    catch (InvalidOperationException) { /* exited during enumeration */ }
                }
                return false;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        internal string? ProfileMismatch(string name, string expectedDirectory, string version)
        {
            bool found = false;
            foreach (var file in ProfileFiles)
            {
                string path = Path.Combine(minecraftDir,file);
                if (!File.Exists(path)) continue;
                var json = JsonNode.Parse(File.ReadAllText(path));
                var profile = json?["profiles"]?["CraftSync_" + name];
                if (profile == null) return $"「CraftSync - {name}」が {file} にありません。";
                found = true;
                string actual = profile["gameDir"]?.GetValue<string>() ?? "";
                if (!Path.IsPathFullyQualified(actual) || !PathsEqual(actual,expectedDirectory))
                {
                    return $"「CraftSync - {name}」の起動先が今回のテストと異なります。\n登録先  {actual}\n今回のテスト  {expectedDirectory}";
                }
                if (profile["lastVersionId"]?.GetValue<string>() != version)
                    return $"「CraftSync - {name}」のローダーが今回の {version} と異なります。";
            }
            return found ? null : "公式ランチャーのプロフィールファイルが見つかりません。";
        }

        private static void WriteAtomically(string destinationPath, string contents)
        {
            string? directory = Path.GetDirectoryName(destinationPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException("ランチャープロフィールの保存先を特定できませんでした。");

            string tempPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
            string backupPath = destinationPath + ".bak";

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough))
                {
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true))
                    {
                        writer.Write(contents);
                        writer.Flush();
                    }
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    File.Replace(tempPath, destinationPath, backupPath, ignoreMetadataErrors: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(destinationPath, backupPath, overwrite: true);
                    File.Move(tempPath, destinationPath, overwrite: true);
                }
                catch (IOException) when (File.Exists(tempPath))
                {
                    File.Copy(destinationPath, backupPath, overwrite: true);
                    File.Move(tempPath, destinationPath, overwrite: true);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 一時ファイルの削除失敗は、本来の更新結果を上書きしない。
                }
            }
        }

        // ★修正: Fabric 時に loader (fabric-0.15.11 等) の要素数(ハイフン1個)に対応できず、
        // 実際には存在しないパスを指して起動失敗になっていた判定不具合を解消
        public string GetActualVersionId(string loader, string mcVersion)
        {
            return LoaderInfoService.GetLauncherVersionId(loader, mcVersion);
        }

        public void LaunchOfficialLauncher()
        {
            string[] possiblePaths = new string[]
            {
                @"C:\XboxGames\Minecraft Launcher\Content\Minecraft.exe",
                @"C:\Program Files (x86)\Minecraft Launcher\MinecraftLauncher.exe",
                @"C:\Program Files\Minecraft Launcher\MinecraftLauncher.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Minecraft Launcher\MinecraftLauncher.exe")
            };

            foreach (var path in possiblePaths)
            {
                if (File.Exists(path))
                {
                    try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); return; }
                    catch { }
                }
            }

            try { Process.Start(new ProcessStartInfo { FileName = "minecraft://", UseShellExecute = true }); }
            catch (Exception) { throw new FileNotFoundException("公式ランチャーを起動できませんでした。手動で起動してください。"); }
        }
    }
}
