using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

public sealed class StorageCommands(ICommandBus bus, IObjectStore objects, IStorageStore storage, IMarketStore market, IAccountStore accounts, CommandAnswers answers,
    AppSettings settings, ILogger<StorageCommands> logger) : IMessageSender
{
    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "request-upload", "complete-upload", "abort-upload", "delete-objects", "forget-job-output", "begin-job-output", "complete-job-output", "fail-job-output"
    };

    public static bool Takes(string? schema) => schema is not null && Commands.Contains(schema);

    public const long OneGiB = 1024L * 1024 * 1024;
    public const long SingleDefaultBytes = OneGiB;
    public const long SingleMaxBytes = 5 * OneGiB;
    public const long MinPartBytes = 64L * 1024 * 1024;
    public const int MaxParts = 10_000;
    public const int PartsInAnswer = 1000;
    public const int MaxObjectsPerDelete = 10_000;
    public const string QuotaExceeded = "QUOTA_EXCEEDED";

    private TimeSpan Within => TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds));

    public static long PartBytesFor(long bytes) => Math.Max(MinPartBytes, (bytes + MaxParts - 1) / MaxParts);

    public async Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        if (!Takes(schema)) throw new InvalidPayloadException($"The storage takes no '{schema}'.");
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        if (!settings.Storage.Enabled) throw new PlatformUnavailableException("The platform's object storage is not configured on this host.");
        try
        {
            switch (schema!.ToLowerInvariant())
            {
                case "request-upload": await RequestUploadAsync(request, data); break;
                case "complete-upload": await CompleteUploadAsync(request, data); break;
                case "abort-upload": await AbortUploadAsync(data); break;
                case "delete-objects": await DeleteObjectsAsync(request, data); break;
                case "forget-job-output": await ForgetOutputAsync(request, data); break;
                case "begin-job-output": await BeginOutputAsync(request, data); break;
                case "complete-job-output": await CompleteOutputAsync(request, data); break;
                case "fail-job-output": await FailOutputAsync(request, data); break;
            }
        }
        catch (ObjectStoreException ex)
        {
            logger.LogError(ex, "{Schema} could not reach the object store", schema);
            throw new PlatformUnavailableException("The platform's object storage did not answer; try again in a moment.");
        }
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    private static long Whole(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)d : 0;

    private async Task<(long Quota, long UrlSeconds, long OutputSeconds)> PlatformAsync()
    {
        var (read, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!read) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        return (PlatformSettings.Value(set, PlatformSettings.StorageQuotaBytes), PlatformSettings.Value(set, PlatformSettings.StorageUrlSeconds), PlatformSettings.Value(set, PlatformSettings.StorageOutputSeconds));
    }

    private async Task<(long Used, long Quota)> UsageAsync(string account, long quota)
    {
        var (objectsRead, objectBytes) = await storage.TryGetObjectBytesAsync(account);
        var (outputsRead, outputBytes) = await storage.TryGetOutputBytesAsync(account);
        if (!objectsRead || !outputsRead) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        return (objectBytes + outputBytes, quota);
    }

    private async Task EnsureOpenAsync(string account)
    {
        var (read, held) = await accounts.TryGetAccountAsync(account);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (held?.ClosedAt is not null) throw new InvalidPayloadException("This account is closed: it stores nothing.");
    }

    private async Task SendAsync(CloudEventRequest request, string component, string queue, string schema, JsonObject payload)
    {
        var command = new CloudEventRequest
        {
            Id = request.Id,
            Time = DateTime.UtcNow,
            Type = request.Type,
            Source = new Uri(component, UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri($"{schema}/1.0", UriKind.Relative),
            Data = payload
        };
        CommandSender.Carry(request.Data, payload);
        try { await bus.SendAsync(command, queue); }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Schema} could not be sent to Windlet.{Component}", schema, component);
            throw new PlatformUnavailableException("The platform could not take the command; try again in a moment.");
        }
    }

    // ── the renter's objects ──

    private async Task RequestUploadAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var key = Text(data, "Key");
        if (ObjectKeys.Refusal(key, "Key") is { } refused) throw new InvalidPayloadException(refused, new { field = "Key" });
        var bytes = Whole(data, "Bytes");
        var single = Text(data, "Shape") == "single";
        await EnsureOpenAsync(account);
        var (quota, urlSeconds, _) = await PlatformAsync();
        var (used, _) = await UsageAsync(account, quota);
        if (used >= quota)
            throw new CommandRefusedException(QuotaExceeded, $"The account's storage is full: it holds {used} bytes of its {quota}. Delete objects (delete-objects) or outputs (forget-job-output) first, then upload.", new { field = "Bytes", used_bytes = used, quota_bytes = quota });
        var (read, held) = await storage.TryGetObjectAsync(account, key!);
        if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        var left = quota - used + (held?.Bytes ?? 0);
        if (bytes > left)
            throw new InvalidPayloadException($"Bytes: {bytes} bytes is more than the {left} the account's quota leaves it. Delete objects first, or upload less.", new { field = "Bytes", quota_left_bytes = left });

        var upload = UploadRecord.NewId();
        var expires = TimeSpan.FromSeconds(urlSeconds);
        var expiresAt = DateTime.UtcNow + expires;
        var objectKey = ObjectKeys.Stored(account, key!);
        var limit = single ? SingleMaxBytes : SingleDefaultBytes;
        var answer = new JsonObject { ["upload"] = upload, ["key"] = key, ["bytes"] = bytes, ["expires_at"] = expiresAt.ToString("O") };
        UploadRecord record;
        if (bytes <= limit)
        {
            record = new UploadRecord(account, key!, bytes, null, 0, UploadRecord.ObjectKind, null, DateTime.UtcNow);
            answer["single"] = new JsonObject { ["url"] = objects.PresignPut(objectKey, expires) };
        }
        else
        {
            var partBytes = PartBytesFor(bytes);
            var total = (int)((bytes + partBytes - 1) / partBytes);
            var multipart = await objects.CreateMultipartAsync(objectKey);
            record = new UploadRecord(account, key!, bytes, multipart, partBytes, UploadRecord.ObjectKind, null, DateTime.UtcNow);
            answer["multipart"] = new JsonObject
            {
                ["part_bytes"] = partBytes,
                ["parts_total"] = total,
                ["parts"] = new JsonArray(Enumerable.Range(1, Math.Min(total, PartsInAnswer)).Select(n =>
                    (JsonNode)new JsonObject { ["number"] = n, ["url"] = objects.PresignPart(objectKey, multipart, n, expires) }).ToArray())
            };
        }
        await objects.PutAsync(UploadRecord.KeyOf(upload), record.ToJson());
        answers.PutPlain(request.Id, answer);
    }

    private async Task CompleteUploadAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var upload = Text(data, "Upload")!;
        var record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(upload));
        if (record is null || record.Account != account || record.Kind != UploadRecord.ObjectKind)
            throw new InvalidPayloadException("Upload: no upload of this account with this id. request-upload opens one.", new { field = "Upload" });
        var objectKey = ObjectKeys.Stored(account, record.Key);
        if (record.CompletedAt is null)
        {
            if (record.MultipartId is not null)
            {
                var parts = (data["Parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new UploadedPart((int)Whole(p, "Number"), Text(p, "ETag") ?? string.Empty)).ToList();
                if (parts.Count == 0)
                    throw new InvalidPayloadException("Parts: this upload is multipart; send every part's Number and the ETag its PUT answered.", new { field = "Parts" });
                await objects.CompleteMultipartAsync(objectKey, record.MultipartId, parts);
            }
            var size = await objects.SizeAsync(objectKey);
            if (size is null)
                throw new InvalidPayloadException("Upload: nothing is stored under this upload yet. PUT the bytes to its URL first, then complete it.", new { field = "Upload" });
            if (size != record.Bytes)
            {
                await objects.DeleteAsync(objectKey);
                throw new InvalidPayloadException($"Bytes: the object holds {size} bytes and the upload declared {record.Bytes}; it was deleted. Request a new upload with the size of the bytes you send.", new { field = "Bytes", stored_bytes = size, declared_bytes = record.Bytes });
            }
            await objects.PutAsync(UploadRecord.KeyOf(upload), (record with { CompletedAt = DateTime.UtcNow }).ToJson());
        }
        await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-stored",
            new JsonObject { ["TenantId"] = account, ["Key"] = record.Key, ["Bytes"] = record.Bytes, ["Upload"] = upload });
        if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, record.Key)) is (true, { } stored) && stored.Bytes == record.Bytes, Within))
            throw new PlatformUnavailableException("The object is stored but get-storage does not list it yet: read it in a moment; completing again is safe.");
    }

    private async Task AbortUploadAsync(JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var upload = Text(data, "Upload")!;
        var record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(upload));
        if (record is null || record.Account != account || record.Kind != UploadRecord.ObjectKind)
            throw new InvalidPayloadException("Upload: no open upload of this account with this id.", new { field = "Upload" });
        if (record.MultipartId is not null && record.CompletedAt is null) await objects.AbortMultipartAsync(ObjectKeys.Stored(account, record.Key), record.MultipartId);
        await objects.DeleteAsync(UploadRecord.KeyOf(upload));
    }

    private async Task DeleteObjectsAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var key = Text(data, "Key");
        var prefix = Text(data, "Prefix");
        if ((key is null) == (prefix is null)) throw new InvalidPayloadException("Key: name either a Key or a Prefix ending in /, not both and not neither.", new { field = "Key" });
        List<StoredObject> targets;
        if (key is not null)
        {
            if (ObjectKeys.Refusal(key, "Key") is { } refused) throw new InvalidPayloadException(refused, new { field = "Key" });
            var (read, held) = await storage.TryGetObjectAsync(account, key);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            if (held is null) throw new InvalidPayloadException($"Key: no object {key} is stored. get-storage lists them.", new { field = "Key" });
            targets = [held];
        }
        else
        {
            if (ObjectKeys.PrefixRefusal(prefix, "Prefix") is { } refused) throw new InvalidPayloadException(refused, new { field = "Prefix" });
            var (read, listed) = await storage.TryListObjectsAsync(account, prefix, null, MaxObjectsPerDelete);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            if (listed.Count == 0) throw new InvalidPayloadException($"Prefix: nothing is stored under {prefix}.", new { field = "Prefix" });
            targets = listed.ToList();
        }
        foreach (var target in targets)
        {
            await objects.DeleteAsync(ObjectKeys.Stored(account, target.Key));
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-deleted", new JsonObject { ["TenantId"] = account, ["Key"] = target.Key });
        }
        var last = targets[^1].Key;
        if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, last)) is (true, null), Within))
            throw new PlatformUnavailableException("The objects are deleted but get-storage lists them still: read it in a moment.");
    }

    // ── an order's output ──

    private async Task<Order> OrderOfAccountAsync(string account, string orderId)
    {
        var (read, order) = await market.TryGetOrderAsync(orderId);
        if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
        if (order is null || !string.Equals(order.AccountId, account, StringComparison.Ordinal))
            throw new InvalidPayloadException($"Order: no order {orderId} on this account. get-orders lists them.", new { field = "Order" });
        return order;
    }

    private async Task ForgetOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var order = await OrderOfAccountAsync(account, Text(data, "Order")!);
        if (order.Output != OutputStates.Stored)
            throw new InvalidPayloadException($"Order: its output is {order.Output}, so there is nothing to delete. get-job-output says which orders hold one.", new { field = "Order", state = order.Output });
        await objects.DeleteAsync(ObjectKeys.OutputKey(account, order.Id));
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "forget-job-output", new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = account });
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Forgotten }), Within))
            throw new PlatformUnavailableException("The output is deleted but its order does not say so yet: read get-job-output in a moment.");
    }

    private static bool IsNode(JsonObject data) => Text(data, CommandSender.KindField) == CommandSender.Node;

    private async Task<Order> OrderForCallerAsync(JsonObject data)
    {
        var tenant = Text(data, "TenantId")!;
        var orderId = Text(data, "Order")!;
        var (read, order) = await market.TryGetOrderAsync(orderId);
        if (!read) throw new PlatformUnavailableException("The orders could not be read; try again in a moment.");
        var ours = order is not null && (IsNode(data)
            ? order.NodeTenantId == tenant && order.Node == Text(data, "Node") && order.NodeId is not null
            : string.Equals(order.AccountId, tenant, StringComparison.Ordinal));
        if (!ours) throw new InvalidPayloadException($"Order: no order {orderId} is placed on this node.", new { field = "Order" });
        return order!;
    }

    private async Task<Order> WaitPendingAsync(Order order)
    {
        if (order.Output == OutputStates.Pending) return order;
        var current = order;
        await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { } o) && (current = o) is not null && o.Output == OutputStates.Pending, Windlet.Services.Queries.RegistryQueries.Placed);
        return current;
    }

    private async Task BeginOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await WaitPendingAsync(await OrderForCallerAsync(data));
        var (_, _, outputSeconds) = await PlatformAsync();
        if (order.Output != OutputStates.Pending)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; only an order that started and ended, whose output is pending, takes an upload.", new { field = "Order", state = order.Output });
        if (order.EndedAt is { } ended && DateTime.UtcNow - ended > TimeSpan.FromSeconds(outputSeconds))
            throw new InvalidPayloadException($"Order: the {outputSeconds} seconds the output has after the end are over; market-pm fails it.", new { field = "Order" });
        var recordKey = UploadRecord.KeyOfOutput(order.Id);
        if (await UploadRecord.ReadAsync(objects, recordKey) is { MultipartId: { } earlier, CompletedAt: null } open)
            await objects.AbortMultipartAsync(ObjectKeys.OutputKey(order.AccountId, order.Id), earlier);
        var partBytes = PartBytesFor(order.DiskBytes ?? 1024 * OneGiB);
        var multipart = await objects.CreateMultipartAsync(ObjectKeys.OutputKey(order.AccountId, order.Id));
        await objects.PutAsync(recordKey, new UploadRecord(order.AccountId, $"orders/{order.Id}/{ObjectKeys.ArchiveName}", order.DiskBytes ?? 0, multipart, partBytes, UploadRecord.OutputKind, order.Id, DateTime.UtcNow).ToJson());
        answers.PutPlain(request.Id, new JsonObject { ["upload"] = multipart, ["part_bytes"] = partBytes });
    }

    private async Task CompleteOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        var recordKey = UploadRecord.KeyOfOutput(order.Id);
        var record = await UploadRecord.ReadAsync(objects, recordKey);
        var objectKey = ObjectKeys.OutputKey(order.AccountId, order.Id);
        if (order.Output == OutputStates.Stored && record?.CompletedAt is not null) return;
        if (record is null || record.Kind != UploadRecord.OutputKind || record.Account != order.AccountId)
            throw new InvalidPayloadException("Order: no output upload is open for this order. begin-job-output opens one.", new { field = "Order" });
        if (order.Output != OutputStates.Pending && record.CompletedAt is null)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; it takes no completion.", new { field = "Order", state = order.Output });
        long size;
        if (record.CompletedAt is null)
        {
            var parts = (data["Parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new UploadedPart((int)Whole(p, "Number"), Text(p, "ETag") ?? string.Empty)).ToList();
            if (parts.Count == 0) throw new InvalidPayloadException("Parts: send every part's Number and the ETag its PUT answered.", new { field = "Parts" });
            await objects.CompleteMultipartAsync(objectKey, record.MultipartId!, parts);
            size = await objects.SizeAsync(objectKey) ?? throw new InvalidPayloadException("Order: nothing is stored under this order's output yet; PUT the parts first.", new { field = "Parts" });
            if (order.DiskBytes is { } disk && size > disk)
            {
                await objects.DeleteAsync(objectKey);
                await objects.DeleteAsync(recordKey);
                await FailAsync(request, order, "its output was larger than its disk");
                return;
            }
            await objects.PutAsync(recordKey, (record with { CompletedAt = DateTime.UtcNow, Bytes = size }).ToJson());
        }
        else size = record.Bytes;
        var files = new JsonArray((data["Files"] as JsonArray ?? []).OfType<JsonObject>().Select(f => (JsonNode)new JsonObject { ["Path"] = Text(f, "Path"), ["Bytes"] = Whole(f, "Bytes") }).ToArray());
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "store-job-output", new JsonObject
        {
            ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Bytes"] = size, ["Files"] = files,
            ["FilesTruncated"] = data["FilesTruncated"] is JsonValue t && t.TryGetValue<bool>(out var truncated) && truncated, ["Seconds"] = (int)Whole(data, "Seconds")
        });
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Stored }), Within))
            throw new PlatformUnavailableException("The output is stored but its order does not say so yet: read get-job-output in a moment; completing again is safe.");
    }

    private async Task FailOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        var reason = Text(data, "Reason")!;
        if (order.Output == OutputStates.Failed && order.OutputReason == reason) return;
        if (order.Output != OutputStates.Pending)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; only a pending output fails.", new { field = "Order", state = order.Output });
        await FailAsync(request, order, reason);
    }

    private async Task FailAsync(CloudEventRequest request, Order order, string reason)
    {
        var recordKey = UploadRecord.KeyOfOutput(order.Id);
        if (await UploadRecord.ReadAsync(objects, recordKey) is { } record)
        {
            if (record.MultipartId is not null && record.CompletedAt is null) await objects.AbortMultipartAsync(ObjectKeys.OutputKey(order.AccountId, order.Id), record.MultipartId);
            await objects.DeleteAsync(recordKey);
        }
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "fail-job-output", new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Reason"] = reason });
        await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-output-failure", new JsonObject { ["TenantId"] = order.AccountId, ["Order"] = order.Id, ["Reason"] = reason });
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Failed }), Within))
            throw new PlatformUnavailableException("The failure is recorded but its order does not say so yet: read get-job-output in a moment.");
    }
}
