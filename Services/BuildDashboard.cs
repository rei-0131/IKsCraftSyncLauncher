using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

public static class BuildDashboard
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(12) };

    public static async Task RegisterAsync(BuildRecipe recipe, string url, CancellationToken token, HttpClient? client = null)
    {
        if (!Uri.TryCreate(url,UriKind.Absolute,out var endpoint) || !endpoint.IsLoopback ||
            endpoint.Scheme != "http" || endpoint.UserInfo != "")
            throw new InvalidOperationException("同じPCのダッシュボードURLを指定してください。");
        client ??= Http;
        var response = await client.GetFromJsonAsync<JsonElement>(new Uri(endpoint,"/api/config"),token);
        var profiles = response.Field("tree").Items().FirstOrDefault(e => e.Text("label") == "servers").Field("children");
        if (profiles.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("ダッシュボードのサーバー設定を取得できません。");
        var existing = profiles.Items().Select(p => p.Field("children").Items().ToDictionary(e => e.Text("label"),e=>e.Text("value"))).ToArray();
        string id = recipe.ProfileId.Length > 0 ? recipe.ProfileId : "craftsync-" + recipe.Id;
        int index = Array.FindIndex(existing, item => item.GetValueOrDefault("id") == id);
        if (index < 0 && recipe.Existing != "")
            index = Array.FindIndex(existing,item => string.Equals(item.GetValueOrDefault("directory")?.TrimEnd('\\'),
                recipe.Existing.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase));
        if (index >= 0) id = existing[index]["id"];
        var profile = new Dictionary<string,object> { ["id"] = id, ["name"] = recipe.Name,
            ["directory"] = recipe.Server, ["minecraft_port"] = recipe.Port, ["start_command"] = "run.bat" };
        object request;
        if (index == -1) request = new { add_profile = profile };
        else
        {
            var changes = profile.Where(kv => kv.Key != "id" && existing[index].GetValueOrDefault(kv.Key) != kv.Value.ToString())
                .Select(kv => new { path = new object[] {"servers",index,kv.Key}, value = kv.Value }).ToArray();
            if (changes.Length == 0) { recipe.ProfileId = id; return; }
            request = new { changes };
        }
        using var result = await client.PostAsJsonAsync(new Uri(endpoint,"/api/config/changes"),request,token);
        if (!result.IsSuccessStatusCode)
            throw new InvalidOperationException($"ダッシュボード登録失敗（{result.StatusCode}）。ローカルの設定編集権限を確認してください。");
        string error = (await result.Content.ReadFromJsonAsync<JsonElement>(token)).Text("config_error");
        if (error != "") throw new InvalidOperationException(error);
        recipe.ProfileId = id;
    }
}
