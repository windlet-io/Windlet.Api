using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.FakeNode;

/// <summary>
/// A fake node: what Windlet.Node will be, in the small. Started by scripts/fake-node.ps1 against a running API, it registers
/// a node on an account with the platform's credential (the person's act, done by the operator's script here), signs in
/// with the node's key, holds the account's event stream open filtered to itself, reports readings every few seconds (two
/// devices: two whole 32 GiB cards and, listed after them, one 10 GiB MIG instance; their jobs share <see cref="JobsMemoryBytes"/> of
/// host memory, as a node on a 48 GiB host does by default), and when
/// an order is placed on it pulls, starts and finishes the job by reporting the facts a real node would tell. With --order it
/// also orders, as the account, a large job (whose 28 GiB of host memory this node never has, so it must fail unplaced once its
/// wait is over) and then two medium ones at once (24 GiB each: the pool holds one, so the second waits for the first to end
/// though a device is free) and waits for both to end, then a small one, which the market places on the MIG instance, the
/// smallest device that holds it, and not on a whole card listed before it, so one run proves the loop end to end. Before its
/// first readings it measures its link as a node does (spec#165): get-speed-test's layer, downloaded from the registry within
/// its bounds, the rate in every reading after; a link of 1000 Mbit/s, as a node's system would say.
///
/// Settings, by environment: WINDLET_URL (http://localhost:5180), WINDLET_PLATFORM_KEY (the dev key), WINDLET_ACCOUNT (the
/// account, opened in Windlet.Accounting: scripts/fake-node.ps1 makes an e2e- one and cleans it up), WINDLET_EMAIL (its
/// address), WINDLET_NODE (fake-node-1). The keys are never printed.
/// </summary>
public static class Program
{
    /// <summary>The schemas are PascalCase: no naming policy, and no nulls (a schema refuses them).</summary>
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The host memory this node's jobs share: one medium's floor, under large's.</summary>
    private const long JobsMemoryBytes = 24L * 1024 * 1024 * 1024;

    private const string MigDevice = "MIG-fake-1g.10gb";

