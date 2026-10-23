using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Contracts.Model;

namespace Services.Assistant;

/// <summary>The credential the person called with, forwarded unchanged: their Hanko session (Bearer) or their account's key.</summary>
/// <param name="Person">Whose it is: the person's own account id, as the Api host authenticated the credential (Synion.Docs#103) —
/// their own route, where what is theirs alone is sent from a shared workspace's page. Never sent anywhere.</param>
public sealed record AssistantCredential(string? Bearer, string? ApiKey, string? Person = null);

/// <summary>What one BEST call answered: the HTTP status and the body as the BaaS wrote it.</summary>
public sealed record BestAnswer(int Status, string Body)
{
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// The BaaS's BEST surface as the studio assistant calls it: exactly the calls a local assistant makes, with the person's own
/// credential, so the allow-list, the scopes, the payload-tenant check and the rate limit all apply to it unchanged.
/// </summary>
public interface IBestSurface
{
    Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct);
    Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct);
}

public sealed class BestSurface(IHttpClientFactory http, AppSettings settings) : IBestSurface
{
    public const string ClientName = "best";

    public Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Url(tenantId, path)), credential, ct);

    public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, Url(tenantId, "commands"))
        {
            Content = new StringContent(cloudEvent.ToJsonString(), Encoding.UTF8, "application/json")
        }, credential, ct);

    private string Url(string tenantId, string path) =>
        $"{settings.Assistant.BestBaseUrl.TrimEnd('/')}/tenants/{Uri.EscapeDataString(tenantId)}/{path}";

    private async Task<BestAnswer> SendAsync(HttpRequestMessage request, AssistantCredential credential, CancellationToken ct)
    {
        using (request)
        {
            if (!string.IsNullOrWhiteSpace(credential.Bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Bearer);
            else if (!string.IsNullOrWhiteSpace(credential.ApiKey)) request.Headers.Add("X-Api-Key", credential.ApiKey);
            try
            {
                using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
                return new BestAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return new BestAnswer(503, "Sudio's agent surface could not be reached just now; try again in a moment.");
            }
        }
    }
}
