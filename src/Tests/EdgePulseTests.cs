using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Api;
using Windlet.Bus.RabbitMq;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Tests;

/// <summary>
/// The edge's pulse: a message of its own type on the readings exchange, so no reader takes it for a reading, sent on start and
/// on every tick, and still sent after the exchange refused one.
/// </summary>
[TestFixture]
public class EdgePulseTests
{
    [Test]
    public void The_pulse_is_typed_apart_from_a_reading_and_says_when_it_was_sent()
    {
        var at = new DateTime(2026, 10, 25, 9, 0, 0, DateTimeKind.Utc);
        var (properties, body) = RabbitMqReadingsBus.PulseMessage(at);
        Assert.That(properties.Type, Is.EqualTo(RabbitMqReadingsBus.PulseType));
        Assert.That(properties.Type, Is.Not.EqualTo(RabbitMqReadingsBus.Message(new NodeReadings("t", Guid.NewGuid().ToString(), "n", null, [], at)).Properties.Type));
        Assert.That(DateTime.Parse(JsonNode.Parse(body)!["pulseAt"]!.GetValue<string>()).ToUniversalTime(), Is.EqualTo(at));
    }

    [Test]
    public async Task It_pulses_on_start_and_again_after_a_refusal()
    {
        var bus = new FlakyBus { FailFirst = true };
        using var pulse = new EdgePulse(bus, new AppSettings { EdgePulseSeconds = 1 }, TimeProvider.System, NullLogger<EdgePulse>.Instance);
        await pulse.StartAsync(CancellationToken.None);
        for (var i = 0; i < 150 && bus.Sent < 2; i++) await Task.Delay(20);
        await pulse.StopAsync(CancellationToken.None);
        Assert.That(bus.Tried, Is.GreaterThanOrEqualTo(3), "the refused one on start, then one a second");
        Assert.That(bus.Sent, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task A_pulse_that_fails_while_the_host_stops_ends_it_quietly()
    {
        var bus = new StuckBus();
        using var pulse = new EdgePulse(bus, new AppSettings { EdgePulseSeconds = 1 }, TimeProvider.System, NullLogger<EdgePulse>.Instance);
        await pulse.StartAsync(CancellationToken.None);
        Assert.That(await bus.Publishing.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        var stopping = pulse.StopAsync(CancellationToken.None);
        bus.Fail.SetResult();
        await stopping;
        Assert.That(pulse.ExecuteTask!.Status, Is.EqualTo(TaskStatus.RanToCompletion), "the broker's refusal at shutdown is no fault of the host's");
    }

    /// <summary>A publish that hangs, as on a broker that does not answer, until the test makes it fail.</summary>
    private sealed class StuckBus : IReadingsBus
    {
        public TaskCompletionSource<bool> Publishing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync(NodeReadings readings) => Task.CompletedTask;

        public async Task PublishPulseAsync(DateTime at)
        {
            Publishing.TrySetResult(true);
            await Fail.Task;
            throw new InvalidOperationException("the broker is unreachable");
        }
    }

    private sealed class FlakyBus : IReadingsBus
    {
        private int _tried, _sent;
        public bool FailFirst { get; init; }
        public int Tried => Volatile.Read(ref _tried);
        public int Sent => Volatile.Read(ref _sent);

        public Task PublishAsync(NodeReadings readings) => Task.CompletedTask;

        public Task PublishPulseAsync(DateTime at)
        {
            if (Interlocked.Increment(ref _tried) == 1 && FailFirst) throw new InvalidOperationException("the exchange is down");
            Interlocked.Increment(ref _sent);
            return Task.CompletedTask;
        }
    }
}
