using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

public sealed class OrderTokenCommands(IMarketStore market, IDataReader reader, CommandAnswers answers, AppSettings settings, TimeProvider clock) : IMessageSender
{
    public const string Schema = "issue-order-token";

    public const string NothingHere = "Order: no order of this account that has not ended has that id. get-orders lists the account's orders.";

    public const string NoPort = "Order: this order asked for no Port, so it has no address a token could reach. An order placed with run-job's Port has one.";

    public static bool Takes(string? schema) => string.Equals(schema, Schema, StringComparison.OrdinalIgnoreCase);

    public async Task SendAsync(CloudEventRequest request)
    {
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        if (string.IsNullOrWhiteSpace(settings.BestAuth.TokenSigningSecret)) throw new PlatformUnavailableException("This host issues no order token.");
        var tenant = Text(data, "TenantId") ?? throw new InvalidPayloadException("TenantId: the account the order is for.", new { field = "TenantId" });
        var id = Text(data, "Order") ?? throw new InvalidPayloadException("Order: the order whose port the token reaches.", new { field = "Order" });
        var (read, order) = await market.TryGetOrderAsync(id);
        if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
        if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal) || !order.IsLive)
            throw new CommandRefusedException("NOT_FOUND", NothingHere, new { field = "Order" }, 404);
        if (order.Port is null) throw new CommandRefusedException("NO_PORT", NoPort, new { field = "Order" }, 409);
        var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        var expires = clock.GetUtcNow().AddSeconds(PlatformSettings.Value(set, PlatformSettings.JobsOrderTokenSeconds));
        answers.PutPlain(request.Id, new JsonObject
        {
            ["token"] = OrderTokens.Issue(order.AccountId, order.Id, expires, settings.BestAuth.TokenSigningSecret),
            ["expires_at"] = DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()).ToString("yyyy-MM-ddTHH:mm:ssZ")
        });
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
