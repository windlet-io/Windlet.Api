using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.FakeNode;

/// <summary>
/// A fake node: what Windlet.Node will be, in the small. Started by scripts/fake-node.ps1 against a running API, it registers
/// a node on an account with the platform's credential (the person's act, done by the operator's script here), signs in
/// with the node's key, holds the account's event stream open filtered to itself, reports readings every few seconds (giving
/// each job <see cref="JobMemoryBytes"/> of host memory, as a node on a 64 GiB host does by default), and when an order is placed
/// on it pulls, starts and finishes the job by reporting the facts a real node would tell. With --order it also orders, as the
/// account, a large job (whose 64 GiB of host memory this node does not give, so it must fail unplaced once its wait is over)
/// and then a medium one (whose 32 GiB it gives) and waits for that to end, so one run proves the loop end to end.
///
/// Settings, by environment: WINDLET_URL (http://localhost:5180), WINDLET_PLATFORM_KEY (the dev key), WINDLET_ACCOUNT (the
/// account, opened in Windlet.Accounting: scripts/fake-node.ps1 makes an e2e- one and cleans it up), WINDLET_EMAIL (its
/// address), WINDLET_NODE (fake-node-1). The keys are never printed.
/// </summary>
public static class Program
{
    /// <summary>The schemas are PascalCase: no naming policy, and no nulls (a schema refuses them).</summary>
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The host memory this node gives each job: medium's floor, under large's.</summary>
    private const long JobMemoryBytes = 32L * 1024 * 1024 * 1024;

    public static async Task<int> Main(string[] args)
    {
        var baseUrl = (Environment.GetEnvironmentVariable("WINDLET_URL") ?? "http://localhost:5180").TrimEnd('/');
        var platformKey = Environment.GetEnvironmentVariable("WINDLET_PLATFORM_KEY") ?? "dev-only-platform-key-windlet";
        var account = Environment.GetEnvironmentVariable("WINDLET_ACCOUNT") ?? throw new InvalidOperationException("WINDLET_ACCOUNT is not set: scripts/fake-node.ps1 makes the account and cleans it up.");
        var email = Environment.GetEnvironmentVariable("WINDLET_EMAIL");
        var nodeName = Environment.GetEnvironmentVariable("WINDLET_NODE") ?? "fake-node-1";
        var placeOrder = args.Contains("--order");
        var once = args.Contains("--once");
        var jobSeconds = double.TryParse(Environment.GetEnvironmentVariable("WINDLET_JOB_SECONDS"), out var js) ? js : 3;
        var surface = $"{baseUrl}/api/best/tenants/{account}";

        using var platform = new HttpClient { BaseAddress = new Uri(baseUrl) };
        platform.DefaultRequestHeaders.Add("X-Api-Key", platformKey);

        // 1. The account exists (signing in creates it; the operator's script does it with the platform's credential).
        await Send(platform, surface, "onboard-individual", "OnboardIndividual", new { UserId = account, Email = email });
        Console.WriteLine($"account {account}: ready");

        // 2. The person registers the node: the answer carries the node's key, once. Never printed.
        var registered = await Send(platform, surface, "register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = account, Name = nodeName });
        var nodeKey = registered?["answer"]?["access_token"]?.GetValue<string>() ?? throw new InvalidOperationException("register-node answered no key");
        Console.WriteLine($"node {nodeName}: registered, key received (not shown)");

        using var node = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = Timeout.InfiniteTimeSpan };
        node.DefaultRequestHeaders.Add("X-Api-Key", nodeKey);

        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopping.Cancel(); };
        // The runs in flight, by order: touched by the stream's reader, each run's task and the readings loop.
        var runs = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var placedHere = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var ended = new TaskCompletionSource<string>();

