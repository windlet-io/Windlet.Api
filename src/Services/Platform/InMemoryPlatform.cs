using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The platform's state in this host's memory: accounts with their keys and nodes, agent registrations, orders. One lock
/// guards it all; the commands write under it, the market advances it under it, the queries read a snapshot under it, and
/// the read seam hands out answers computed under it, never a live object. It is the spike's stand-in for the components and
/// projections behind a real platform, behind the same read seam (<see cref="IDataReader"/>) and the same event seam
/// (<see cref="AccountEventLog"/>).
/// </summary>
public sealed class InMemoryPlatform : IDataReader
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);
    private readonly List<Order> _ordersInOrder = [];

    public InMemoryPlatform(AppSettings settings, AccountEventLog events, Menu? menu = null)
    {
        Settings = settings;
        Events = events;
        Menu = menu ?? Menu.Load(Path.IsPathRooted(settings.Fake.MenuPath) ? settings.Fake.MenuPath : Path.Combine(AppContext.BaseDirectory, settings.Fake.MenuPath));
    }

    public AppSettings Settings { get; }
    public AccountEventLog Events { get; }
    public Menu Menu { get; }

    /// <summary>Runs <paramref name="read"/> under the platform's lock. Never await inside it.</summary>
    public T Locked<T>(Func<T> read) { lock (_gate) return read(); }
    public void Locked(Action write) { lock (_gate) write(); }

    // ── accounts ──

    public Account? Account(string id) => _accounts.GetValueOrDefault(id);

    public Account EnsureAccount(string id, string? email, DateTime now)
    {
        if (_accounts.TryGetValue(id, out var account))
        {
            if (email is { Length: > 0 } && string.IsNullOrEmpty(account.Email)) account.Email = email;
            return account;
        }
        return _accounts[id] = new Account { Id = id, Email = email, CreatedAt = now };
    }

    public IEnumerable<Account> Accounts() => _accounts.Values;

    /// <summary>Every node of every account: the platform's sources.</summary>
    public IEnumerable<NodeRecord> Nodes() => _accounts.Values.SelectMany(a => a.Nodes);

    public NodeRecord? Node(string accountId, string name) =>
        _accounts.TryGetValue(accountId, out var a) ? a.Nodes.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal)) : null;

    public NodeRecord? NodeById(string nodeId) => Nodes().FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));

    // ── registrations ──

    public Registration? Registration(string id) => _registrations.GetValueOrDefault(id);
    public void Add(Registration registration) => _registrations[registration.Id] = registration;

    // ── orders ──

    public Order? Order(string id) => _orders.GetValueOrDefault(id);
    public IEnumerable<Order> Orders() => _ordersInOrder;
    public IEnumerable<Order> OrdersOf(string accountId) => _ordersInOrder.Where(o => string.Equals(o.AccountId, accountId, StringComparison.Ordinal));
    /// <summary>The orders placed on one node, by the node's id: a name is one account's, an id the platform's.</summary>
    public IEnumerable<Order> OrdersOn(string nodeId) => _ordersInOrder.Where(o => string.Equals(o.NodeId, nodeId, StringComparison.Ordinal));

    public void Add(Order order)
    {
        _orders[order.Id] = order;
        _ordersInOrder.Add(order);
    }

    // ── the read seam the doors use: every answer computed under the lock, never a live object ──

    public Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId) =>
        Task.FromResult((true, Locked(() => Account(tenantId) is { } a ? Snapshot(a) : null)));

    /// <summary>A detached copy: the doors read it on their own threads while the commands write the live one under the lock.</summary>
    private static Account Snapshot(Account a)
    {
        var copy = new Account { Id = a.Id, Email = a.Email, CreatedAt = a.CreatedAt, ClosedAt = a.ClosedAt, KeyHash = a.KeyHash, KeyLabel = a.KeyLabel, KeyCreatedAt = a.KeyCreatedAt, KeyLastUsedAt = a.KeyLastUsedAt };
        foreach (var n in a.Nodes)
            copy.Nodes.Add(new NodeRecord { Id = n.Id, Name = n.Name, AccountId = n.AccountId, KeyHash = n.KeyHash, RegisteredAt = n.RegisteredAt, KeyLastUsedAt = n.KeyLastUsedAt, State = n.State, Driver = n.Driver, ObservedAt = n.ObservedAt, Devices = (System.Text.Json.Nodes.JsonArray)n.Devices.DeepClone() });
        return copy;
    }

    public Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash) =>
        Task.FromResult(Locked(() =>
        {
            var account = Account(tenantId);
            if (account is null || !account.OpensWith(apiKeyHash)) return false;
            account.KeyLastUsedAt = DateTime.UtcNow;
            return true;
        }));

    public Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string tenantId, string apiKeyHash) =>
        Task.FromResult((true, Locked(() =>
        {
            var node = Account(tenantId)?.NodeOpenedBy(apiKeyHash);
            if (node is null) return null;
            node.KeyLastUsedAt = DateTime.UtcNow;
            return new NodeRecord { Id = node.Id, Name = node.Name, AccountId = node.AccountId, RegisteredAt = node.RegisteredAt, State = node.State };
        })));

    public Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash) =>
        Task.FromResult((true, Locked(() =>
            _accounts.Values.FirstOrDefault(a => a.OpensWith(apiKeyHash) || a.NodeOpenedBy(apiKeyHash) is not null)?.Id)));

    public Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId) =>
        Task.FromResult((true, Locked(() => Registration(registrationId))));

    public Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode) =>
        Task.FromResult((true, Locked(() =>
        {
            var now = DateTime.UtcNow;
            return _registrations.Values.FirstOrDefault(r =>
                r.EffectiveStatus(now) == RegistrationStatus.Pending
                && string.Equals(UserCode.Normalize(r.UserCode), normalizedUserCode, StringComparison.Ordinal));
        })));
}
