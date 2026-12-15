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

    public async Task<(bool Success, long OrderBytes)> TryGetOrderBytesAsync(string tenantId)
    {
        var (read, orders) = await market.TryGetOrdersAsync(tenantId, null, false, int.MaxValue);
        return (Readable && read, orders.Where(o => o.OutputState == OutputStates.Stored && o.OutputStore is null).Sum(o => o.OutputBytes ?? 0) + orders.Sum(o => o.ResultsBytes ?? 0));
    }

    public async Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit)
    {
        var (read, orders) = await market.TryGetOrdersAsync(tenantId, null, false, int.MaxValue);
        return (Readable && read, orders.Where(o => o.OutputState == OutputStates.Stored && o.OutputStore is null).Take(Math.Clamp(limit, 1, Windlet.DataReader.Elastic.ElasticStorageStore.Window))
            .Select(o => new StoredOutput(o.Id, o.OutputBytes ?? 0, o.OutputFiles, o.OutputFilesTruncated || o.OutputFiles.Count < o.OutputFileCount, o.OutputAt, o.KeepDays, o.KeepUntil, o.Image, o.Args, o.Inputs, o.OutputNames, o.ResultsSetAt)).ToList());
    }

    public List<int> FactsAsked { get; } = [];

    public Task<(bool Success, IReadOnlyList<ModelFact> Facts)> TryListModelFactsAsync(string tenantId, IReadOnlyCollection<string> models)
    {
        lock (FactsAsked) FactsAsked.Add(models.Count);
        return Task.FromResult<(bool, IReadOnlyList<ModelFact>)>((Readable, accounting.ModelFactsOf(tenantId).Where(f => models.Contains(f.Model)).ToList()));
    }

    public async Task<(bool Success, IReadOnlyList<KeptItem> Items)> TryListKeptAsync(bool everything, IReadOnlyCollection<string> keeping, IReadOnlyCollection<string> keepingNothing, int most)
    {
        bool Kept(string account, int? days, DateTime? until) =>
            until is not null || days > 0 || days is null && (everything ? !keepingNothing.Contains(account) : keeping.Contains(account));
        var objects = accounting.AllObjects().Where(o => Kept(o.Account, o.Object.KeepDays, o.Object.KeepUntil)).Take(most)
            .Select(o => new KeptItem(o.Account, o.Object.Key, null, o.Object.Upload, o.Object.StoredAt, o.Object.KeepDays, o.Object.KeepUntil));
        var outputs = market.AllOrders().Where(o => o.OutputState == OutputStates.Stored && Kept(o.AccountId, o.KeepDays, o.KeepUntil)).Take(most)
            .Select(o => new KeptItem(o.AccountId, null, o.Id, string.Empty, o.OutputAt ?? o.EndedAt ?? DateTime.UtcNow, o.KeepDays, o.KeepUntil));
        await Task.CompletedTask;
        return (Readable, objects.Concat(outputs).ToList());
    }

    public Task<(bool Success, IReadOnlyDictionary<string, string> Values)> TryGetAccountValuesAsync(string setting) =>
        Task.FromResult<(bool, IReadOnlyDictionary<string, string>)>((Readable, accounting.AccountValuesOf(setting)));
}