        // 3. Readings every few seconds: the node is up while they come.
        var readings = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                await Send(node, surface, "report-readings", "ReportReadings", new { TenantId = account, Node = nodeName, Driver = "580.95", Devices = new[] { Device(runs.Count > 0) }, HostMemoryBytes = JobMemoryBytes }, quiet: true);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stopping.Token); } catch (OperationCanceledException) { }
            }
        });
        await Task.Delay(300);

        // 4. The stream, filtered to this node by its key: a JobPlaced naming it is an order to run.
        var listening = Task.Run(async () =>
        {
            string? last = null;
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"{surface}/events/stream");
                    if (last is not null) request.Headers.Add("Last-Event-ID", last);
                    using var response = await node.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stopping.Token);
                    if (!response.IsSuccessStatusCode) { Console.WriteLine($"stream refused: {(int)response.StatusCode}"); await Task.Delay(2000, stopping.Token); continue; }
                    Console.WriteLine("stream: listening");
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stopping.Token));
                    string? id = null, data = null;
                    while (await reader.ReadLineAsync(stopping.Token) is { } line)
                    {
                        if (line.StartsWith("id: ")) id = line[4..];
                        else if (line.StartsWith("data: ")) data = line[6..];
                        else if (line.Length == 0 && data is not null)
                        {
                            last = id ?? last;
                            var envelope = JsonNode.Parse(data) as JsonObject;
                            if (envelope is not null) Handle(envelope);
                            id = null; data = null;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Console.WriteLine($"stream dropped: {ex.Message}; opening it again"); await Task.Delay(1000); }
            }
        });

        void Handle(JsonObject envelope)
        {
            var type = envelope["type"]?.GetValue<string>();
            var order = envelope["correlationid"]?.GetValue<string>();
            var payload = envelope["data"] as JsonObject;
            if (type is null || order is null || payload is null) return;
            Console.WriteLine($"heard {type} for order {order}");
            switch (type)
            {
                case "JobPlaced" when payload["peer"]?.GetValue<string>() == nodeName:
                    placedHere[order] = true;
                    var run = new CancellationTokenSource();
                    if (runs.TryAdd(order, run)) _ = Run(order, payload["image"]?.GetValue<string>() ?? "?", run.Token);
                    break;
                case "JobStopping" when payload["peer"]?.GetValue<string>() == nodeName:
                    // The platform asks: the run is cancelled, and JobStopped is the node's word that it is.
                    if (runs.TryRemove(order, out var running)) running.Cancel();
                    _ = Facts(order, Fact("JobStopped", order, new { job = order, order, peer = nodeName, reason = payload["reason"]?.GetValue<string>() ?? "stopped by its client" }));
                    break;
                case "JobFinished" or "JobFailed" or "JobStopped":
                    ended.TrySetResult(type);
                    break;
            }
        }

        async Task Run(string order, string image, CancellationToken cancel)
        {
            try
            {
                await Facts(order, Fact("ImagePulling", order, new { job = order, peer = nodeName, image, progress_pct = 0 }));
                await Task.Delay(500, cancel);
                await Facts(order, Fact("ImagePulled", order, new { job = order, peer = nodeName, image }), Fact("JobStarted", order, new { job = order, order, peer = nodeName, device = "gpu-0", image }));
                await Task.Delay(TimeSpan.FromSeconds(jobSeconds), cancel);
                if (runs.TryRemove(order, out _))
                    await Facts(order, Fact("JobFinished", order, new { job = order, order, peer = nodeName, exit_code = 0 }));
            }
            catch (OperationCanceledException)
            {
                // Stopped: JobStopped was told where the stop was heard.
            }
        }

        Task Facts(string order, params object[] facts) =>
            Send(node, surface, "report-facts", "ReportFacts", new { TenantId = account, Node = nodeName, Facts = facts });

        async Task<JsonObject?> OrderOf(string id) =>
            (await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-orders"))?["orders"]?.AsArray().OfType<JsonObject>().FirstOrDefault(o => o["order"]?.GetValue<string>() == id);

        if (placeOrder)
        {
            // 5. As the account (the platform acting for it), order a large job: its 64 GiB of host memory are more than this node
            // gives a job, so the market never places it here, and it fails once its wait of 10 s is over.
            await Task.Delay(1500);
            var largeId = Guid.NewGuid().ToString();
            await Send(platform, surface, "run-job", "RunJob", new { CorrelationId = largeId, TenantId = account, Size = "large", Image = "ghcr.io/example/hello:1", DeadlineSeconds = 10 });
            Console.WriteLine($"order {largeId}: large, placed by the account");
            JsonObject? large = null;
            for (var i = 0; i < 60 && large?["outcome"] is null; i++) { await Task.Delay(1000); large = await OrderOf(largeId); }
            Console.WriteLine($"order {largeId}: phase {large?["phase"]} outcome {large?["outcome"]} ({large?["reason"]}), placed here: {placedHere.ContainsKey(largeId)}");
            if (large?["outcome"]?.GetValue<string>() != "failed" || placedHere.ContainsKey(largeId))
            {
                Console.WriteLine("the large order was not refused for the host memory this node gives");
                stopping.Cancel();
                return 1;
            }

            // 6. Then a medium job, whose 32 GiB of host memory this node gives: the market places it here.
            var orderId = Guid.NewGuid().ToString();
            await Send(platform, surface, "run-job", "RunJob", new { CorrelationId = orderId, TenantId = account, Size = "medium", Image = "ghcr.io/example/hello:1", Args = new[] { "--once" }, DeadlineSeconds = 120 });
            Console.WriteLine($"order {orderId}: placed by the account");
            var outcome = await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            if (outcome != ended.Task) { Console.WriteLine("the order did not end in time"); stopping.Cancel(); return 1; }
            var mine = await OrderOf(orderId);
            Console.WriteLine($"order {orderId}: phase {mine?["phase"]} outcome {mine?["outcome"]} (ended by {ended.Task.Result})");
            var detail = await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-node?node={nodeName}");
            Console.WriteLine($"node {nodeName}: state {detail?["node"]?["state"]}, {detail?["workloads"]?.AsArray().Count} workload(s) seen");
            if (once) { stopping.Cancel(); return mine?["outcome"]?.GetValue<string>() == "finished" ? 0 : 1; }
        }

        Console.WriteLine("running; Ctrl+C stops");
        try { await Task.WhenAll(readings, listening); } catch (OperationCanceledException) { }
        return 0;
    }

    private static object Device(bool busy) => new
    {
        id = "gpu-0", vendor = "nvidia", name = "NVIDIA GeForce RTX 5090",
        memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = busy ? 8L * 1024 * 1024 * 1024 : 32L * 1024 * 1024 * 1024 },
        compute = new[] { new { api = "cuda", version = "13.0" } },
        temperature_c = busy ? 61 : 36, power_w = busy ? 310 : 24, utilisation_pct = busy ? 92 : 0,
        slicing = "none", isolation = "user-namespace", availability = new { state = "free" }
    };

    private static object Fact(string type, string order, object data) => new
    {
        specversion = "1.0", id = Guid.NewGuid().ToString(), source = $"windlet-fake-node", type, time = DateTime.UtcNow.ToString("O"),
        datacontenttype = "application/json", correlationid = order, data
    };

    private static async Task<JsonObject?> Send(HttpClient client, string surface, string schema, string type, object data, bool quiet = false)
    {
        var envelope = new { specversion = "1.0", id = Guid.NewGuid().ToString(), source = "windlet-fake-node", type, datacontenttype = "application/json", dataschema = $"{surface}/commands/{schema}/1.0", data };
        using var content = new StringContent(JsonSerializer.Serialize(envelope, Json), Encoding.UTF8, "application/cloudevents+json");
        using var response = await client.PostAsync($"{surface}/commands", content);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine($"{schema} refused: {(int)response.StatusCode} {body}");
            return null;
        }
        if (!quiet) Console.WriteLine($"{schema}: {(int)response.StatusCode}");
        return JsonNode.Parse(body) as JsonObject;
    }
}
