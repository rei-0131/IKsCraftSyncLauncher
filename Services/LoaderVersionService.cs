using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace IKsCraftSyncLauncher.Services
{
    public class LoaderVersionService
    {
        private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

        public async Task<List<string>> GetLoaderVersionsAsync(string mcVersion, string loaderType, CancellationToken cancellationToken = default)
        {
            var versions = new List<string>();

            try
            {
                if (loaderType.Equals("Fabric", StringComparison.OrdinalIgnoreCase))
                {
                    string url = "https://meta.fabricmc.net/v2/versions/loader";
                    using var doc = JsonDocument.Parse(await HttpClient.GetStringAsync(url, cancellationToken));

                    foreach (var element in doc.RootElement.EnumerateArray())
                    {
                        if (element.TryGetProperty("version", out var verProp))
                        {
                            string? ver = verProp.GetString();
                            if (!string.IsNullOrEmpty(ver)) versions.Add(ver);
                        }
                    }
                }
                else if (loaderType.Equals("Forge", StringComparison.OrdinalIgnoreCase))
                {
                    string url = "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml";
                    var xmlDoc = new XmlDocument();
                    xmlDoc.LoadXml(await HttpClient.GetStringAsync(url, cancellationToken));

                    var nodeList = xmlDoc.SelectNodes("//versioning/versions/version");
                    if (nodeList != null)
                    {
                        string prefix = $"{mcVersion}-";
                        foreach (XmlNode node in nodeList)
                        {
                            string text = node.InnerText;
                            if (text.StartsWith(prefix)) versions.Add(text.Substring(prefix.Length));
                        }
                    }
                }
                else if (loaderType.Equals("NeoForge", StringComparison.OrdinalIgnoreCase))
                {
                    if (!LoaderInfoService.IsNeoForgeMinecraftVersionSupported(mcVersion))
                        return versions;

                    bool isLegacy = LoaderInfoService.IsLegacyNeoForge(mcVersion);
                    string url = isLegacy
                        ? "https://maven.neoforged.net/releases/net/neoforged/forge/maven-metadata.xml"
                        : "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";
                    var xmlDoc = new XmlDocument();
                    xmlDoc.LoadXml(await HttpClient.GetStringAsync(url, cancellationToken));

                    var nodeList = xmlDoc.SelectNodes("//versioning/versions/version");
                    if (nodeList != null)
                    {
                        string prefix = isLegacy
                            ? $"{mcVersion}-"
                            : GetNeoForgeVersionPrefix(mcVersion);
                        foreach (XmlNode node in nodeList)
                        {
                            string text = node.InnerText;
                            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            {
                                versions.Add(isLegacy ? text[prefix.Length..] : text);
                            }
                        }
                    }
                }

                versions.Sort(CompareLoaderVersionsDescending);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ローダー取得失敗: {ex.Message}");
                if (loaderType.Equals("Fabric", StringComparison.OrdinalIgnoreCase))
                    versions.AddRange(new[] { "0.15.11", "0.14.22" });
                else if (loaderType.Equals("Forge", StringComparison.OrdinalIgnoreCase))
                    versions.AddRange(new[] { "47.2.0", "47.1.0" });
            }
            return versions;
        }

        public static string GetNeoForgeVersionPrefix(string minecraftVersion)
        {
            string[] parts = minecraftVersion.Split('.');
            if (parts.Length < 2 || !parts.All(part => int.TryParse(part, out _)))
                throw new ArgumentException($"Minecraftバージョンの形式が正しくありません: {minecraftVersion}", nameof(minecraftVersion));

            if (parts[0] == "1")
            {
                string patch = parts.Length >= 3 ? parts[2] : "0";
                return $"{parts[1]}.{patch}.";
            }

            string calendarPatch = parts.Length >= 3 ? parts[2] : "0";
            return $"{parts[0]}.{parts[1]}.{calendarPatch}.";
        }

        public static int CompareLoaderVersionsDescending(string? a, string? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return 1;
            if (b == null) return -1;

            string[] aParts = a.Split('.', '-');
            string[] bParts = b.Split('.', '-');
            int maxLength = Math.Max(aParts.Length, bParts.Length);
            for (int i = 0; i < maxLength; i++)
            {
                if (i >= aParts.Length) return IsPreReleasePart(bParts[i]) ? -1 : 1;
                if (i >= bParts.Length) return IsPreReleasePart(aParts[i]) ? 1 : -1;

                bool aIsNumber = int.TryParse(aParts[i], out int aNumber);
                bool bIsNumber = int.TryParse(bParts[i], out int bNumber);
                int comparison;
                if (aIsNumber && bIsNumber)
                    comparison = bNumber.CompareTo(aNumber);
                else if (aIsNumber != bIsNumber)
                    comparison = aIsNumber ? -1 : 1;
                else
                    comparison = string.Compare(bParts[i], aParts[i], StringComparison.OrdinalIgnoreCase);

                if (comparison != 0) return comparison;
            }

            return string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPreReleasePart(string value)
        {
            return !int.TryParse(value, out _);
        }
    }
}
