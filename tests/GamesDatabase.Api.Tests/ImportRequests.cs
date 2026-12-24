using System.Net.Http.Json;
using System.Text.Json;

namespace GamesDatabase.Api.Tests;

internal static class ImportRequests
{
    /// <summary>A full import as the web does it: summary first, then the same file with its confirmation.</summary>
    public static async Task<HttpResponseMessage> PostImportAsync(this HttpClient client, string route, MultipartFormDataContent form)
    {
        if (!route.EndsWith("/full", StringComparison.Ordinal)) return await client.PostAsync(route, form);
        var preview = await client.PostAsync(route + "/preview", form);
        if (!preview.IsSuccessStatusCode) return preview;
        var summary = await preview.Content.ReadFromJsonAsync<JsonElement>();
        return await client.ConfirmImportAsync(route, form, summary.GetProperty("confirmation").GetString()!);
    }

    public static async Task<HttpResponseMessage> ConfirmImportAsync(this HttpClient client, string route, MultipartFormDataContent form, string confirmation)
    {
        // A sent content has its length fixed, so the confirmed request is a new one around the same parts.
        var confirmed = new MultipartFormDataContent();
        foreach (var part in form) confirmed.Add(part);
        confirmed.Add(new StringContent(confirmation), "confirmation");
        var applied = await client.PostAsync(route, confirmed);
        if (!applied.IsSuccessStatusCode) return applied;
        // Callers read the import counts, which the guarded response nests under "result".
        var body = await applied.Content.ReadFromJsonAsync<JsonElement>();
        return new HttpResponseMessage(applied.StatusCode) { Content = JsonContent.Create(body.GetProperty("result")) };
    }
}
