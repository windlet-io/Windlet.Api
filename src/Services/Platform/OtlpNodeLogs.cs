using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;

namespace Windlet.Services.Platform;

/// <summary>
/// A node's own lines to the log collector, in the shape every host's shipped copy takes: the service is the node binary, the
/// platform routes them to this platform's stream, and the account and the node's name, which only together name one node,
/// are the id one filter follows them by. Never the content
/// in this host's own log: names and counts only.
/// </summary>
public sealed class OtlpNodeLogs(HttpClient http, string endpoint, ILogger<OtlpNodeLogs> logger) : INodeLogs
{
    public const string ServiceName = "windlet-node";

    public async Task<bool> TryKeepAsync(string accountAndNode, IReadOnlyList<NodeLogLine> lines)
    {
        try
        {
            using var content = new StringContent(Body(accountAndNode, lines).ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"{endpoint.TrimEnd('/')}/v1/logs", content);
            if (response.IsSuccessStatusCode) return true;
            logger.LogError("The log collector refused {Count} line(s) of a node: {Status}", lines.Count, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogError(ex, "The log collector did not take {Count} line(s) of a node", lines.Count);
            return false;
        }
    }

    public static JsonObject Body(string accountAndNode, IReadOnlyList<NodeLogLine> lines)
    {
        var scopes = new JsonArray();
        foreach (var target in lines.GroupBy(l => l.Target ?? ServiceName, StringComparer.Ordinal))
        {
            var records = new JsonArray();
            foreach (var line in target)
                records.Add(new JsonObject
                {
                    ["timeUnixNano"] = ((new DateTimeOffset(line.At).ToUnixTimeMilliseconds()) * 1_000_000).ToString(CultureInfo.InvariantCulture),
                    ["severityNumber"] = SeverityNumber(line.Level),
                    ["severityText"] = line.Level,
                    ["body"] = Text(line.Message),
                    ["attributes"] = new JsonArray(Attribute("windlet.correlationId", accountAndNode))
                });
            scopes.Add(new JsonObject { ["scope"] = new JsonObject { ["name"] = target.Key }, ["logRecords"] = records });
        }
        return new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = new JsonArray(Attribute("service.name", ServiceName), Attribute("service.namespace", "windlet")) },
                ["scopeLogs"] = scopes
            })
        };
    }

    private static int SeverityNumber(string level) => level switch { "Error" => 17, "Warning" => 13, _ => 9 };

    private static JsonObject Text(string value) => new() { ["stringValue"] = value };

    private static JsonObject Attribute(string key, string value) => new() { ["key"] = key, ["value"] = Text(value) };
}

/// <summary>A host with no log collector (the testbed): a node's lines are taken and not kept, as a host's own are not shipped.</summary>
public sealed class NoNodeLogs : INodeLogs
{
    public Task<bool> TryKeepAsync(string accountAndNode, IReadOnlyList<NodeLogLine> lines) => Task.FromResult(true);
}
