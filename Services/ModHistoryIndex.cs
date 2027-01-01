using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public sealed record ModUse(PackSnapshot Snapshot, PlayedFile File)
{
    public string Label => $"{Snapshot.Pack}   ·   {File.Version}";
    public string Detail => $"{Snapshot.EnvironmentLabel}   ·   {File.Side.Label()}   ·   {Snapshot.Imported.LocalDateTime:yyyy/MM/dd HH:mm}" +
        (string.IsNullOrEmpty(File.Compatibility) ? "" : "   ·   " + File.Compatibility);
}

public sealed record ModHistoryRow(string Id, PlayedMod Mod, List<ModUse> Uses, string Versions, string Change)
{
    public int PackCount { get; } = Uses.Select(u => u.Snapshot.Pack).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public string Category => Mod.Categories.Count > 0 ? string.Join(" / ", Mod.Categories) : ModCategories.Unknown;
    public string Title => (Mod.Favorite ? "★  " : "") + Mod.Name;
    public string SideLabel => string.Join(" / ", Uses.Select(u => u.File.Side.Label()).Distinct());
    public string CountLabel => $"{PackCount} パック";
    public string Rank { get; set; } = "";
}

public sealed class ModHistoryIndex
{
    private readonly List<ModHistoryRow> _all;
    public ModHistoryIndex(ModHistory history)
    {
        var grouped = history.History.AsEnumerable().Reverse()
            .SelectMany(s => s.Files.Select(f => new ModUse(s, f))).GroupBy(u => u.File.Id);
        _all = grouped.Select(g => new ModHistoryRow(g.Key, history.Mods[g.Key], g.ToList(), "", "")).ToList();
    }

    public List<ModHistoryRow> Query(PackSnapshot? selected = null, PackSnapshot? other = null,
        bool previous = false, string search = "", string? category = null, string? minecraft = null,
        string? loader = null, bool favorites = false, bool hideLibraries = false, bool rank = false, bool changesOnly = false,
        bool clientOnly = false)
    {
        var rows = new List<ModHistoryRow>();
        foreach (var entry in _all)
        {
            var mod = entry.Mod;
            if (favorites && !mod.Favorite || hideLibraries && mod.Categories.Contains(ModCategories.Library)) continue;
            if (category != null && !(category == ModCategories.Unknown && mod.Categories.Count == 0)
                && !mod.Categories.Contains(category)) continue;
            if (search.Length > 0 && !$"{entry.Id} {mod.Name} {mod.Authors} {entry.Category} {mod.Notes}"
                .Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            bool Matches(ModUse u) => (minecraft == null || u.Snapshot.Minecraft == minecraft) &&
                (loader == null || u.Snapshot.Loader == loader) && (!clientOnly || u.File.Side == ModSide.ClientOnly);
            var a = entry.Uses.Where(u => selected == null || ReferenceEquals(u.Snapshot, selected)).ToList();
            var b = entry.Uses.Where(u => ReferenceEquals(u.Snapshot, other)).ToList();
            if (!a.Any(Matches) && !b.Any(Matches)) continue;
            if (selected == null) a = a.Where(Matches).ToList();

            static string Versions(List<ModUse> uses) => string.Join(", ", uses.Select(u => u.File.Version).Distinct());
            string versions = Versions(a);
            string change = "";
            if (other != null)
            {
                string before = Versions(b);
                if (a.Count == 0) { change = previous ? "削除" : "B のみ"; versions = before; }
                else if (b.Count == 0) change = previous ? "追加" : "A のみ";
                else if (before != versions)
                {
                    change = previous ? "版変更" : "共通・別版";
                    versions = previous ? $"{before} → {versions}" : $"{versions} / {before}";
                }
                else if (!a.Select(u => u.File.Hash).Order().SequenceEqual(b.Select(u => u.File.Hash).Order()))
                    change = previous ? "JAR変更" : "共通・別JAR";
                else change = previous ? "変更なし" : "共通";
                if (changesOnly && change is "変更なし" or "共通") continue;
            }
            rows.Add(entry with { Versions = versions, Change = change });
        }

        if (!rank) return rows.OrderBy(r => r.Mod.Name, StringComparer.OrdinalIgnoreCase).ToList();
        rows = rows.OrderByDescending(r => r.PackCount).ThenBy(r => r.Mod.Name).ToList();
        for (int i = 0; i < rows.Count; i++)
            rows[i].Rank = i > 0 && rows[i - 1].PackCount == rows[i].PackCount ? rows[i - 1].Rank : $"#{i + 1}  ";
        return rows;
    }
}
