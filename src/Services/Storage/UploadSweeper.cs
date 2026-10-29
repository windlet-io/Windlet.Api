using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Storage;

public sealed class UploadSweeper(IObjectStore objects, AppSettings settings, TimeProvider clock, ILogger<UploadSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Storage.Enabled) return;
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
        var cutoff = clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(Math.Max(1, settings.Storage.AbortAfterHours));
        var swept = 0;
        foreach (var item in await objects.ListAsync(UploadRecord.Prefix, ct))
        {
            if (item.LastModified > cutoff) continue;
            var record = await UploadRecord.ReadAsync(objects, item.Key, ct);
            if (record is { MultipartId: { } multipart, CompletedAt: null })
                await objects.AbortMultipartAsync(ObjectKeys.Stored(record.Account, record.Key), multipart, ct);
            await objects.DeleteAsync(item.Key, ct);
            swept++;
        }
        return swept;
    }
}
