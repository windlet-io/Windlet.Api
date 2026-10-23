using Services;

namespace Tests;

/// <summary>What the edge puts on the bus: a command that outlives a broker restart, and logs that never carry the broker's password.</summary>
[TestFixture]
public class MessageSenderTests
{
    [Test]
    public void A_command_is_published_persistent_so_a_broker_restart_does_not_lose_it_while_it_waits()
    {
        var properties = MessageSenderToRabbitMq.Properties();
        Assert.That((properties.Persistent, properties.DeliveryMode, properties.ContentType),
            Is.EqualTo((true, RabbitMQ.Client.DeliveryModes.Persistent, "application/json")));
    }

    [Test]
    public void The_broker_s_address_is_logged_without_its_user_or_password()
    {
        Assert.That(MessageSenderToRabbitMq.HostOf("amqp://default_user_abc:s3cr3t-pass@rabbitmq.dev.svc.cluster.local:5672/"),
            Is.EqualTo("amqp://rabbitmq.dev.svc.cluster.local:5672"));
        Assert.That(MessageSenderToRabbitMq.HostOf("amqp://guest:guest@localhost/"), Is.EqualTo("amqp://localhost"), "no port named, none shown");
        Assert.That(MessageSenderToRabbitMq.HostOf("not a uri with s3cr3t"), Does.Not.Contain("s3cr3t"));
        Assert.That(MessageSenderToRabbitMq.HostOf(null), Is.EqualTo("(not a broker address)"));
    }
}
