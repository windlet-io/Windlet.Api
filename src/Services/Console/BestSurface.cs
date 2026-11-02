using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model;

namespace Windlet.Services.Console;

/// <summary>
/// The BEST surface as the Console calls it: exactly the calls a person's own assistant makes, with the person's own session, so
/// the allow-list, the scopes, the payload-tenant check and the rate limit all apply to it unchanged.
/// </summary>
public interface IBestSurface
{
    Task<BestAnswer> GetAsync(string tenantId, string path, string session, CancellationToken ct);
    Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, string session, CancellationToken ct);
}

public sealed class BestSurface(HttpClient http, AppSettings settings) : IBestSurface
{
    public Task<BestAnswer> GetAsync(string tenantId, string path, string session, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Url(tenantId, path)), session, ct);

    public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, string session, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, Url(tenantId, "commands"))
        {
            Content = new StringContent(cloudEvent.ToJsonString(), Encoding.UTF8, "application/json")
        }, session, ct);

    private string Url(string tenantId, string path) =>
        $"{settings.Console.BestBaseUrl.TrimEnd('/')}/tenants/{Uri.EscapeDataString(tenantId)}/{path}";

    private async Task<BestAnswer> SendAsync(HttpRequestMessage request, string session, CancellationToken ct)
    {
        using (request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            try
            {
                using var response = await http.SendAsync(request, ct);
                return new BestAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return new BestAnswer(503, "Windlet could not be reached just now; try again in a moment.");
            }
        }
    }
}
