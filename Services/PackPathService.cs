using System;
using System.IO;
using System.Linq;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// 表示用パック名を、クライアント保存先直下のフォルダ名として安全に扱うための共通処理。
    /// 身内利用でも、区切り文字やWindows予約名による誤保存・誤削除を防ぐ。
    /// </summary>
    public static class PackPathService
    {
        private static readonly string[] ReservedWindowsNames =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static bool IsValidPackName(string? packName)
        {
            if (string.IsNullOrWhiteSpace(packName) || packName.Length > 100) return false;
            if (packName is "." or ".." || Path.IsPathRooted(packName)) return false;
            if (!string.Equals(Path.GetFileName(packName), packName, StringComparison.Ordinal)) return false;
            if (packName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            if (packName.EndsWith(' ') || packName.EndsWith('.')) return false;

            string stem = Path.GetFileNameWithoutExtension(packName);
            return !ReservedWindowsNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
        }

        public static string GetPackFolder(string clientInstancesFolder, string packName)
        {
            if (!IsValidPackName(packName))
                throw new InvalidDataException($"パック名をフォルダ名として使用できません: {packName}");

            string root = Path.GetFullPath(clientInstancesFolder);
            string folder = Path.GetFullPath(Path.Combine(root, packName));
            string? parent = Path.GetDirectoryName(folder);
            if (!string.Equals(parent?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"パックの保存先がクライアントフォルダ直下ではありません: {packName}");
            }

            return folder;
        }
    }
}
