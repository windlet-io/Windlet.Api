using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Storage;

public sealed class UploadSweeper(IObjectStore objects, IAccountStore accounts, AppSettings settings, TimeProvider clock, ILogger<UploadSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Storage.Enabled) return;
        if (settings.Storage.CreateBucket)
            try { await objects.EnsureBucketAsync(stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "The bucket could not be created"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SweepAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogError(ex, "The sweep of open uploads failed; it runs again"); }
            try { await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, settings.Storage.SweepMinutes)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static readonly TimeSpan StageMargin = TimeSpan.FromMinutes(5);

    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - TimeSpan.FromHours(Math.Max(1, settings.Storage.AbortAfterHours));
        var (read, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!read) return 0;
        var outputWindow = TimeSpan.FromSeconds(Windlet.Services.Platform.PlatformSettings.Value(set, Windlet.Services.Platform.PlatformSettings.StorageOutputSeconds));
        var swept = 0;
        var urlWindow = TimeSpan.FromSeconds(Windlet.Services.Platform.PlatformSettings.Value(set, Windlet.Services.Platform.PlatformSettings.StorageUrlSeconds)) + StageMargin;
        var records = await objects.ListAsync(UploadRecord.Prefix, ct);
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in records)
            if (await UploadRecord.ReadAsync(objects, item.Key, ct) is { Kind: UploadRecord.ObjectKind, CompletedAt: null })
                open.Add(item.Key[(item.Key.LastIndexOf('/') + 1)..]);
        foreach (var staged in await objects.ListAsync(UploadRecord.StagePrefix, ct))
            if (staged.LastModified < now - urlWindow && !open.Contains(staged.Key[(staged.Key.LastIndexOf('/') + 1)..]))
            {
                await objects.DeleteAsync(staged.Key, ct);
                swept++;
            }
        foreach (var item in records)
        {
            var record = await UploadRecord.ReadAsync(objects, item.Key, ct);
            var due = record is { Kind: UploadRecord.OutputKind } ? record.CreatedAt + outputWindow < now : item.LastModified <= cutoff;
            if (!due) continue;
            if (record is { MultipartId: { } multipart, CompletedAt: null })
                await objects.AbortMultipartAsync(record.Kind == UploadRecord.OutputKind ? ObjectKeys.Stored(record.Account, record.Key) : UploadRecord.StageKey(item.Key[(item.Key.LastIndexOf('/') + 1)..]), multipart, ct);
            if (record is { Kind: UploadRecord.ObjectKind, CompletedAt: null })
                await objects.DeleteAsync(UploadRecord.StageKey(item.Key[(item.Key.LastIndexOf('/') + 1)..]), ct);
            await objects.DeleteAsync(item.Key, ct);
            swept++;
        }
        foreach (var item in await objects.ListAsync(UploadRecord.LandedRecordsPrefix, ct))
            if (item.Key.Contains("/open/", StringComparison.Ordinal) && item.LastModified <= cutoff)
            {
                await objects.DeleteAsync(item.Key, ct);
                swept++;
            }
        return swept;
    }
}
