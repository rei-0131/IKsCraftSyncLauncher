using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace IKsCraftSyncLauncher.Services;

internal static class BuildDownload
{
    // Only replay GETs. Each streaming consumer must recreate its temporary file on every attempt.
    internal static async Task<T> GetAsync<T>(HttpClient http, string url, CancellationToken token,
        Func<HttpResponseMessage,CancellationToken,Task<T>> read, bool allowNotFound = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            TimeSpan delay = TimeSpan.FromMilliseconds(500 << attempt);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                using var response = await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                int status = (int)response.StatusCode;
                if (status is 408 or 429 or 500 or 502 or 503 or 504)
                {
                    var retry = response.Headers.RetryAfter;
                    var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                    if (attempt >= 2 || wait > TimeSpan.FromSeconds(15)) response.EnsureSuccessStatusCode();
                    if (wait > delay) delay = wait.Value;
                }
                else
                {
                    if (!allowNotFound || status != 404) response.EnsureSuccessStatusCode();
                    return await read(response,timeout.Token);
                }
            }
            catch (Exception e) when (attempt < 2 && !token.IsCancellationRequested &&
                e is HttpRequestException { StatusCode: null } or HttpIOException or EndOfStreamException or OperationCanceledException) { }
            catch (OperationCanceledException e) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("配布元への接続またはダウンロードがタイムアウトしました。",e);
            }
            await Task.Delay(delay,token);
        }
    }

    internal static Task<JsonDocument> JsonAsync(HttpClient http, string url, CancellationToken token) =>
        GetAsync(http,url,token,async (response,t)=>JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(t)));
}
