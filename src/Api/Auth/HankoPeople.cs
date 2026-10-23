using System.Net.Http.Headers;
using System.Text.Json;
using Contracts.Model;

namespace Api.Auth;

/// <summary>The email Hanko verified for the person a session belongs to.</summary>
public interface IHankoPeople
{
    /// <summary>The person's primary email (the first one when none is primary). Read=false: Hanko could not answer.</summary>
    Task<(bool Read, string? Email)> PrimaryEmailAsync(string sessionToken, CancellationToken ct);
}

/// <summary>
/// Hanko's <c>/me</c> with the person's own session, as the site's server reads it (2026-10-14, Synion.Docs#94): an account's email
/// is what invitations to a shared workspace are matched on, so it is the email Hanko verified, never one a caller typed.
/// </summary>
public sealed class HankoPeople(JwtSettings jwt, IHttpClientFactory http, ILogger<HankoPeople> logger) : IHankoPeople
{
    public const string ClientName = "hanko-people";

    public async Task<(bool Read, string? Email)> PrimaryEmailAsync(string sessionToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{jwt.Issuer.TrimEnd('/')}/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
            using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return (false, null);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("emails", out var emails) || emails.ValueKind != JsonValueKind.Array) return (true, null);
            var all = emails.EnumerateArray().ToList();
            var chosen = all.FirstOrDefault(e => e.TryGetProperty("is_primary", out var p) && p.ValueKind == JsonValueKind.True);
            if (chosen.ValueKind == JsonValueKind.Undefined && all.Count > 0) chosen = all[0];
            return (true, chosen.ValueKind == JsonValueKind.Object && chosen.TryGetProperty("address", out var a) ? a.GetString() : null);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Hanko /me could not be read: {Error}", ex.GetBaseException().Message);
            return (false, null);
        }
    }
}
