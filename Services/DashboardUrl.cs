namespace IKsCraftSyncLauncher.Services;

// Windows と Android の両方で使うダッシュボードの接続規則。
public static class DashboardUrl
{
    public const int DefaultPort = 9080;

    public static string? Resolve(string value, bool automatic = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Port == 0) return null;

        // Uri.IsDefaultPort では明示された :80 / :443 と省略を区別できない。
        string authority = value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/', '?', '#')[0];
        bool hasPort = authority.LastIndexOf(':') > authority.LastIndexOf(']');
        var builder = new UriBuilder(uri);
        if (automatic || !hasPort) builder.Port = DefaultPort;
        return automatic ? builder.Uri.GetLeftPart(UriPartial.Authority) : builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    public static string MigrateSavedUrl(string value)
    {
        string? url = Resolve(value);
        if (url == null || new Uri(url).Port != 8080) return value;
        return new UriBuilder(url) { Port = DefaultPort }.Uri.AbsoluteUri.TrimEnd('/');
    }
}
