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

    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - TimeSpan.FromHours(Math.Max(1, settings.Storage.AbortAfterHours));
        var (read, set) = await accounts.TryGetPlatformSettingsAsync();
        if (!read) return 0;
        var outputWindow = TimeSpan.FromSeconds(Windlet.Services.Platform.PlatformSettings.Value(set, Windlet.Services.Platform.PlatformSettings.StorageOutputSeconds));
        var swept = 0;
        foreach (var item in await objects.ListAsync(UploadRecord.Prefix, ct))
        {
            var record = await UploadRecord.ReadAsync(objects, item.Key, ct);
            var due = record is { Kind: UploadRecord.OutputKind } ? record.CreatedAt + outputWindow < now : item.LastModified <= cutoff;
            if (!due) continue;
            if (record is { MultipartId: { } multipart, CompletedAt: null })
                await objects.AbortMultipartAsync(record.Kind == UploadRecord.OutputKind ? ObjectKeys.OutputKey(record.Account, record.Order!) : UploadRecord.StageKey(item.Key[(item.Key.LastIndexOf('/') + 1)..]), multipart, ct);
            if (record is { Kind: UploadRecord.ObjectKind, CompletedAt: null })
                await objects.DeleteAsync(UploadRecord.StageKey(item.Key[(item.Key.LastIndexOf('/') + 1)..]), ct);
            await objects.DeleteAsync(item.Key, ct);
            swept++;
        }
        return swept;
    }
}
