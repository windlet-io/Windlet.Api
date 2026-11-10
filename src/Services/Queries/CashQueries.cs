using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// An account's cash on its own lane, a person's and a workspace's alike (behavioralstate/spec#203): what it holds and every fact that
/// changed it, granted, bought or drawn by an order that ended, in whole millionths of the menu's currency, never a double. Holds are a later slice, so what is
/// available is the balance, and nothing says how fast it goes or when it runs out until something does. An administrator reads any account's
/// on the admin lane with who sent each fact, which an account never reads (get-account-cash).
/// </summary>
public static class CashQueries
{
    private const int DefaultPage = 100;
    private const int MaxPage = 1000;

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, IMarketStore market, Menu menu, AppSettings settings)
    {
        RegisterUndrawnRuns(endpoint, market);
        RegisterOwnCash(endpoint, reader, menu, settings);
        endpoint.Register(new QueryRegistration(
            Schema: "get-account-cash",
            Version: "1.0",
            Description: "One account's cash, read by an administrator (spec#203): what get-cash answers it, and its facts as get-cash-history lists them, each grant with the administrator who gave it (granted_by; granted_by_self: you), which the account never reads. A closed account's is read too, since its cash can still be refunded. Parameters: account= the account's id, as the admin feed's facts and get-fleet name it; from, to, after and limit page the facts as get-cash-history's do, and the balance is the whole account's on every page.",
            ParametersSchema: $$"""
                {
                  "description": "One account's cash and its facts, newest first.",
                  "parameters": {
                    "type": "object",
                    "required": ["account"],
                    "properties": {
                      "account": { "type": "string", "description": "The account's id, as the admin feed's facts and get-fleet name it" },
                      "from": { "type": "string", "maxLength": 64, "description": "The earliest fact, RFC 3339; since the first when not said" },
                      "to": { "type": "string", "maxLength": 64, "description": "The latest fact, RFC 3339; up to now when not said" },
                      "after": { "type": "string", "maxLength": 128, "description": "The next of the page before: the facts older than it" },
                      "limit": { "type": "integer", "minimum": 1, "maximum": {{MaxPage}}, "description": "How many facts at most; {{DefaultPage}} when not said" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["account", "currency", "balance", "available", "changed_at", "entries", "next"],
                    "properties": {
                      "account": { "type": "string" },
                      "currency": { "type": "string", "description": "The menu's currency" },
                      "balance": { "type": "integer", "description": "What the account holds, in whole millionths of the currency" },
                      "available": { "type": "integer", "description": "What it can spend, in whole millionths of the currency" },
                      "changed_at": { "type": ["string", "null"], "format": "date-time", "description": "When a fact last changed it; null for an account that never held any" },
                      "entries": { "type": "array", "items": { "type": "object",
                        "required": ["type", "ref", "amount", "balance", "at", "granted_by", "granted_by_self"],
                        "properties": {
                          "type": { "type": "string", "enum": ["{{CashFactTypes.Granted}}", "{{CashFactTypes.Bought}}", "{{CashFactTypes.TakenBack}}", "{{CashFactTypes.Restored}}", "{{CashFactTypes.Drawn}}"] },
                          "ref": { "type": "string", "description": "What it is for: a grant's id, a payment's, or a reversal's, the same on what restored it" },
                          "payment_ref": { "type": ["string", "null"], "description": "The payment it belongs to; null for a grant, and for a restoration, whose ref names the reversal" },
                          "bought_by": { "type": ["string", "null"], "description": "Who started a purchase; null for any other fact" },
                          "granted_by": { "type": ["string", "null"], "description": "The administrator who gave a grant; null for any other fact" },
                          "granted_by_self": { "type": "boolean", "description": "Whether that administrator is you" },
                          "amount": { "type": "integer", "description": "What it changed the balance by, below zero when it took cash" },
                          "balance": { "type": "integer", "description": "What it left the balance at" },
                          "reason": { "type": ["string", "null"] },
                          "at": { "type": "string", "format": "date-time" } } } },
                      "next": { "type": ["string", "null"], "description": "Send it as after for the older facts; null when there are none" }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var account = QueryParameters.Get(p, "account");
                if (account is null) return QueryResult.Error("INVALID_PARAMETER", "account is required: the account's id, as the admin feed's facts and get-fleet name it.");
                if (string.Equals(account.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return QueryResult.Error("INVALID_PARAMETER", "account: the fleet's account holds no cash: it orders nothing.");
                var (exists, holder) = await reader.TryGetAccountAsync(account);
                if (!exists) return QueryResult.Unavailable("UNAVAILABLE", "The account could not be read; try again in a moment.");
                if (holder is null) return QueryResult.Error("INVALID_PARAMETER", "account: no account has this id; the admin feed's facts and get-fleet name the accounts.");
                var (read, cash) = await reader.TryGetCashAsync(account);
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The account's cash could not be read; try again in a moment.");
                var (refused, page, next) = await HistoryAsync(reader, account, p);
                if (refused is not null) return refused;
                var caller = QueryParameters.Get(p, QueryEndpoint.AdminParameter);
                var balance = cash?.Balance ?? 0;
                return QueryResult.Ok(new
                {
                    account,
                    currency = menu.Currency,
                    balance,
                    available = balance,
                    changed_at = cash?.ChangedAt,
                    entries = page.Select(f =>
                    {
                        var granted = f.Type == CashFactTypes.Granted && f.SenderKind == CommandSender.Admin ? f.SenderId : null;
                        return new
                        {
                            type = f.Type, @ref = f.Ref, payment_ref = PaymentRef(f), bought_by = f.BoughtBy,
                            granted_by = granted, granted_by_self = granted is not null && caller is not null && string.Equals(granted, caller, StringComparison.Ordinal),
                            amount = f.Amount, balance = f.Balance, reason = f.Reason, at = f.At
                        };
                    }),
                    next
                });
            },
            Scope: QueryLanes.Admin));
    }

    /// <summary>A page of an account's cash facts, as from, to, after and limit narrow it, and the next to send for the older ones; or what refuses it.</summary>
    private static async Task<(QueryResult? Refused, IReadOnlyList<CashFact> Page, string? Next)> HistoryAsync(IDataReader reader, string tenant, IReadOnlyDictionary<string, string?> p)
    {
        if (!QueryParameters.TryGetTime(p, "from", out var from)) return (QueryResult.Error("INVALID_PARAMETER", "from: an RFC 3339 instant, such as 2026-11-01T10:00:00Z."), [], null);
        if (!QueryParameters.TryGetTime(p, "to", out var to)) return (QueryResult.Error("INVALID_PARAMETER", "to: an RFC 3339 instant, such as 2026-11-01T10:00:00Z."), [], null);
        var limit = QueryParameters.GetInt(p, "limit", DefaultPage);
        // One past the page says whether there is more.
        var (read, facts) = await reader.TryGetCashHistoryAsync(tenant, from, to, QueryParameters.Get(p, "after"), limit + 1);
        if (!read) return (QueryResult.Unavailable("UNAVAILABLE", "The account's cash could not be read; try again in a moment."), [], null);
        var page = facts.Take(limit).ToList();
        return (null, page, facts.Count > limit ? page[^1].Key : null);
    }

    /// <summary>What funding-pm aligns on: the most one read lists, and when it lists that many there may be more behind them.</summary>
    public const int UndrawnPage = 200;

    /// <summary>What a person reads of an account's cash. A host without a payment provider charges nothing, so it offers neither.</summary>
    private static void RegisterOwnCash(QueryEndpoint endpoint, IDataReader reader, Menu menu, AppSettings settings)
    {
        if (!settings.Payments.Enabled) return;

        endpoint.Register(new QueryRegistration(
            Schema: "get-cash",
            Version: "1.0",
            Description: "What cash the account has, on the route of a person or a workspace alike: its currency, its balance and what is available, in whole millionths of that currency (25000000 is 25.00), 0 for an account that never held any, and when a fact last changed it. A refund or a lost dispute can leave it below zero. Bought cash counts what it cost before tax. An order that ended draws what its metering billed (CashDrawn), which can leave it below zero too; no order holds cash or is refused for lack of it yet, so available is the balance. get-cash-history lists the facts behind it, and the event stream tells each as it happens.",
            ParametersSchema: """
                {
                  "description": "The account's cash. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["currency", "balance", "available", "changed_at"],
                    "properties": {
                      "currency": { "type": "string", "description": "The menu's currency" },
                      "balance": { "type": "integer", "description": "What the account holds, in whole millionths of the currency" },
                      "available": { "type": "integer", "description": "What it can spend, in whole millionths of the currency" },
                      "changed_at": { "type": ["string", "null"], "format": "date-time", "description": "When a fact last changed it; null for an account that never held any" }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, cash) = await reader.TryGetCashAsync(tenant);
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The account's cash could not be read; try again in a moment.");
                var balance = cash?.Balance ?? 0;
                return QueryResult.Ok(new { currency = menu.Currency, balance, available = balance, changed_at = cash?.ChangedAt });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-cash-history",
            Version: "1.0",
            Description: "Every fact that changed the account's cash, newest first, what its balance on get-cash adds up from: each with its type (CashGranted, CashBought, CashTakenBack for a refund or a dispute, CashRestored for a dispute won or a refund that failed, CashDrawn for an order that ended, its ref the order), what it is for (ref: a grant's id, a payment's, a reversal's, an order's), its amount, below zero when it took cash, the balance it left, why, and when, in whole millionths of the currency, with the payment it belongs to and who started a purchase. Who sent it is not told here. from and to narrow it by time, both included; when next is not null there is more: send it as after.",
            ParametersSchema: $$"""
                {
                  "description": "The account's cash facts, newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "from": { "type": "string", "maxLength": 64, "description": "The earliest fact, RFC 3339; since the first when not said" },
                      "to": { "type": "string", "maxLength": 64, "description": "The latest fact, RFC 3339; up to now when not said" },
                      "after": { "type": "string", "maxLength": 128, "description": "The next of the page before: the facts older than it" },
                      "limit": { "type": "integer", "minimum": 1, "maximum": {{MaxPage}}, "description": "How many at most; {{DefaultPage}} when not said" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["currency", "entries", "next"],
                    "properties": {
                      "currency": { "type": "string" },
                      "entries": { "type": "array", "items": { "type": "object",
                        "required": ["type", "ref", "amount", "balance", "at"],
                        "properties": {
                          "type": { "type": "string", "enum": ["{{CashFactTypes.Granted}}", "{{CashFactTypes.Bought}}", "{{CashFactTypes.TakenBack}}", "{{CashFactTypes.Restored}}", "{{CashFactTypes.Drawn}}"] },
                          "ref": { "type": "string", "description": "What it is for: a grant's id, a payment's, or a reversal's, the same on what restored it" },
                          "payment_ref": { "type": ["string", "null"], "description": "The payment it belongs to: start-top-up's payment_ref; null for a grant, and for a restoration, whose ref names the reversal" },
                          "bought_by": { "type": ["string", "null"], "description": "Who started a purchase; null for any other fact" },
                          "amount": { "type": "integer", "description": "What it changed the balance by, below zero when it took cash" },
                          "balance": { "type": "integer", "description": "What it left the balance at" },
                          "reason": { "type": ["string", "null"] },
                          "at": { "type": "string", "format": "date-time" } } } },
                      "next": { "type": ["string", "null"], "description": "Send it as after for the older facts; null when there are none" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var (refused, page, next) = await HistoryAsync(reader, tenant, p);
                if (refused is not null) return refused;
                return QueryResult.Ok(new { currency = menu.Currency, entries = page.Select(Entry), next });
            }));
    }

    private static void RegisterUndrawnRuns(QueryEndpoint endpoint, IMarketStore market) =>
        endpoint.Register(new QueryRegistration(
            Schema: "list-undrawn-runs",
            Version: "1.0",
            Description: "Every account's orders that ended billed more than nothing and whose cash is not drawn yet, newest end first: the funding process manager sends draw-cash for each, its Ref the order. An order its node ended after its start was billed nothing and is never listed. Platform only.",
            ParametersSchema: """
                {
                  "description": "Runs not yet drawn, across accounts.",
                  "parameters": { "type": "object", "properties": { "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 200 } }, "additionalProperties": false },
                  "response": { "type": "object", "required": ["runs"], "properties": { "runs": { "type": "array", "items": { "type": "object", "properties": {
                    "order": { "type": "string" }, "account": { "type": "string" }, "amount": { "type": "integer", "description": "Whole millionths of currency: what the metering billed" },
                    "currency": { "type": "string" }, "ended_at": { "type": ["string", "null"], "format": "date-time" } } } } } }
                }
                """,
            Execute: async (_, p) =>
            {
                var (read, runs) = await market.TryGetUndrawnRunsAsync(Math.Clamp(QueryParameters.GetInt(p, "limit", UndrawnPage), 1, 500));
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The runs could not be read; try again.");
                return QueryResult.Ok(new { runs = runs.Select(o => new { order = o.Id, account = o.AccountId, amount = o.BilledMillionths, currency = o.Currency, ended_at = o.EndedAt }).ToArray() });
            },
            Scope: QueryLanes.Platform));

    private static string? PaymentRef(CashFact f) => f.Type == CashFactTypes.Bought ? f.Ref : f.PaymentRef;

    private static object Entry(CashFact f) =>
        new { type = f.Type, @ref = f.Ref, payment_ref = PaymentRef(f), bought_by = f.BoughtBy, amount = f.Amount, balance = f.Balance, reason = f.Reason, at = f.At };
}
