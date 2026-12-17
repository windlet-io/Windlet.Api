using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

public sealed class StorageCommands(ICommandBus bus, IObjectStore objects, IStorageStore storage, IMarketStore market, IAccountStore accounts, CommandAnswers answers,
    AppSettings settings, StackCatalogue catalogue, ILogger<StorageCommands> logger) : IMessageSender
{
    /// <summary>How long a completion waits for its object to move into place before it says to ask again: less than a client waits.</summary>
    public static TimeSpan FinishWait { get; set; } = TimeSpan.FromSeconds(20);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task>> _finishing = new(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "request-upload", "complete-upload", "abort-upload", "delete-objects", "forget-job-output", "begin-job-output", "complete-job-output", "fail-job-output", "begin-job-landing", "complete-job-landing", "set-expiry", "expire-storage", "name-model", "set-order-results", "tag-model", "untag-model"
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
        var (schema, version) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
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
                case "begin-job-landing": await BeginLandingAsync(request, data); break;
                case "complete-job-landing": await CompleteLandingAsync(request, data); break;
                case "set-expiry": await SetExpiryAsync(request, data); break;
                case "expire-storage": await ExpireAsync(request, data); break;
                case "name-model" when version == "2.0": await NameModelAsync(request, data); break;
                case "name-model": await NameFileAsync(request, data); break;
                case "tag-model": await TagModelAsync(request, data, true); break;
                case "untag-model": await TagModelAsync(request, data, false); break;
                case "set-order-results": await SetOrderResultsAsync(request, data); break;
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

    private async Task<(long Used, long Quota)> UsageAsync(string account, long quota, string? exceptUpload = null)
    {
        var (objectsRead, objectBytes) = await storage.TryGetObjectBytesAsync(account);
        var (outputsRead, outputBytes) = await storage.TryGetOrderBytesAsync(account);
        if (!objectsRead || !outputsRead) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        var open = await OpenRecordsAsync(account);
        long held = 0;
        foreach (var (id, record) in open)
        {
            if (id == exceptUpload) continue;
            if (record.CompletedAt is null) held += record.Bytes;
        }
        return (objectBytes + outputBytes + held, quota);
    }

    private Task<List<(string Id, UploadRecord Record)>> OpenRecordsAsync(string account) => UploadRecord.OfAccountAsync(objects, account);

    /// <summary>A file of the order begun on the platform's storage and not completed yet: the order's first file, so the order lands there.</summary>
    private async Task<bool> LandingOpenOnPlatformAsync(Order order) =>
        (await OpenRecordsAsync(order.AccountId)).Any(r => r.Record.CompletedAt is null && r.Record.Order == order.Id && r.Record.Key.StartsWith($"{ObjectKeys.LandedPrefix}{order.Id}/", StringComparison.Ordinal));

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
        if (ObjectKeys.Refusal(key, "Key", modelResults: true) is { } refused) throw new InvalidPayloadException(refused, new { field = "Key" });
        var bytes = Whole(data, "Bytes");
        var single = Text(data, "Shape") == "single";
        int? keepDays = data["KeepDays"] is JsonValue keep && keep.TryGetValue<double>(out var days) ? (int)days : null;
        await EnsureOpenAsync(account);
        if (ObjectKeys.ModelResultsOf(key) is var (order, folder))
        {
            if (keepDays is > 0)
                throw new InvalidPayloadException($"KeepDays: a model's {ObjectKeys.ResultsName} under {ObjectKeys.OrdersPrefix} is kept as long as its order's output, and deleted with it; leave KeepDays out.", new { field = "KeepDays" });
            keepDays = 0;
            await EnsureModelOfOutputAsync(account, order, folder, bytes);
        }
        var urlSeconds = await RoomForAsync(account, key!, bytes);

        var upload = UploadRecord.NewId();
        var expires = TimeSpan.FromSeconds(urlSeconds);
        var expiresAt = DateTime.UtcNow + expires;
        var objectKey = UploadRecord.StageKey(upload);
        var limit = single ? SingleMaxBytes : SingleDefaultBytes;
        var answer = new JsonObject { ["upload"] = upload, ["key"] = key, ["bytes"] = bytes, ["expires_at"] = expiresAt.ToString("O") };
        UploadRecord record;
        if (bytes <= limit)
        {
            record = new UploadRecord(account, key!, bytes, null, 0, UploadRecord.ObjectKind, null, DateTime.UtcNow, KeepDays: keepDays);
            answer["single"] = new JsonObject { ["url"] = objects.PresignPut(objectKey, expires, bytes) };
        }
        else
        {
            var partBytes = PartBytesFor(bytes);
            var total = (int)((bytes + partBytes - 1) / partBytes);
            var multipart = await objects.CreateMultipartAsync(objectKey);
            record = new UploadRecord(account, key!, bytes, multipart, partBytes, UploadRecord.ObjectKind, null, DateTime.UtcNow, KeepDays: keepDays);
            answer["multipart"] = new JsonObject
            {
                ["part_bytes"] = partBytes,
                ["parts_total"] = total,
                ["parts"] = new JsonArray(Enumerable.Range(1, Math.Min(total, PartsInAnswer)).Select(n =>
                    (JsonNode)new JsonObject { ["number"] = n, ["url"] = objects.PresignPart(objectKey, multipart, n, expires, n < total ? partBytes : bytes - (total - 1) * partBytes) }).ToArray())
            };
        }
        await objects.PutAsync(UploadRecord.KeyOf(account, upload), record.ToJson());
        answers.PutPlain(request.Id, answer);
    }

    /// <summary>
    /// A results.md is uploaded under orders/ only into a folder of the account's stored output that holds a model, and only as results, at most 256 KiB
    /// (Windlet.Ui#276): get-model-results reads it before the order's, so a model trained here says which of an order's models was scored.
    /// </summary>
    private async Task EnsureModelOfOutputAsync(string account, string orderId, string folder, long bytes)
    {
        var order = await OrderOfAccountAsync(account, orderId);
        if (order.Output != OutputStates.Stored)
            throw new InvalidPayloadException($"Key: order {order.Id}'s output is {order.Output}, not stored, so it holds no model to put results beside.", new { field = "Key", output = order.Output });
        var model = Models.OfOutput(order.Id, folder);
        var (read, found, cut) = await Models.FindAsync(account, model, storage, await KeepDefaultsAsync(account), catalogue);
        if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        if (found is null) throw new InvalidPayloadException($"Key: {model} is not one of order {order.Id}'s models, so it takes no {ObjectKeys.ResultsName}: {Models.NoModel(model, cut)}", new { field = "Key" });
        if (bytes > ObjectKeys.ResultsMaxBytes)
            throw new InvalidPayloadException($"Bytes: a model's {ObjectKeys.ResultsName} under {ObjectKeys.OrdersPrefix} is at most 256 KiB ({ObjectKeys.ResultsMaxBytes} bytes); this is {bytes}.", new { field = "Bytes", bytes });
    }

    /// <summary>Whether the account may open one more upload of these bytes: its open uploads, its quota, what the key holds now. The answer is how long a url lasts.</summary>
    private async Task<long> RoomForAsync(string account, string key, long bytes)
    {
        var (quota, urlSeconds, _) = await PlatformAsync();
        var (setRead, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!setRead) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        var cap = PlatformSettings.Value(set, PlatformSettings.StorageMaxOpenUploads);
        var open = (await OpenRecordsAsync(account)).Where(r => r.Record.CompletedAt is null).ToList();
        var openSaid = open.Count == 0 ? string.Empty : $" Open uploads hold {open.Sum(r => r.Record.Bytes)} of those bytes: get-open-uploads lists them and abort-upload frees them.";
        if (open.Count >= cap)
            throw new InvalidPayloadException($"Upload: the account has {cap} uploads open, the most it may (storage.max_open_uploads). Complete or abort some (abort-upload) first.", new { field = "Upload", max_open_uploads = cap });
        var (used, _) = await UsageAsync(account, quota);
        if (used >= quota)
            throw new CommandRefusedException(QuotaExceeded, $"The account's storage is full: it holds {used} bytes of its {quota}. Delete objects (delete-objects), outputs (forget-job-output) or results set on orders (set-order-results with an empty Markdown; get-orders' results_bytes says which hold them) first, then upload.{openSaid}", new { field = "Bytes", used_bytes = used, quota_bytes = quota });
        var (read, held) = await storage.TryGetObjectAsync(account, key);
        if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        var left = quota - used + (held?.Bytes ?? 0);
        if (bytes > left)
            throw new InvalidPayloadException($"Bytes: {bytes} bytes is more than the {left} the account's quota leaves it. Delete objects first, or upload less.{openSaid}", new { field = "Bytes", open_uploads_bytes = open.Sum(r => r.Record.Bytes), quota_left_bytes = left });
        return urlSeconds;
    }

    private async Task CompleteUploadAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var upload = Text(data, "Upload")!;
        var record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(account, upload));
        if (record is null || record.Account != account || record.Kind != UploadRecord.ObjectKind)
            throw new InvalidPayloadException("Upload: no upload of this account with this id. request-upload opens one.", new { field = "Upload" });
        await FinishObjectAsync(request, data, account, upload, record);
    }

    /// <summary>An object's upload ends: read back, held to the quota, copied into place and recorded. Completing again is safe.</summary>
    private async Task FinishObjectAsync(CloudEventRequest request, JsonObject data, string account, string upload, UploadRecord record)
    {
        var stage = UploadRecord.StageKey(upload);
        var objectKey = ObjectKeys.Stored(account, record.Key);
        if (record.CompletedAt is null)
        {
            try
            {
                await EnsureOpenAsync(account);
                if (ObjectKeys.ModelResultsOf(record.Key) is var (order, folder)) await EnsureModelOfOutputAsync(account, order, folder, record.Bytes);
            }
            catch (InvalidPayloadException)
            {
                await DiscardAsync(account, upload, record);
                throw;
            }
            if (record.MultipartId is not null)
            {
                var parts = (data["Parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new UploadedPart((int)Whole(p, "Number"), Text(p, "ETag") ?? string.Empty)).ToList();
                if (parts.Count == 0)
                    throw new InvalidPayloadException("Parts: this upload is multipart; send every part's Number and the ETag its PUT answered.", new { field = "Parts" });
                var assembled = await objects.CompleteMultipartAsync(stage, record.MultipartId, parts);
                if (!assembled && await objects.SizeAsync(stage) is null && !await FinishedSinceAsync(account, upload))
                    throw new InvalidPayloadException("Upload: this multipart upload is no longer open (it was aborted or expired); request a new upload.", new { field = "Upload" });
            }
            var size = await objects.SizeAsync(stage);
            if (size is null)
            {
                if (!await FinishedSinceAsync(account, upload))
                    throw new InvalidPayloadException("Upload: nothing is stored under this upload yet. PUT the bytes to its URL first, then complete it.", new { field = "Upload" });
            }
            else
            {
                if (size != record.Bytes)
                {
                    await objects.DeleteAsync(stage);
                    throw new InvalidPayloadException($"Bytes: the upload holds {size} bytes and it declared {record.Bytes}; it was discarded and the stored object, if any, is untouched. Request a new upload with the size of the bytes you send.", new { field = "Bytes", stored_bytes = size, declared_bytes = record.Bytes });
                }
                var (quota, _, _) = await PlatformAsync();
                var (used, _) = await UsageAsync(account, quota, upload);
                var (readHeld, held) = await storage.TryGetObjectAsync(account, record.Key);
                if (!readHeld) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
                if (used - (held?.Bytes ?? 0) + record.Bytes > quota)
                {
                    await DiscardAsync(account, upload, record);
                    throw new CommandRefusedException(QuotaExceeded, $"The account's storage cannot hold {record.Bytes} more bytes within its {quota}; the upload was discarded. Delete objects, outputs or results set on orders first, then upload again.", new { field = "Bytes", quota_bytes = quota });
                }
                await WithinFinishWaitAsync(upload, async () =>
                {
                    await objects.CopyAsync(stage, objectKey, record.Bytes);
                    await objects.PutAsync(UploadRecord.KeyOf(account, upload), (record with { CompletedAt = DateTime.UtcNow }).ToJson());
                    await objects.DeleteAsync(stage);
                });
            }
        }
        var recorded = new JsonObject { ["TenantId"] = account, ["Key"] = record.Key, ["Bytes"] = record.Bytes, ["Upload"] = upload };
        if (record.KeepDays is { } keepDays) recorded["KeepDays"] = keepDays;
        await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-stored", recorded);
        if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, record.Key)) is (true, { } stored) && stored.Bytes == record.Bytes, Within))
            throw new PlatformUnavailableException("The object is stored but get-storage does not list it yet: read it in a moment; completing again is safe.");
    }

    /// <summary>Whether a move under way ended after this completion read its record: the move records it and then removes the stage, so a stage gone is not an upload never made.</summary>
    private async Task<bool> FinishedSinceAsync(string account, string upload) =>
        await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(account, upload)) is { CompletedAt: not null };

    /// <summary>
    /// Moves a stored object into place, which takes minutes for a large one and goes on past the wait: a client's wait is shorter, so
    /// the answer past <see cref="FinishWait"/> says to ask again, and asking again joins the move under way.
    /// </summary>
    private async Task WithinFinishWaitAsync(string upload, Func<Task> move)
    {
        var finishing = _finishing.GetOrAdd(upload, id => new Lazy<Task>(() => Task.Run(async () =>
        {
            try { await move(); }
            catch (Exception ex) { logger.LogWarning(ex, "An upload could not be moved into place"); throw; }
            finally { _finishing.TryRemove(id, out var _); }
        }))).Value;
        if (await Task.WhenAny(finishing, Task.Delay(FinishWait)) != finishing)
            throw new PlatformUnavailableException("The object is being finished, which takes minutes for a large one. Send this again in a minute, the same way, until it answers success: that is safe, and nothing needs uploading again.");
        await finishing;
    }

    private async Task DiscardAsync(string account, string upload, UploadRecord record)
    {
        if (record.MultipartId is not null && record.CompletedAt is null) await objects.AbortMultipartAsync(UploadRecord.StageKey(upload), record.MultipartId);
        await objects.DeleteAsync(UploadRecord.StageKey(upload));
        await objects.DeleteAsync(UploadRecord.KeyOf(account, upload));
    }

    private async Task AbortUploadAsync(JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var upload = Text(data, "Upload")!;
        var record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(account, upload));
        if (record is null || record.Account != account || record.Kind != UploadRecord.ObjectKind)
            throw new InvalidPayloadException("Upload: no open upload of this account with this id.", new { field = "Upload" });
        await DiscardAsync(account, upload, record);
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
            if (ObjectKeys.Refusal(key, "Key", modelResults: true) is { } refused) throw new InvalidPayloadException(refused, new { field = "Key" });
            var (read, held) = await storage.TryGetObjectAsync(account, key);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            if (held is null) throw new InvalidPayloadException($"Key: no object {key} is stored. get-storage lists them.", new { field = "Key" });
            targets = [held];
        }
        else
        {
            if (ObjectKeys.PrefixRefusal(prefix, "Prefix") is { } refused) throw new InvalidPayloadException(refused, new { field = "Prefix" });
            targets = await ListAllAsync(account, prefix);
            if (targets.Count == 0) throw new InvalidPayloadException($"Prefix: nothing is stored under {prefix}.", new { field = "Prefix" });
        }
        foreach (var target in targets)
        {
            await objects.DeleteAsync(ObjectKeys.Stored(account, target.Key));
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-deleted", new JsonObject { ["TenantId"] = account, ["Key"] = target.Key, ["Upload"] = target.Upload });
        }
        var last = targets[^1].Key;
        if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, last)) is (true, null), Within))
            throw new PlatformUnavailableException("The objects are deleted but get-storage lists them still: read it in a moment.");
    }

    public const int PageSize = 1000;

    private async Task<List<StoredObject>> ListAllAsync(string account, string? prefix)
    {
        var all = new List<StoredObject>();
        string? after = null;
        while (true)
        {
            var (read, page) = await storage.TryListObjectsAsync(account, prefix, after, PageSize);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            all.AddRange(page);
            if (page.Count < PageSize) return all;
            after = page[^1].Key;
        }
    }

    public async Task DeleteAccountStorageAsync(string account, CloudEventRequest request)
    {
        foreach (var target in await ListAllAsync(account, null))
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-deleted", new JsonObject { ["TenantId"] = account, ["Key"] = target.Key, ["Upload"] = target.Upload });
        await objects.DeletePrefixAsync(ObjectKeys.AccountPrefix(account));
        await objects.DeletePrefixAsync(UploadRecord.AccountPrefix(account));
        await objects.DeletePrefixAsync($"{UploadRecord.LandingsOpenPrefix}{account}/");
        await objects.DeletePrefixAsync($"{UploadRecord.LandingsDonePrefix}{account}/");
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
        if (order.Output == OutputStates.Forgotten) await ForgetModelResultsAsync(request, account, order.Id);
        if (order.Output != OutputStates.Stored)
            throw new InvalidPayloadException($"Order: its output is {order.Output}, so there is nothing to delete. get-job-output says which orders hold one.", new { field = "Order", state = order.Output });
        await ForgetModelResultsAsync(request, account, order.Id);
        if (order.OutputStore is null) await objects.DeleteAsync(ObjectKeys.OutputKey(order));
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "forget-job-output", new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = account });
        var forgotten = await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Forgotten }), Within);
        await ForgetModelResultsAsync(request, account, order.Id);
        if (!forgotten) throw new PlatformUnavailableException("The output is deleted but its order does not say so yet: read get-job-output in a moment.");
    }

    /// <summary>The results.md uploaded beside an output's models go with it, so none is left holding the quota for a model no longer listed (Windlet.Ui#276).</summary>
    private async Task ForgetModelResultsAsync(CloudEventRequest request, string account, string order)
    {
        foreach (var held in (await ListAllAsync(account, $"{ObjectKeys.OrdersPrefix}{order}/")).Where(o => ObjectKeys.ModelResultsOf(o.Key) is not null))
        {
            await objects.DeleteAsync(ObjectKeys.Stored(account, held.Key));
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-deleted", new JsonObject { ["TenantId"] = account, ["Key"] = held.Key, ["Upload"] = held.Upload });
        }
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>An ended order's results, set beside its output as results.md, read before the one its run wrote; empty clears them (Windlet.Ui#271).</summary>
    /// <summary>
    /// Results a person or their agent set on an ended order (Windlet.Ui#271): the Markdown is stored beside its output and the market records its
    /// bytes, which count in the account's storage; Markdown empty or left out clears them. They stay until cleared or the account closes.
    /// </summary>
    private async Task SetOrderResultsAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var order = await OrderOfAccountAsync(account, Text(data, "Order")!);
        if (order.Phase != OrderPhases.Ended)
            throw new InvalidPayloadException($"Order: it is {order.Phase}; results are set on an order that has ended.", new { field = "Order", phase = order.Phase });
        var key = ObjectKeys.ResultsKey(account, order.Id);
        if (Text(data, "Markdown") is not { } markdown)
        {
            await RecordResultsAsync(request, order, 0);
            await objects.DeleteAsync(key);
            return;
        }
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(markdown); }
        catch (System.Text.EncoderFallbackException) { throw new InvalidPayloadException("Markdown: text only, with no unpaired surrogate.", new { field = "Markdown" }); }
        if (bytes > ObjectKeys.ResultsMaxBytes)
            throw new InvalidPayloadException($"Markdown: at most 256 KiB ({ObjectKeys.ResultsMaxBytes} bytes) of UTF-8; this is {bytes}.", new { field = "Markdown", bytes });
        await EnsureOpenAsync(account);
        var (quota, _, _) = await PlatformAsync();
        var (used, _) = await UsageAsync(account, quota);
        var left = quota - used + (order.ResultsBytes ?? 0);
        if (bytes > left)
            throw new CommandRefusedException(QuotaExceeded, $"Markdown: {bytes} bytes is more than the {Math.Max(0, left)} the account's storage quota leaves it. Delete objects (delete-objects), outputs (forget-job-output) or results set on orders (set-order-results with an empty Markdown; get-orders' results_bytes says which hold them) first.", new { field = "Markdown", used_bytes = used, quota_bytes = quota });
        await objects.PutAsync(key, markdown);
        await RecordResultsAsync(request, order, bytes);
    }

    private async Task RecordResultsAsync(CloudEventRequest request, Order order, long bytes)
    {
        var before = order.ResultsSetAt;
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "record-order-results", new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Bytes"] = bytes });
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { } o) && (bytes == 0 ? o.ResultsSetAt is null : o.ResultsBytes == bytes && o.ResultsSetAt is { } at && at != before), Within))
            throw new PlatformUnavailableException("The results are stored but get-order-results does not show them yet: read it in a moment.");
    }

    // ── how long it is kept (Windlet.Ui#248) ──

    /// <summary>The longest set-expiry keeps an item ahead, as storage.keep_days's own bound.</summary>
    public const int ExpiryMostDays = 3650;
    public const string NotDue = "NOT_DUE";

    private async Task<StorageExpiry.Defaults> KeepDefaultsAsync(string account) =>
        await StorageExpiry.ReadAsync(accounts.TryGetPlatformSettingsAsync, () => accounts.TryGetTenantSettingsAsync(account)) ?? throw new PlatformUnavailableException("The platform's and the account's settings could not be read; try again in a moment.");

    /// <summary>One item's own value: Until a moment, deleted (kept until it is deleted) or default (the account's value again), on an object by Key or a stored output by Order.</summary>
    private async Task SetExpiryAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var (key, orderId) = (Text(data, "Key"), Text(data, "Order"));
        if ((key is null) == (orderId is null)) throw new InvalidPayloadException("Key: name either an object's Key or an Order whose output is stored, not both and not neither.", new { field = "Key" });
        var until = Text(data, "Until");
        int? days = null;
        DateTime? at = null;
        if (until == "deleted") days = 0;
        else if (until != "default")
        {
            if (!DateTime.TryParse(until, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                throw new InvalidPayloadException("Until: a moment such as 2027-03-01T12:00:00Z, or deleted to keep it until it is deleted, or default for the account's value.", new { field = "Until" });
            var now = DateTime.UtcNow;
            if (parsed <= now) throw new InvalidPayloadException("Until: a moment still to come. To delete it now, send delete-objects or forget-job-output.", new { field = "Until" });
            if (parsed > now.AddDays(ExpiryMostDays)) throw new InvalidPayloadException($"Until: at most {ExpiryMostDays} days ahead; deleted keeps it until it is deleted.", new { field = "Until" });
            at = new DateTime(parsed.Ticks - parsed.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        }
        var defaults = await KeepDefaultsAsync(account);
        (DateTime? At, string By) expiry;
        if (key is not null)
        {
            var (read, held) = await storage.TryGetObjectAsync(account, key);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            if (held is null) throw new InvalidPayloadException($"Key: no object {key} is stored. get-storage lists them.", new { field = "Key" });
            if (ObjectKeys.ModelResultsOf(key) is not null)
                throw new InvalidPayloadException($"Key: a model's {ObjectKeys.ResultsName} under {ObjectKeys.OrdersPrefix} is kept as long as its order's output and deleted with it; set the output's expiry with Order.", new { field = "Key" });
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "set-object-keep",
                new JsonObject { ["TenantId"] = account, ["Key"] = key, ["Upload"] = held.Upload, ["Days"] = days, ["Until"] = at?.ToString("O") });
            if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, key)) is (true, { } o) && (o.Upload != held.Upload || Same(o.KeepDays, o.KeepUntil, days, at)), Within))
                throw new PlatformUnavailableException("The expiry is set but get-storage does not say so yet: read it in a moment.");
            expiry = StorageExpiry.Of(held with { KeepDays = days, KeepUntil = at }, defaults);
        }
        else
        {
            var order = await OrderOfAccountAsync(account, orderId!);
            if (order.OutputStore is not null)
                throw new InvalidPayloadException("Order: its output is in the account's own store (Windlet.Ui#288), where the platform deletes nothing, so it has no expiry here; the store's own rules keep it.", new { field = "Order" });
            if (order.Output != OutputStates.Stored)
                throw new InvalidPayloadException($"Order: its output is {order.Output}; set-expiry changes a stored one. run-job's KeepDays says how long an order's output is kept before it is stored.", new { field = "Order", state = order.Output });
            await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "set-job-output-keep",
                new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = account, ["Days"] = days, ["Until"] = at?.ToString("O") });
            if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { } o) && (o.Output != OutputStates.Stored || Same(o.KeepDays, o.KeepUntil, days, at)), Within))
                throw new PlatformUnavailableException("The expiry is set but get-job-output does not say so yet: read it in a moment.");
            order.KeepDays = days;
            order.KeepUntil = at;
            expiry = StorageExpiry.OfOutput(order, defaults);
        }
        answers.PutPlain(request.Id, new JsonObject { ["expires_at"] = expiry.At?.ToString("O"), ["expiry"] = expiry.By });
    }

    /// <summary>
    /// name-model/1.0: a person's name for one file of an order's stored output, a model it trained (Windlet.Ui#252), or Name left out or blank to give it back
    /// the name made from its order. Since names moved to the model (Windlet.Ui#276) it names the file's folder, as name-model/2.0 does; the answer is the name
    /// get-storage now gives the file.
    /// </summary>
    private async Task NameFileAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var path = Text(data, "Path") ?? throw new InvalidPayloadException("Path: the file's path in the order's output, as get-storage's files list it.", new { field = "Path" });
        var name = NameOf(data, "Name left out or blank gives it back the name made from its order");
        var order = await OrderOfAccountAsync(account, Text(data, "Order")!);
        if (order.OutputState != OutputStates.Stored)
            throw new InvalidPayloadException($"Order: its output is {order.OutputState ?? "not stored"}; name-model names a file of a stored one.", new { field = "Order", state = order.OutputState });
        if (!ModelNames.Nameable(path))
            throw new InvalidPayloadException("Path: a file of the output by its relative path, with no backslash and no empty, . or .. part; this one cannot be named.", new { field = "Path" });
        if (order.OutputFiles.All(f => f.Path != path))
            throw new InvalidPayloadException($"Path: the output of order {order.Id} lists no file {path}. get-storage with files_named lists them.", new { field = "Path" });
        var folder = Models.FolderOf(path);
        var output = new StoredOutput(order.Id, order.OutputBytes ?? 0, order.OutputFiles, Image: order.Image, Args: order.Args, Inputs: order.Inputs, Names: order.OutputNames);
        var (shown, named) = await NameAsync(request, account, Models.OfOutput(order.Id, folder), order.Id, null, name,
            fact => Models.NameOf(output, folder, fact, Models.MarkersOf(catalogue), catalogue));
        answers.PutPlain(request.Id, new JsonObject { ["name"] = shown, ["named"] = named });
    }

    /// <summary>
    /// name-model/2.0 (Windlet.Ui#276): a person's name for one of the account's models by its prefix, as get-models lists it, trained here or uploaded, or
    /// Name left out or blank to give it back the name made for it. Recorded with its tags on the account's stream; the answer is the name get-models now gives it.
    /// </summary>
    private async Task NameModelAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var name = NameOf(data, "Name left out or blank gives it back the name made for it");
        var model = await ModelOfAccountAsync(account, data);
        Func<ModelFact?, (string, string)> shows = fact => Models.NameOfUpload(model.Model, fact);
        if (model.Order is { } id)
        {
            var order = await OrderOfAccountAsync(account, id);
            var output = new StoredOutput(order.Id, order.OutputBytes ?? 0, order.OutputFiles, Image: order.Image, Args: order.Args, Inputs: order.Inputs, Names: order.OutputNames);
            shows = fact => Models.NameOf(output, model.Folder, fact, Models.MarkersOf(catalogue), catalogue);
        }
        var (shown, named) = await NameAsync(request, account, model.Model, model.Anchor, model.AnchorKey, name, shows);
        answers.PutPlain(request.Id, new JsonObject { ["model"] = model.Model, ["name"] = shown, ["named"] = named });
    }

    private static string? NameOf(JsonObject data, string none)
    {
        if (data["Name"] is not JsonValue given || !given.TryGetValue<string>(out var raw) || raw.Trim().Length == 0) return null;
        return InputText.Sanitise(raw, ModelNames.NameMaxLength)
            ?? throw new InvalidPayloadException($"Name: at most {ModelNames.NameMaxLength} characters; {none}.", new { field = "Name" });
    }

    private async Task<(string Name, string Named)> NameAsync(CloudEventRequest request, string account, string model, string anchor, string? anchorKey, string? name, Func<ModelFact?, (string, string)> shows)
    {
        var held = await FactAsync(account, model, anchor);
        if (held is not { Named: true } || held.Name != name)
        {
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "set-model-name",
                new JsonObject { ["TenantId"] = account, ["Model"] = model, ["Anchor"] = anchor, ["AnchorKey"] = anchorKey, ["Name"] = name });
            if (!await Settle.UntilAsync(async () => await FactAsync(account, model, anchor) is { Named: true } f && f.Name == name, Within))
                throw new PlatformUnavailableException("The name is set but get-models does not say so yet: read it in a moment.");
        }
        return shows(new ModelFact(model, anchor, held?.Tags ?? [], name, true));
    }

    private async Task<ModelFact?> FactAsync(string account, string model, string anchor)
    {
        var (read, facts) = await storage.TryListModelFactsAsync(account, [model]);
        if (!read) throw new PlatformUnavailableException("The account's models could not be read; try again in a moment.");
        return facts.LastOrDefault(f => f.Model == model && f.Anchor == anchor);
    }

    private async Task<Models.Listed> ModelOfAccountAsync(string account, JsonObject data)
    {
        var prefix = Text(data, "Model");
        if (!Models.IsModel(prefix))
            throw new InvalidPayloadException("Model: a model's prefix as get-models lists it, ending in /, such as orders/<order>/peft-epoch-1/ or models/team/x/.", new { field = "Model" });
        await EnsureOpenAsync(account);
        var (read, model, cut) = await Models.FindAsync(account, prefix!, storage, await KeepDefaultsAsync(account), catalogue);
        if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        return model ?? throw new InvalidPayloadException($"Model: {Models.NoModel(prefix!, cut)}", new { field = "Model" });
    }

    /// <summary>
    /// tag-model and untag-model (Windlet.Ui#276): one tag added to or taken off one of the account's models, by its prefix as get-models lists it. Each is its own
    /// fact, so two sent at once both hold. A tag is lowercase, 1 to 32 characters, and a model holds at most 16, hidden aside. The answer is the model's tags.
    /// </summary>
    private async Task TagModelAsync(CloudEventRequest request, JsonObject data, bool add)
    {
        var account = Text(data, "TenantId")!;
        var tag = Text(data, "Tag");
        if (!Models.IsTag(tag)) throw new InvalidPayloadException($"Tag: {Models.TagRule}; key=value and key:value are not tags.", new { field = "Tag" });
        var model = await ModelOfAccountAsync(account, data);
        var held = (await FactAsync(account, model.Model, model.Anchor))?.Tags ?? [];
        if (add && tag != Models.HiddenTag && !held.Contains(tag!) && Models.Counted(held) >= Models.TagsMost)
            throw new InvalidPayloadException($"Tag: a model holds at most {Models.TagsMost} tags; untag-model takes one off first.", new { field = "Tag" });
        if (held.Contains(tag!) != add)
        {
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, add ? "add-model-tag" : "remove-model-tag",
                new JsonObject { ["TenantId"] = account, ["Model"] = model.Model, ["Anchor"] = model.Anchor, ["AnchorKey"] = model.AnchorKey, ["Tag"] = tag });
            if (!await Settle.UntilAsync(async () => ((await FactAsync(account, model.Model, model.Anchor))?.Tags ?? []) is var now && (now.Contains(tag!) == add || add && tag != Models.HiddenTag && Models.Counted(now) >= Models.TagsMost), Within))
                throw new PlatformUnavailableException("The tag is recorded but get-models does not say so yet: read it in a moment.");
            if (add && !((await FactAsync(account, model.Model, model.Anchor))?.Tags ?? []).Contains(tag!))
                throw new InvalidPayloadException($"Tag: a model holds at most {Models.TagsMost} tags, and another tag took the last place first; untag-model takes one off first.", new { field = "Tag" });
        }
        var tags = ((await FactAsync(account, model.Model, model.Anchor))?.Tags ?? []).Order(StringComparer.Ordinal).ToArray();
        answers.PutPlain(request.Id, new JsonObject { ["model"] = model.Model, ["tags"] = new JsonArray(tags.Select(t => (JsonNode)JsonValue.Create(t)).ToArray()) });
    }

    private static bool Same(int? days, DateTime? until, int? wantDays, DateTime? wantUntil) =>
        days == wantDays && (until is null) == (wantUntil is null) && (until is null || Math.Abs((until.Value - wantUntil!.Value).TotalSeconds) < 1);

    /// <summary>
    /// For expiry-pm: one item kept as long as it was to be is deleted, an object by Key or an order's stored output by Order. The edge reads
    /// again whether it is due, by its own reading, so a value changed since the process manager read it is never cut short: NOT_DUE says so.
    /// </summary>
    private async Task ExpireAsync(CloudEventRequest request, JsonObject data)
    {
        var account = Text(data, "TenantId")!;
        var (key, orderId) = (Text(data, "Key"), Text(data, "Order"));
        if ((key is null) == (orderId is null)) throw new InvalidPayloadException("Key: name either an object's Key or an Order, not both and not neither.", new { field = "Key" });
        var defaults = await KeepDefaultsAsync(account);
        var now = DateTime.UtcNow;
        if (key is not null)
        {
            var (read, held) = await storage.TryGetObjectAsync(account, key);
            if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
            if (held is null) return;
            var (at, _) = StorageExpiry.Of(held, defaults);
            if (at is null || at > now) throw new CommandRefusedException(NotDue, $"Key: {key} is kept {(at is null ? "until it is deleted" : $"until {at:O}")}; nothing expired.", new { field = "Key", expires_at = at });
            await objects.DeleteAsync(ObjectKeys.Stored(account, key));
            await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-object-deleted", new JsonObject { ["TenantId"] = account, ["Key"] = key, ["Upload"] = held.Upload });
            if (!await Settle.UntilAsync(async () => (await storage.TryGetObjectAsync(account, key)) is (true, var o) && o?.Upload != held.Upload, Within))
                throw new PlatformUnavailableException("The object is deleted but get-storage lists it still: read it in a moment.");
            return;
        }
        var order = await OrderOfAccountAsync(account, orderId!);
        if (order.Output == OutputStates.Forgotten)
        {
            await ForgetModelResultsAsync(request, account, order.Id);
            return;
        }
        if (order.Output != OutputStates.Stored)
            throw new InvalidPayloadException($"Order: its output is {order.Output}, so nothing is left to expire.", new { field = "Order", state = order.Output });
        if (order.OutputStore is not null)
            throw new CommandRefusedException(NotDue, "Order: its output is in the account's own store (Windlet.Ui#288), where the platform expires nothing.", new { field = "Order", expires_at = (DateTime?)null });
        var (due, _) = StorageExpiry.OfOutput(order, defaults);
        if (due is null || due > now) throw new CommandRefusedException(NotDue, $"Order: its output is kept {(due is null ? "until it is deleted" : $"until {due:O}")}; nothing expired.", new { field = "Order", expires_at = due });
        await ForgetModelResultsAsync(request, account, order.Id);
        await objects.DeleteAsync(ObjectKeys.OutputKey(order));
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "expire-job-output", new JsonObject
        {
            ["CorrelationId"] = order.Id, ["TenantId"] = account, ["Reason"] = StorageExpiry.Reason((order.OutputAt ?? order.EndedAt)!.Value, order.KeepDays, order.KeepUntil, defaults)
        });
        var forgotten = await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Forgotten }), Within);
        await ForgetModelResultsAsync(request, account, order.Id);
        if (!forgotten) throw new PlatformUnavailableException("The output is deleted but its order does not say so yet: read get-job-output in a moment.");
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

    // ── what a job lands ──

    /// <summary>
    /// For the node an order runs on: one presigned PUT for one file its job moved into /land, under the order's own prefix of the ordering
    /// account, with its size signed in (Windlet.Ui#108). The url stays with the node: it is on no event and in no log.
    /// </summary>
    private async Task BeginLandingAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        if (!order.Land) throw new InvalidPayloadException($"Order: {order.Id} did not ask to land its results.", new { field = "Order" });
        var name = Text(data, "Name");
        if (ObjectKeys.LandedNameRefusal(name, "Name") is { } refused) throw new InvalidPayloadException(refused, new { field = "Name" });
        var bytes = Whole(data, "Bytes");
        // An order's files all land where its first one did, so the order names one place for them whatever storage.own_store says since.
        // One listing and at most two records read, however many files the order has landed.
        var open = await objects.ListAsync(UploadRecord.OpenLandingsOf(order.AccountId, order.Id));
        var done = await objects.ListAsync(UploadRecord.DoneLandingsOf(order.AccountId, order.Id));
        var onPlatform = (await objects.ListAsync(ObjectKeys.Stored(order.AccountId, $"{ObjectKeys.LandedPrefix}{order.Id}/"))).Count;
        var landedHere = done.Select(l => l.Key[(l.Key.LastIndexOf('/') + 1)..]).ToHashSet(StringComparer.Ordinal);
        var anyRecord = done.Concat(open).Select(l => l.Key).FirstOrDefault();
        var firstStore = order.LandedStore ?? (anyRecord is null ? null : (await UploadRecord.ReadAsync(objects, anyRecord))?.Store);
        var store = firstStore is not null ? OwnStore.Parse(firstStore).Store
            : onPlatform > 0 || order.LandedCount > 0 || await LandingOpenOnPlatformAsync(order) ? null
            : await OwnStoreOfAsync(order.AccountId);
        OnItsNode(store, order, "Name", "file");
        var single = store?.SingleMaxBytes ?? SingleMaxBytes;
        if (bytes > single)
            throw new InvalidPayloadException($"Bytes: a file in /land is at most {single} bytes{(store is null ? "" : " in the account's own store")}; write a larger one to /output, which is stored when the job ends.", new { field = "Bytes" });
        var (_, _, outputSeconds) = await PlatformAsync();
        if (order.EndedAt is { } ended && DateTime.UtcNow - ended > TimeSpan.FromSeconds(outputSeconds))
            throw new InvalidPayloadException($"Order: the {outputSeconds} seconds a file has after the end are over.", new { field = "Order" });
        var (settingsRead, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        var most = PlatformSettings.Value(set, PlatformSettings.JobsLandedPerOrder);
        // The order's count is the fold's, a moment behind a fast job; each store holds each file before its completion answers, and a file deleted since still counted.
        // Only what landed counts, as on the platform's storage: a landing begun and not completed holds no slot, so its node may ask again.
        var landed = Math.Max(order.LandedCount, onPlatform + landedHere.Count);
        if (landed >= most)
            throw new InvalidPayloadException($"Name: this order has landed {landed} files, the most it may (jobs.landed_per_order). Write the rest to /output.", new { field = "Name" });
        var key = ObjectKeys.Landed(order.Id, name!);
        var (read, held) = await storage.TryGetObjectAsync(order.AccountId, key);
        if (!read) throw new PlatformUnavailableException("The account's storage could not be read; try again in a moment.");
        if (held is not null || landedHere.Contains(UploadRecord.LandingId(order.Id, name!)))
            throw new InvalidPayloadException($"Name: {name} has landed already; a landed file is never replaced. Give the new one another name.", new { field = "Name" });
        if (store is not null)
        {
            // As storage.max_open_uploads bounds the platform's open uploads, it bounds the landings an order has begun in the team's store and not completed; the sweep removes one left past Storage:AbortAfterHours.
            var cap = PlatformSettings.Value(set, PlatformSettings.StorageMaxOpenUploads);
            var landingId = UploadRecord.LandingId(order.Id, name!);
            var begun = open.Count(l => !l.Key.EndsWith("/" + landingId, StringComparison.Ordinal));
            if (begun >= cap)
                throw new InvalidPayloadException($"Name: this order has {cap} files begun and not completed in the account's own store, the most it may (storage.max_open_uploads). Complete those first.", new { field = "Name", max_open_uploads = cap });
            await BeginLandingInStoreAsync(request, order, name!, bytes, store);
            return;
        }
        await EnsureOpenAsync(order.AccountId);
        // A node asks again for a file whose last try failed: that try holds no room and no open upload any more, since only the node ever knew its id.
        foreach (var (id, earlier) in await OpenRecordsAsync(order.AccountId))
            if (earlier.CompletedAt is null && earlier.Order == order.Id && earlier.Key == key) await DiscardAsync(order.AccountId, id, earlier);
        var urlSeconds = await RoomForAsync(order.AccountId, key, bytes);
        var upload = UploadRecord.NewId();
        var expires = TimeSpan.FromSeconds(urlSeconds);
        await objects.PutAsync(UploadRecord.KeyOf(order.AccountId, upload), new UploadRecord(order.AccountId, key, bytes, null, 0, UploadRecord.ObjectKind, order.Id, DateTime.UtcNow, KeepDays: order.KeepDays).ToJson());
        answers.PutPlain(request.Id, new JsonObject { ["upload"] = upload, ["url"] = objects.PresignPut(UploadRecord.StageKey(upload), expires, bytes), ["expires_at"] = (DateTime.UtcNow + expires).ToString("O") });
    }

    /// <summary>
    /// A file of /land for an account with its own store (Windlet.Ui#288): the node writes it there with a key the platform never holds, so the
    /// platform takes no room, signs nothing and reads nothing back. The order's landings are kept as records, so the count and a name that
    /// landed already are held to without reading the team's store.
    /// </summary>
    private async Task BeginLandingInStoreAsync(CloudEventRequest request, Order order, string name, long bytes, OwnStore store)
    {
        var upload = UploadRecord.LandingId(order.Id, name);
        await EnsureOpenAsync(order.AccountId);
        var key = store.LandedKey(order.Id, name);
        await objects.PutAsync(UploadRecord.KeyOfLanding(order.AccountId, order.Id, upload), new UploadRecord(order.AccountId, key, bytes, null, 0, UploadRecord.LandedKind, order.Id, DateTime.UtcNow, Store: store.Url).ToJson());
        answers.PutPlain(request.Id, new JsonObject { ["upload"] = upload, ["store"] = new JsonObject { ["url"] = store.Url, ["key"] = key } });
    }

    /// <summary>The file is uploaded: read back and held to its size as any object, then told to the order. The same completion twice stores and tells once.</summary>
    private async Task CompleteLandingAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        var upload = Text(data, "Upload")!;
        var landedKey = UploadRecord.KeyOfLanded(order.AccountId, order.Id, upload);
        var landing = await UploadRecord.ReadAsync(objects, landedKey);
        if (landing is null && await UploadRecord.ReadAsync(objects, UploadRecord.KeyOfLanding(order.AccountId, order.Id, upload)) is { Kind: UploadRecord.LandedKind } begun && begun.Order == order.Id)
        {
            landing = begun with { CompletedAt = DateTime.UtcNow, Sha256 = Text(data, "Sha256") };
            await objects.PutAsync(landedKey, landing.ToJson());
            await objects.DeleteAsync(UploadRecord.KeyOfLanding(order.AccountId, order.Id, upload));
        }
        if (landing is { Kind: UploadRecord.LandedKind, Store: { } inStore } && landing.Order == order.Id)
        {
            var sha256 = landing.Sha256 ?? Text(data, "Sha256")!;
            await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "land-job-result", new JsonObject
            {
                ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Name"] = landing.Key[(landing.Key.LastIndexOf('/') + 1)..], ["Bytes"] = landing.Bytes, ["Sha256"] = sha256, ["Store"] = inStore
            });
            return;
        }
        var record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(order.AccountId, upload));
        if (record is null || record.Kind != UploadRecord.ObjectKind || record.Order != order.Id || !record.Key.StartsWith($"{ObjectKeys.LandedPrefix}{order.Id}/", StringComparison.Ordinal))
            throw new InvalidPayloadException("Upload: no landing of this order with this id. begin-job-landing opens one.", new { field = "Upload" });
        await FinishObjectAsync(request, data, order.AccountId, upload, record);
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "land-job-result", new JsonObject
        {
            ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Name"] = record.Key[(record.Key.LastIndexOf('/') + 1)..], ["Bytes"] = record.Bytes, ["Sha256"] = Text(data, "Sha256")
        });
    }

    private async Task BeginOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await WaitPendingAsync(await OrderForCallerAsync(data));
        var (_, _, outputSeconds) = await PlatformAsync();
        if (order.Output != OutputStates.Pending)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; only an order that started and ended, whose output is pending, takes an upload.", new { field = "Order", state = order.Output });
        if (order.EndedAt is { } ended && DateTime.UtcNow - ended > TimeSpan.FromSeconds(outputSeconds))
            throw new InvalidPayloadException($"Order: the {outputSeconds} seconds the output has after the end are over; market-pm fails it.", new { field = "Order" });
        var recordKey = UploadRecord.KeyOfOutput(order.AccountId, order.Id);
        if (await UploadRecord.ReadAsync(objects, recordKey) is { MultipartId: { } earlier, CompletedAt: null } open)
            await objects.AbortMultipartAsync(ObjectKeys.Stored(open.Account, open.Key), earlier);
        var archive = Text(data, "Archive") ?? ObjectKeys.ArchiveName;
        var partBytes = PartBytesFor(order.DiskBytes ?? 1024 * OneGiB);
        if (await OwnStoreOfAsync(order.AccountId) is { } store)
        {
            OnItsNode(store, order, "Order", "output");
            var key = store.OutputKey(order.Id, archive);
            await objects.PutAsync(recordKey, new UploadRecord(order.AccountId, key, order.DiskBytes ?? 0, null, partBytes, UploadRecord.OutputKind, order.Id, DateTime.UtcNow, Store: store.Url).ToJson());
            answers.PutPlain(request.Id, new JsonObject { ["store"] = new JsonObject { ["url"] = store.Url, ["key"] = key }, ["part_bytes"] = partBytes, ["output_seconds"] = outputSeconds });
            return;
        }
        var multipart = await objects.CreateMultipartAsync(ObjectKeys.OutputKey(order.AccountId, order.Id, archive));
        await objects.PutAsync(recordKey, new UploadRecord(order.AccountId, $"{ObjectKeys.OrdersPrefix}{order.Id}/{archive}", order.DiskBytes ?? 0, multipart, partBytes, UploadRecord.OutputKind, order.Id, DateTime.UtcNow).ToJson());
        answers.PutPlain(request.Id, new JsonObject { ["upload"] = multipart, ["part_bytes"] = partBytes, ["output_seconds"] = outputSeconds });
    }

    /// <summary>
    /// A store on a node's own disk (Windlet.Ui#288) is written by that node only: an order that ran on another (the setting changed while it ran,
    /// or it was taken before) is refused, so its files never go where the account did not say.
    /// </summary>
    private static void OnItsNode(OwnStore? store, Order order, string field, string what)
    {
        if (store is { Kind: OwnStore.Local } local && (order.Node != local.Node || order.NodeTenantId != order.AccountId))
            throw new InvalidPayloadException($"{field}: the account's store is {local.Url}, on node {local.Node}'s own disk, and order {order.Id} runs on {order.Node ?? "no node"}, so its {what} is not written there. "
                + "Orders taken while storage.own_store names that store run on that node.", new { field, node = local.Node });
    }

    /// <summary>The account's own store its outputs go to (Windlet.Ui#288), or null for the platform's; a settings read that fails refuses, never the platform's store in its place.</summary>
    private async Task<OwnStore?> OwnStoreOfAsync(string account) =>
        await accounts.TryGetTenantSettingsAsync(account) is (true, var set)
            ? TenantSettings.StoreOf(set)
            : throw new PlatformUnavailableException("The account's settings could not be read, so where its files go is not known: ask again in a moment.");

    private async Task CompleteOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        var recordKey = UploadRecord.KeyOfOutput(order.AccountId, order.Id);
        var record = await UploadRecord.ReadAsync(objects, recordKey);
        if (order.Output == OutputStates.Stored && record?.CompletedAt is not null) return;
        if (record is null || record.Kind != UploadRecord.OutputKind || record.Account != order.AccountId)
            throw new InvalidPayloadException("Order: no output upload is open for this order. begin-job-output opens one.", new { field = "Order" });
        if (order.Output != OutputStates.Pending && record.CompletedAt is null)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; it takes no completion.", new { field = "Order", state = order.Output });
        var toldOwn = Text(data, "Store") == "own";
        if (toldOwn != record.Store is not null)
            throw new InvalidPayloadException(record.Store is not null
                ? "Store: this order's output goes to the account's own store, which begin-job-output named: send Store own with the archive's Bytes and Sha256, and no Parts."
                : "Store: this order's output goes to the platform's storage: send the Parts its PUTs answered, and no Store.", new { field = "Store" });
        if (record.Store is not null)
        {
            await CompleteOwnOutputAsync(request, data, order, record, recordKey);
            return;
        }
        var objectKey = ObjectKeys.Stored(record.Account, record.Key);
        var listed = (data["Files"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var files = new JsonArray(listed.Select(f =>
        {
            var file = new JsonObject { ["Path"] = Text(f, "Path"), ["Bytes"] = Whole(f, "Bytes") };
            if (f["Offset"] is not null) file["Offset"] = Whole(f, "Offset");
            return (JsonNode)file;
        }).ToArray());
        var truncated = data["FilesTruncated"] is JsonValue t && t.TryGetValue<bool>(out var cut) && cut;
        var seconds = (int)Whole(data, "Seconds");
        var plain = record.Key.EndsWith($"/{ObjectKeys.PlainArchiveName}", StringComparison.Ordinal);
        long size;
        if (record.CompletedAt is null)
        {
            if (listed.FirstOrDefault(f => f.ContainsKey("Offset") != plain) is { } unplaced)
                throw new InvalidPayloadException(plain
                    ? $"Files: '{Text(unplaced, "Path")}' has no Offset; an output.tar names where each file's bytes begin."
                    : $"Files: '{Text(unplaced, "Path")}' has an Offset, which an output.tar.gz has none of; begin-job-output with Archive output.tar for a plain archive.", new { field = "Files" });
            var parts = (data["Parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new UploadedPart((int)Whole(p, "Number"), Text(p, "ETag") ?? string.Empty)).ToList();
            if (parts.Count == 0) throw new InvalidPayloadException("Parts: send every part's Number and the ETag its PUT answered.", new { field = "Parts" });
            var assembled = await objects.CompleteMultipartAsync(objectKey, record.MultipartId!, parts);
            size = await objects.SizeAsync(objectKey) ?? throw new InvalidPayloadException(assembled ? "Order: nothing is stored under this order's output yet; PUT the parts first." : "Order: this output upload is no longer open (it was aborted or replaced); begin-job-output opens a new one.", new { field = "Parts" });
            if (order.DiskBytes is { } disk && size > disk)
            {
                await objects.DeleteAsync(objectKey);
                await objects.DeleteAsync(recordKey);
                await FailAsync(request, order, "its output was larger than its disk");
                return;
            }
            if (listed.Any(f => f.ContainsKey("Offset") && (Whole(f, "Offset") > size || Whole(f, "Bytes") > size - Whole(f, "Offset"))))
            {
                await objects.DeleteAsync(objectKey);
                await objects.DeleteAsync(recordKey);
                await FailAsync(request, order, "its listing named bytes past the end of its archive");
                return;
            }
            await objects.PutAsync(recordKey, (record with { CompletedAt = DateTime.UtcNow, Bytes = size, FilesJson = files.ToJsonString(), FilesTruncated = truncated, Seconds = seconds }).ToJson());
        }
        else size = record.Bytes;
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "store-job-output", StoreOutput(order, record, size, record.CompletedAt is null ? files : JsonNode.Parse(record.FilesJson ?? "[]")!, truncated, seconds));
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Stored }), Within))
            throw new PlatformUnavailableException("The output is stored but its order does not say so yet: read get-job-output in a moment; completing again is safe.");
    }

    /// <summary>
    /// An output the node wrote to the account's own store (Windlet.Ui#288): the platform cannot read it there, so its size, its hash and
    /// its listing are the node's word, held to the order's disk and to the archive's own size, and the market records it with the store.
    /// </summary>
    private async Task CompleteOwnOutputAsync(CloudEventRequest request, JsonObject data, Order order, UploadRecord record, string recordKey)
    {
        if (record.CompletedAt is null)
        {
            var bytes = Whole(data, "Bytes");
            var sha256 = Text(data, "Sha256")!.ToLowerInvariant();
            var listed = (data["Files"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var plain = record.Key.EndsWith($"/{ObjectKeys.PlainArchiveName}", StringComparison.Ordinal);
            if (listed.FirstOrDefault(f => f.ContainsKey("Offset") != plain) is { } unplaced)
                throw new InvalidPayloadException(plain
                    ? $"Files: '{Text(unplaced, "Path")}' has no Offset; an output.tar names where each file's bytes begin."
                    : $"Files: '{Text(unplaced, "Path")}' has an Offset, which an output.tar.gz has none of.", new { field = "Files" });
            if (order.DiskBytes is { } disk && bytes > disk)
            {
                await FailAsync(request, order, "its output was larger than its disk");
                return;
            }
            if (listed.Any(f => f.ContainsKey("Offset") && (Whole(f, "Offset") > bytes || Whole(f, "Bytes") > bytes - Whole(f, "Offset"))))
            {
                await FailAsync(request, order, "its listing named bytes past the end of its archive");
                return;
            }
            var files = new JsonArray(listed.Select(f =>
            {
                var file = new JsonObject { ["Path"] = Text(f, "Path"), ["Bytes"] = Whole(f, "Bytes") };
                if (f["Offset"] is not null) file["Offset"] = Whole(f, "Offset");
                return (JsonNode)file;
            }).ToArray());
            var truncated = data["FilesTruncated"] is JsonValue t && t.TryGetValue<bool>(out var cut) && cut;
            record = record with { CompletedAt = DateTime.UtcNow, Bytes = bytes, Sha256 = sha256, FilesJson = files.ToJsonString(), FilesTruncated = truncated, Seconds = (int)Whole(data, "Seconds") };
            await objects.PutAsync(recordKey, record.ToJson());
        }
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "store-job-output", StoreOutput(order, record, record.Bytes, JsonNode.Parse(record.FilesJson ?? "[]")!, record.FilesTruncated, record.Seconds));
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Stored }), Within))
            throw new PlatformUnavailableException("The output is recorded but its order does not say so yet: read get-job-output in a moment; completing again is safe.");
    }

    private async Task FailOutputAsync(CloudEventRequest request, JsonObject data)
    {
        var order = await OrderForCallerAsync(data);
        var reason = Text(data, "Reason")!;
        var recordKey = UploadRecord.KeyOfOutput(order.AccountId, order.Id);
        if (await UploadRecord.ReadAsync(objects, recordKey) is { Kind: UploadRecord.OutputKind, CompletedAt: not null } completed)
        {
            var archive = ObjectKeys.Stored(completed.Account, completed.Key);
            if (order.Output == OutputStates.Stored) return;
            if (completed.Store is not null && order.Output != OutputStates.Pending)
            {
                await objects.DeleteAsync(recordKey);
                return;
            }
            if (order.Output == OutputStates.Pending)
            {
                await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "store-job-output", StoreOutput(order, completed, completed.Bytes, JsonNode.Parse(completed.FilesJson ?? "[]")!, completed.FilesTruncated, completed.Seconds));
                await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { } o) && o.Output != OutputStates.Pending, Within);
                if ((await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Stored })) return;
                if ((await market.TryGetOrderAsync(order.Id)) is not (true, { OutputState: OutputStates.Failed }))
                    throw new PlatformUnavailableException("The output exists and is being recorded as stored: read get-job-output in a moment.");
            }
            if (completed.Store is null) await objects.DeleteAsync(archive);
            return;
        }
        if (order.Output == OutputStates.Failed && order.OutputReason == reason) return;
        if (order.Output != OutputStates.Pending)
            throw new InvalidPayloadException($"Order: its output is {order.Output}; only a pending output fails.", new { field = "Order", state = order.Output });
        await FailAsync(request, order, reason);
    }

    /// <summary>
    /// What the market is told of a stored output: its bytes, the node's listing and, for an archive other than an output.tar.gz,
    /// its name, so the market records where each file begins (Windlet.Ui#247).
    /// </summary>
    private static JsonObject StoreOutput(Order order, UploadRecord record, long bytes, JsonNode files, bool truncated, int seconds)
    {
        var told = new JsonObject
        {
            ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Bytes"] = bytes, ["Files"] = files.DeepClone(), ["FilesTruncated"] = truncated, ["Seconds"] = seconds
        };
        var archive = record.Key[(record.Key.LastIndexOf('/') + 1)..];
        if (archive != ObjectKeys.ArchiveName || record.Store is not null) told["Archive"] = archive;
        if (record.Store is { } store)
        {
            told["Store"] = store;
            told["Sha256"] = record.Sha256;
        }
        return told;
    }

    private async Task FailAsync(CloudEventRequest request, Order order, string reason)
    {
        var recordKey = UploadRecord.KeyOfOutput(order.AccountId, order.Id);
        if (await UploadRecord.ReadAsync(objects, recordKey) is { CompletedAt: null } record)
        {
            if (record.MultipartId is not null) await objects.AbortMultipartAsync(ObjectKeys.Stored(record.Account, record.Key), record.MultipartId);
            await objects.DeleteAsync(recordKey);
            if (record.Store is null) await objects.DeleteAsync(ObjectKeys.Stored(record.Account, record.Key));
        }
        await SendAsync(request, AccountingCommands.Source, settings.AccountingQueue, "record-output-failure", new JsonObject { ["TenantId"] = order.AccountId, ["Order"] = order.Id, ["Reason"] = reason });
        await SendAsync(request, MarketCommands.Source, settings.MarketQueue, "fail-job-output", new JsonObject { ["CorrelationId"] = order.Id, ["TenantId"] = order.AccountId, ["Reason"] = reason });
        if (!await Settle.UntilAsync(async () => (await market.TryGetOrderAsync(order.Id)) is (true, { OutputState: OutputStates.Failed }), Within))
            throw new PlatformUnavailableException("The failure is recorded but its order does not say so yet: read get-job-output in a moment.");
    }
}
