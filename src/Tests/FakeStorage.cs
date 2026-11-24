using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Tests;

public sealed class FakeStorage(FakeAccounting accounting, FakeMarket market) : IStorageStore
{
    public bool Readable { get; set; } = true;

    public Task<(bool Success, IReadOnlyList<StoredObject> Objects)> TryListObjectsAsync(string tenantId, string? prefix, string? after, int limit) =>
        Task.FromResult<(bool, IReadOnlyList<StoredObject>)>((Readable, accounting.ObjectsOf(tenantId)
            .Where(o => (prefix is null || o.Key.StartsWith(prefix, StringComparison.Ordinal)) && (after is null || string.CompareOrdinal(o.Key, after) > 0)).Take(limit).ToList()));

    public Task<(bool Success, StoredObject? Object)> TryGetObjectAsync(string tenantId, string key) =>
        Task.FromResult((Readable, accounting.ObjectsOf(tenantId).FirstOrDefault(o => o.Key == key)));

    public Task<(bool Success, long ObjectBytes)> TryGetObjectBytesAsync(string tenantId) =>
        Task.FromResult((Readable, accounting.ObjectsOf(tenantId).Sum(o => o.Bytes)));

    public async Task<(bool Success, long OutputBytes)> TryGetOutputBytesAsync(string tenantId)
    {
        var (read, orders) = await market.TryGetOrdersAsync(tenantId, null, false, int.MaxValue);
        return (Readable && read, orders.Where(o => o.OutputState == OutputStates.Stored).Sum(o => o.OutputBytes ?? 0));
    }

    public async Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit)
    {
        var (read, orders) = await market.TryGetOrdersAsync(tenantId, null, false, int.MaxValue);
        return (Readable && read, orders.Where(o => o.OutputState == OutputStates.Stored).Take(limit)
            .Select(o => new StoredOutput(o.Id, o.OutputBytes ?? 0, o.OutputFiles, o.OutputFilesTruncated || o.OutputFiles.Count < o.OutputFileCount)).ToList());
    }
}