    private static readonly string[] Devices = ["gpu-0", "gpu-1", MigDevice];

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
        var placedHere = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var endings = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<string>>(StringComparer.Ordinal);
        TaskCompletionSource<string> Ending(string order) => endings.GetOrAdd(order, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        // Set when an order is placed here while another runs: two mediums at once are more than the pool holds.
        var overlapped = false;

        // 3. Its link, measured once as it starts; then readings every few seconds: the node is up while they come.
        var (rate, measuredAt) = await SpeedTest(node, surface, stopping.Token);
        var readings = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                await Send(node, surface, "report-readings", "ReportReadings", new { TenantId = account, Node = nodeName, Driver = "580.95", Build = "f4ce0000f4ce0000f4ce0000f4ce0000f4ce0000", Devices = Devices.Select(d => Device(d, placedHere.Any(p => p.Value == d && runs.ContainsKey(p.Key)))).ToArray(), HostMemoryBytes = JobsMemoryBytes,
                    DownloadBytesPerSecond = rate, DownloadMeasuredAt = measuredAt?.ToString("O"), LinkMbps = 1000 }, quiet: true);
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
                    var device = payload["device"]?.GetValue<string>() ?? "?";
                    placedHere[order] = device;
                    if (!runs.IsEmpty && !runs.ContainsKey(order))
                    {
                        overlapped = true;
                        Console.WriteLine($"order {order}: placed on {device} while {string.Join(", ", runs.Keys)} runs, past the host memory this node's jobs share");
                    }
                    var run = new CancellationTokenSource();
                    if (runs.TryAdd(order, run)) _ = Run(order, payload["image"]?.GetValue<string>() ?? "?", device, run.Token);
                    break;
                case "JobStopping" when payload["peer"]?.GetValue<string>() == nodeName:
                    // The platform asks: the run is cancelled, and JobStopped is the node's word that it is.
                    if (runs.TryRemove(order, out var running)) running.Cancel();
                    _ = Facts(order, Fact("JobStopped", order, new { job = order, order, peer = nodeName, reason = payload["reason"]?.GetValue<string>() ?? "stopped by its client" }));
                    break;
                case "JobFinished" or "JobFailed" or "JobStopped":
                    Ending(order).TrySetResult(type);
                    break;
            }
        }

        async Task Run(string order, string image, string device, CancellationToken cancel)
        {
            try
            {
                await Facts(order, Fact("ImagePulling", order, new { job = order, peer = nodeName, image, progress_pct = 0 }));
                await Task.Delay(500, cancel);
                await Facts(order, Fact("ImagePulled", order, new { job = order, peer = nodeName, image }), Fact("JobStarted", order, new { job = order, order, peer = nodeName, device, image }));
                // What the job writes, as a node follows its container: out and err apart, numbered from 0, the last marked.
                await Logs(order, (0, "out", $"{image} started on {device}\n", false), (1, "err", "a warning on stderr\n", false));
                await Task.Delay(TimeSpan.FromSeconds(jobSeconds), cancel);
                if (runs.TryRemove(order, out _))
                {
                    await Logs(order, (2, "out", "done\n", true));
                    await Facts(order, Fact("JobFinished", order, new { job = order, order, peer = nodeName, exit_code = 0 }));
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped: JobStopped was told where the stop was heard.
            }
        }

        Task Logs(string order, params (long Seq, string Stream, string Text, bool Last)[] chunks) =>
            Send(node, surface, "report-logs", "ReportLogs", new
            {
                TenantId = account, Node = nodeName,
                Logs = new[] { new { Order = order, Chunks = chunks.Select(c => new { c.Seq, c.Stream, At = DateTime.UtcNow.ToString("O"), c.Text, c.Last }).ToArray() } }
            }, quiet: true);

        Task Facts(string order, params object[] facts) =>
            Send(node, surface, "report-facts", "ReportFacts", new { TenantId = account, Node = nodeName, Facts = facts });

        async Task<JsonObject?> OrderOf(string id) =>
            (await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-orders"))?["orders"]?.AsArray().OfType<JsonObject>().FirstOrDefault(o => o["order"]?.GetValue<string>() == id);

        if (placeOrder)
        {
            // 5. As the account (the platform acting for it), order a large job: its 28 GiB of host memory are more than this node's
            // jobs share, so the market never places it here, and it fails once its wait of 10 s is over.
            await Task.Delay(1500);
            var largeId = Guid.NewGuid().ToString();
            await Send(platform, surface, "run-job", "RunJob", new { CorrelationId = largeId, TenantId = account, Size = "large", Image = "ghcr.io/example/hello:1", DeadlineSeconds = 10 });
            Console.WriteLine($"order {largeId}: large, placed by the account");
            JsonObject? large = null;
            for (var i = 0; i < 60 && large?["outcome"] is null; i++) { await Task.Delay(1000); large = await OrderOf(largeId); }
            Console.WriteLine($"order {largeId}: phase {large?["phase"]} outcome {large?["outcome"]} ({large?["reason"]}), placed here: {placedHere.ContainsKey(largeId)}");
            if (large?["outcome"]?.GetValue<string>() != "failed" || placedHere.ContainsKey(largeId))
            {
                Console.WriteLine("the large order was not refused for the host memory this node's jobs share");
                stopping.Cancel();
                return 1;
            }

            // 6. Then two medium jobs at once, 24 GiB of host memory each: the pool holds one, so the market places one here and the
            // other only once the first has ended, though the second device is free all along.
            var mediums = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
            foreach (var id in mediums)
            {
                await Send(platform, surface, "run-job", "RunJob", new { CorrelationId = id, TenantId = account, Size = "medium", Image = "ghcr.io/example/hello:1", Args = new[] { "--once" }, DeadlineSeconds = 120 });
                Console.WriteLine($"order {id}: medium, placed by the account");
            }
            var both = Task.WhenAll(mediums.Select(id => Ending(id).Task));
            if (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(90))) != both) { Console.WriteLine("the medium orders did not both end in time"); stopping.Cancel(); return 1; }
            var finished = true;
            foreach (var id in mediums)
            {
                var mine = await OrderOf(id);
                Console.WriteLine($"order {id}: phase {mine?["phase"]} outcome {mine?["outcome"]} (ended by {Ending(id).Task.Result}), on {placedHere.GetValueOrDefault(id)}");
                finished &= mine?["outcome"]?.GetValue<string>() == "finished";
                // What it wrote, read back by the account once Windlet.Telemetry has kept it; and what it did with its device.
                JsonObject? logs = null;
                for (var i = 0; i < 20 && logs?["complete"]?.GetValue<bool>() != true; i++)
                {
                    if (i > 0) await Task.Delay(500);
                    logs = await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-job-logs?order={id}");
                }
                var lines = logs?["lines"]?.AsArray().Select(l => l?["text"]?.GetValue<string>()).ToList() ?? [];
                Console.WriteLine($"order {id}: {lines.Count} line(s) of its logs read back, complete {logs?["complete"]}");
                if (lines.Count != 3 || logs?["complete"]?.GetValue<bool>() != true) { Console.WriteLine($"order {id}: its logs did not all come back"); finished = false; }
                var stats = await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-job-stats?order={id}");
                Console.WriteLine($"order {id}: ran {stats?["run_seconds"]} s, {stats?["readings_kept"]} reading(s) of its device kept, utilisation max {stats?["summary"]?["utilisation_pct"]?["max"]}");
                if (stats?["run_seconds"]?.GetValue<double>() is not > 0) { Console.WriteLine($"order {id}: its stats read no run"); finished = false; }
            }
            if (overlapped) { Console.WriteLine("two medium orders ran at once on a node whose jobs share one medium's host memory"); finished = false; }

            // 7. A small job: the market places it on the smallest free device that holds it, the MIG instance, though both cards are
            // free and listed first.
            var smallId = Guid.NewGuid().ToString();
            await Send(platform, surface, "run-job", "RunJob", new { CorrelationId = smallId, TenantId = account, Size = "small", Image = "ghcr.io/example/hello:1", Args = new[] { "--once" }, DeadlineSeconds = 120 });
            Console.WriteLine($"order {smallId}: small, placed by the account");
            var smallEnd = Ending(smallId).Task;
            if (await Task.WhenAny(smallEnd, Task.Delay(TimeSpan.FromSeconds(60))) != smallEnd) { Console.WriteLine("the small order did not end in time"); stopping.Cancel(); return 1; }
            var small = await OrderOf(smallId);
            Console.WriteLine($"order {smallId}: phase {small?["phase"]} outcome {small?["outcome"]}, on {placedHere.GetValueOrDefault(smallId)}");
            if (small?["outcome"]?.GetValue<string>() != "finished") finished = false;
            if (placedHere.GetValueOrDefault(smallId) != MigDevice) { Console.WriteLine($"the small order was not placed on {MigDevice}, the smallest device that holds it"); finished = false; }
            var detail = await platform.GetFromJsonAsync<JsonObject>($"{surface}/queries/get-node?node={nodeName}");
            Console.WriteLine($"node {nodeName}: state {detail?["node"]?["state"]}, {detail?["workloads"]?.AsArray().Count} workload(s) seen");
            if (once) { stopping.Cancel(); return finished ? 0 : 1; }
        }

        Console.WriteLine("running; Ctrl+C stops");
        try { await Task.WhenAll(readings, listening); } catch (OperationCanceledException) { }
        return 0;
    }

    private static object Device(string id, bool busy)
    {
        var mig = id == MigDevice;
        var total = (mig ? 10L : 32L) * 1024 * 1024 * 1024;
        return new
        {
            id, vendor = "nvidia", name = mig ? "NVIDIA A100-SXM4-80GB MIG 1g.10gb" : "NVIDIA GeForce RTX 5090",
            memory = new { total_bytes = total, free_bytes = busy ? total / 4 : total },
            compute = new[] { new { api = "cuda", version = "13.0" } },
            temperature_c = mig ? (int?)null : busy ? 61 : 36, power_w = mig ? (int?)null : busy ? 310 : 24, utilisation_pct = mig ? (int?)null : busy ? 92 : 0,
            slicing = mig ? "mig" : "none", isolation = "user-namespace", availability = new { state = "free" }
        };
    }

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

    /// <summary>
    /// get-speed-test's layer read as a node reads it: the token as a bearer token (dropped on a redirect), for its seconds or its
    /// bytes at most; the bytes over the seconds. Nothing to measure, or a download that failed, is no rate.
    /// </summary>
    private static async Task<(long? Rate, DateTime? At)> SpeedTest(HttpClient node, string surface, CancellationToken ct)
    {
        try
        {
            using var asked = await node.GetAsync($"{surface}/queries/get-speed-test", ct);
            if (!asked.IsSuccessStatusCode) { Console.WriteLine($"speed test: none ({(int)asked.StatusCode})"); return (null, null); }
            var test = (await asked.Content.ReadFromJsonAsync<JsonObject>(ct))!;
            using var registry = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, test["url"]!.GetValue<string>());
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", test["token"]!.GetValue<string>());
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(test["seconds"]!.GetValue<int>()));
            var started = System.Diagnostics.Stopwatch.StartNew();
            using var response = await registry.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode) { Console.WriteLine($"speed test: the registry answered {(int)response.StatusCode}"); return (null, null); }
            await using var body = await response.Content.ReadAsStreamAsync(bounded.Token);
            var most = test["max_bytes"]!.GetValue<long>();
            var buffer = new byte[1 << 16];
            long read = 0;
            try
            {
                while (read < most && await body.ReadAsync(buffer, bounded.Token) is var n and > 0) read += n;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            var seconds = Math.Max(started.Elapsed.TotalSeconds, 0.001);
            var rate = (long)(read / seconds);
            Console.WriteLine($"speed test: {read} bytes in {seconds:0.00} s, {rate / 1e6:0.0} MB/s");
            return (rate, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            Console.WriteLine($"speed test: failed ({ex.GetType().Name})");
            return (null, null);
        }
    }
}
