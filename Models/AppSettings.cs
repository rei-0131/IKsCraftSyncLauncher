using System.Collections.Generic;

namespace IKsCraftSyncLauncher.Models
{
    public class SharedPack
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string FolderPath { get; set; } = string.Empty;
        public string ServerFolderPath { get; set; } = string.Empty;
        public bool IncludeWaystones { get; set; }
        public string MinecraftVersion { get; set; } = "1.20.1";
        public string LoaderType { get; set; } = "Fabric";
        public string LoaderVersion { get; set; } = "0.15.11";
        public int AllocatedMemoryGb { get; set; } = 4;
        public bool IsSharing { get; set; } = true;
        public int PackVersion { get; set; } = 1;
        public List<string> InitialSyncOnlyPatterns { get; set; } = new List<string>
        {
            "options.txt",
            "optionsof.txt",
            "optionsshaders.txt",
            "config/sodium-options.json",
            "config/embeddium-options.json",
            "config/rubidium-options.json",
            "config/iris.properties",
            "config/oculus.properties",
            "config/*keybind*",
            "config/controlling-client.toml"
        };
    }

    public class ModpackManifest
    {
        public string PackName { get; set; } = "My Modpack";
        // ★追加: パックの実体ID(SharedPack.Id)。同名で再登録されたパックを検出できる。
        public string Changes { get; set; } = "";
        public string PackId { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0.0";
        public int PackVersion { get; set; } = 1;
        public string MinecraftVersion { get; set; } = "1.20.1";
        public string Loader { get; set; } = "fabric-0.14.22";
        public int AllocatedMemoryGb { get; set; } = 4;
        public List<string> InitialSyncOnlyPatterns { get; set; } = new List<string>();
        public List<FileEntry> Files { get; set; } = new List<FileEntry>();
    }

    public class AppSettings
    {
        public bool DiscordEnabled { get; set; }
        public BuildPreferences Builder { get; set; } = new();
        public string ClientInstancesFolder { get; set; } = string.Empty;
        public string LastHostUrl { get; set; } = "http://localhost:9123";
        public string ConnectionMode { get; set; } = "Porthole";
        public List<SharedPack> SharedPacks { get; set; } = new List<SharedPack>();
        public List<SyncHistoryEntry> SyncHistory { get; set; } = new List<SyncHistoryEntry>();
        public List<KnownClientRecord> KnownClients { get; set; } = new List<KnownClientRecord>();

        public string AppUpdateFilePath { get; set; } = string.Empty;
        public string AppUpdateVersion { get; set; } = string.Empty;
        public string AppUpdateChangelog { get; set; } = string.Empty;
        public string AppUpdateSha256 { get; set; } = string.Empty;

        public string PendingVersion { get; set; } = string.Empty;
        public string PendingChangelog { get; set; } = string.Empty;

        public int MaxDownloadSpeedKbps { get; set; } = 0;
        public int MaxParallelDownloads { get; set; } = 6;

        public bool OverrideHostMemory { get; set; } = false;
        public int ClientAllocatedMemoryGb { get; set; } = 4;
        public bool AutoLaunchAfterSync { get; set; } = true;
        public string ClientId { get; set; } = System.Guid.NewGuid().ToString("N");
        public string ClientDisplayName { get; set; } = System.Environment.MachineName;
        public List<string> FavoritePacks { get; set; } = new List<string>();
        public List<string> RecentPacks { get; set; } = new List<string>();
        public bool HostMonitorExpanded { get; set; } = true;
        public int HostMonitorSelectedTab { get; set; } = 0;

        // ★追加: 厳密ハッシュ検証オプション
        public bool ForceStrictHashCheck { get; set; } = true;

        // ★追加: 告知板(ホスト発信・クライアント表示)
        public string HostAnnouncement { get; set; } = string.Empty;
        public System.DateTime HostAnnouncementAtUtc { get; set; } = System.DateTime.MinValue;
        public System.DateTime LastAnnouncementAtUtc { get; set; } = System.DateTime.MinValue;

        // ★追加: 定期自動同期(既定OFF。同期のみ、自動起動しない)
        public bool AutoSyncEnabled { get; set; } = false;
        public int AutoSyncIntervalMinutes { get; set; } = 10;

        // ★追加: 接続失敗時のフォールバック用ホストURL(最大10件)
        public List<string> RecentHostUrls { get; set; } = new List<string>();

        // ★追加: サーバー状況ダッシュボード(Minecraft_Server_Status)のURL。空なら接続先URLのホスト部で既定ポート(9080)のURLを作る。
        public bool DashboardPortMigrated { get; set; }
        public string StatusDashboardUrl { get; set; } = string.Empty;

        // ★追加: ホスト側で基本導入する軽量化Mod(Mod名で登録し、パックのMC版本・ローダーに合う版をmodsへ取り込む)
        public List<BasicModEntry> BasicModInstallations { get; set; } = new List<BasicModEntry>();
        public bool ModDefaultsV41Applied { get; set; }
        public bool ModDefaultsV411Applied { get; set; }
        public bool GraveStoneDefaultApplied { get; set; }
        public bool AutoImportBasicModsOnPackUpdate { get; set; } = true;
    }

    public class BasicModEntry
    {
        public string ModName { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public bool Client { get; set; } = true;
        public bool Server { get; set; }
        public bool Preset { get; set; }
        public bool Utility { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string Kind => Utility ? "便利" : Preset ? "最適化" : "手動";

        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayName => ModName switch
        {
            "timeless-and-classics-zero" => "TaCZ",
            "BetterTab" => "BetterTab (FTB Quests)",
            "better-village" => "Better Village",
            "shulkerboxtooltip" => "Shulker Box Tooltip",
            "better-advancements" => "Better Advancements",
            "equipment-compare" => "Equipment Compare",
            "betterf3" => "BetterF3",
            "chat-heads" => "Chat Heads",
            "crafting-tweaks" => "Crafting Tweaks",
            "trashslot" => "TrashSlot",
            "immersive-aircraft" => "Immersive Aircraft",
            "mmmmmmmmmmmm" => "MmmMmmMmmMmm",
            "jade-modded-entities" => "Jade Modded Entities",
            "nbt-autocomplete" => "NBT Autocomplete",
            "sophisticated-backpacks" => "Sophisticated Backpacks",
            "adaptive-performance-tweaks" => "Adaptive Performance Tweaks",
            "mobtimizations" => "Mobtimizations",
            _ => ModName
        };

        public override string ToString() => ModName;
    }

    public class SyncHistoryEntry
    {
        public string Timestamp { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string PackName { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string Details { get; set; } = string.Empty;
        public long DownloadBytes { get; set; }
        public bool AutoLaunched { get; set; }
    }

    public class KnownClientRecord
    {
        public string ClientId { get; set; } = string.Empty;
        public string ReportedName { get; set; } = string.Empty;
        public string CustomDisplayName { get; set; } = string.Empty;
        public string LauncherVersion { get; set; } = string.Empty;
        public string LastPackName { get; set; } = string.Empty;
        public int LastPackVersion { get; set; }
        public System.DateTime FirstSeenUtc { get; set; } = System.DateTime.UtcNow;
        public System.DateTime LastSeenUtc { get; set; } = System.DateTime.UtcNow;

        [System.Text.Json.Serialization.JsonIgnore]
        public string EffectiveDisplayName => !string.IsNullOrWhiteSpace(CustomDisplayName)
            ? CustomDisplayName
            : !string.IsNullOrWhiteSpace(ReportedName) ? ReportedName : "Unknown";

        public override string ToString()
        {
            string reported = string.IsNullOrWhiteSpace(ReportedName) ? "Unknown" : ReportedName;
            string pack = string.IsNullOrWhiteSpace(LastPackName)
                ? "未選択"
                : LastPackVersion > 0 ? $"{LastPackName} v{LastPackVersion}" : LastPackName;
            return $"{EffectiveDisplayName}  |  PC名: {reported}  |  {pack}  |  最終接続: {LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        }
    }

    public class ZipDownloadRequest
    {
        public string PackName { get; set; } = string.Empty;
        public List<string> Files { get; set; } = new List<string>();
    }

    public class DiffRequest
    {
        public string PackName { get; set; } = string.Empty;
        public int LocalPackVersion { get; set; }
        public List<FileEntry> LocalFiles { get; set; } = new List<FileEntry>();
        public List<string> ActualFiles { get; set; } = new List<string>();
        public bool HasActualFileList { get; set; }
    }

    public class DiffResponse
    {
        public int HostPackVersion { get; set; }
        public bool IsUpToDate { get; set; }
        public List<string> Added { get; set; } = new List<string>();
        public List<string> Modified { get; set; } = new List<string>();
        public List<string> Deleted { get; set; } = new List<string>();
        public long DownloadBytes { get; set; }
    }

    public class ClientStatusReport
    {
        public string ClientId { get; set; } = string.Empty;
        public string ClientName { get; set; } = string.Empty;
        public string LauncherVersion { get; set; } = string.Empty;
        public string PackName { get; set; } = string.Empty;
        public int PackVersion { get; set; }
    }

    public class ConnectedClientInfo : ClientStatusReport
    {
        public string ClientIp { get; set; } = string.Empty;
        public System.DateTime LastSeen { get; set; }
    }

    public class FileEntry
    {
        public ModOrigin? Origin { get; set; }
        public string Path { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
        public long Size { get; set; }
    }

    public sealed record ModOrigin(string Url, string Page, string Author, string Note)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string Provider => string.IsNullOrEmpty(Url) ? "手動" :
            Url.StartsWith("https://cdn.modrinth.com/",StringComparison.OrdinalIgnoreCase) ? "Modrinth" : "CurseForge";
    }
}
