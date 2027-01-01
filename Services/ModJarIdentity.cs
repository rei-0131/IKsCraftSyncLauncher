using System;
using System.IO;
using System.Linq;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// mods フォルダの jar ファイル名から Mod の識別子(stem)を取り出す共通処理。
    /// 配布ファイル名は "sodium-fabric-0.5.13+mc1.20.1.jar" や "sodium-fabric-mc1.20.1-0.5.3.jar"
    /// のようにローダー名・Minecraft版本が混在するため、先頭から版本風の語を見つけて stem を切り出す。
    /// 「同一modの別版本」を判定する唯一の所有者として、導入時の旧ファイル入替に使う。
    /// </summary>
    public static class ModJarIdentity
    {
        private static readonly string[] LoaderTokens =
            {
                "fabric", "forge", "neoforge", "quilt", "vanilla", "client", "server", "legacy"
            };

        /// <summary>版本表記の直前までを Mod 識別子として返す("sodium-fabric-0.5.13+mc1.20.1.jar" → "sodium-fabric")。</summary>
        public static string GetStem(string fileName)
        {
            string[] tokens = Tokenize(fileName);
            int cut = Array.FindIndex(tokens, IsVersionToken);
            if (cut < 0) cut = tokens.Length;
            return string.Join("-", tokens[..cut]).Trim('-');
        }

        /// <summary>この jar が指定 Mod(slug)のものかどうか。別 Mod 名を誤って入替対象にしないため、stem が Mod 名そのものか Mod 名+ローダー語のときだけ true。</summary>
        public static bool BelongsToMod(string fileName, string modName)
        {
            string stem = GetStem(fileName);
            string wanted = NormalizeModName(modName);
            if (stem.Length == 0 || wanted.Length == 0) return false;
            if (stem.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
            return LoaderTokens.Any(token =>
                stem.Equals($"{wanted}-{token}", StringComparison.OrdinalIgnoreCase));
        }

        public static string NormalizeModName(string modName) =>
            (modName ?? string.Empty).Trim().Replace(' ', '-').Replace('_', '-');

        private static string[] Tokenize(string fileName)
        {
            string name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            return name.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool IsVersionToken(string token)
        {
            if (token.Length == 0) return false;
            if (char.IsAsciiDigit(token[0])) return true;
            // "mc1.20.1" のような Minecraft 版本プレフィックスも版本語として扱う。
            return token.Length > 2 &&
                token.StartsWith("mc", StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiDigit(token[2]);
        }
    }
}
