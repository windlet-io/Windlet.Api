using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The market's state in this host's memory until the market is a component of its own (behavioralstate/spec#127): per account
/// its nodes and their keys, and the orders. One lock guards it all; the market's commands write under it, the market advances
/// it under it, the queries read a snapshot under it, and the reads the doors make get copies computed under it, never a live
/// object. The accounts themselves, their agent keys and the registrations are Windlet.Accounting's (<see cref="IAccountStore"/>).
/// </summary>
public sealed class InMemoryPlatform
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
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

    // ── the market's record of an account: its nodes ──

    public Account? Account(string id) => _accounts.GetValueOrDefault(id);

    public Account EnsureAccount(string id, string? email, DateTime now)
    {
        if (_accounts.TryGetValue(id, out var account)) return account;
        return _accounts[id] = new Account { Id = id, Email = email, CreatedAt = now };
    }

    public IEnumerable<Account> Accounts() => _accounts.Values;

    /// <summary>Every node of every account: the platform's sources.</summary>
    public IEnumerable<NodeRecord> Nodes() => _accounts.Values.SelectMany(a => a.Nodes);

    public NodeRecord? Node(string accountId, string name) =>
        _accounts.TryGetValue(accountId, out var a) ? a.Nodes.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal)) : null;

    public NodeRecord? NodeById(string nodeId) => Nodes().FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));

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

    // ── the reads the doors make: every answer computed under the lock, never a live object ──

    /// <summary>Detached copies of the account's nodes: the doors read them on their own threads while the commands write the live ones under the lock.</summary>
    public IReadOnlyList<NodeRecord> NodesOf(string accountId) => Locked(() =>
        (IReadOnlyList<NodeRecord>)(Account(accountId)?.Nodes ?? []).Select(n => new NodeRecord
        {
            Id = n.Id, Name = n.Name, AccountId = n.AccountId, KeyHash = n.KeyHash, RegisteredAt = n.RegisteredAt, KeyLastUsedAt = n.KeyLastUsedAt,
            State = n.State, Driver = n.Driver, ObservedAt = n.ObservedAt, Devices = (System.Text.Json.Nodes.JsonArray)n.Devices.DeepClone()
        }).ToList());

    /// <summary>The node of the account a key (by its hash) opens, counted as a use of the key; null when none.</summary>
    public NodeRecord? UseNodeKey(string accountId, string apiKeyHash) => Locked(() =>
    {
        var node = Account(accountId)?.NodeOpenedBy(apiKeyHash);
        if (node is null) return null;
        node.KeyLastUsedAt = DateTime.UtcNow;
        return new NodeRecord { Id = node.Id, Name = node.Name, AccountId = node.AccountId, RegisteredAt = node.RegisteredAt, State = node.State };
    });

    /// <summary>The account whose node a key (by its hash) opens, or null.</summary>
    public string? AccountOfNodeKey(string apiKeyHash) => Locked(() =>
        _accounts.Values.FirstOrDefault(a => a.NodeOpenedBy(apiKeyHash) is not null)?.Id);
}
