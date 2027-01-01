using System;
using System.IO;

namespace IKsCraftSyncLauncher.Services
{
    public static class LoaderInfoService
    {
        public const string Fabric = "fabric";
        public const string Forge = "forge";
        public const string NeoForge = "neoforge";

        public static bool IsSupportedType(string? loaderType)
        {
            return loaderType != null &&
                (loaderType.Equals(Fabric, StringComparison.OrdinalIgnoreCase) ||
                 loaderType.Equals(Forge, StringComparison.OrdinalIgnoreCase) ||
                 loaderType.Equals(NeoForge, StringComparison.OrdinalIgnoreCase));
        }

        public static (string Type, string Version) Parse(string loader)
        {
            int separatorIndex = loader.IndexOf('-');
            if (separatorIndex <= 0 || separatorIndex == loader.Length - 1)
                throw new InvalidDataException($"ローダー情報の形式が正しくありません: {loader}");

            string type = loader[..separatorIndex];
            string version = loader[(separatorIndex + 1)..];
            if (!IsSupportedType(type))
                throw new InvalidDataException($"未対応のローダーです: {type}");

            return (type.ToLowerInvariant(), version);
        }

        public static string GetLauncherVersionId(string loader, string minecraftVersion)
        {
            if (string.IsNullOrWhiteSpace(loader)) return loader;

            int separatorIndex = loader.IndexOf('-');
            if (separatorIndex <= 0 || separatorIndex == loader.Length - 1) return loader;

            string type = loader[..separatorIndex];
            string loaderVersion = loader[(separatorIndex + 1)..];
            if (type.Equals(Fabric, StringComparison.OrdinalIgnoreCase))
                return $"fabric-loader-{loaderVersion}-{minecraftVersion}";
            if (type.Equals(Forge, StringComparison.OrdinalIgnoreCase))
                return $"{minecraftVersion}-forge-{loaderVersion}";
            if (type.Equals(NeoForge, StringComparison.OrdinalIgnoreCase))
            {
                return IsLegacyNeoForge(minecraftVersion)
                    ? $"{minecraftVersion}-forge-{loaderVersion}"
                    : $"neoforge-{loaderVersion}";
            }

            return loader;
        }

        public static bool IsLegacyNeoForge(string minecraftVersion)
        {
            return minecraftVersion.Equals("1.20.1", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsNeoForgeMinecraftVersionSupported(string minecraftVersion)
        {
            if (IsLegacyNeoForge(minecraftVersion)) return true;
            return Version.TryParse(minecraftVersion, out Version? parsed) &&
                (parsed >= new Version(1, 20, 2) || parsed.Major >= 26);
        }
    }
}
