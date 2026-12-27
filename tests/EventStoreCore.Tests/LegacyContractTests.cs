using EventStoreCore.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EventStoreCore.Tests;

public sealed class LegacyContractTests
{
    [Fact]
    public async Task Daemon_dispatch_calls_the_original_scoped_handler_with_the_same_context()
    {
        await using var db = new DbContext(new DbContextOptions<DbContext>());
        await using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new LegacySubscription();
        IScopedSubscription subscription = handler;
        var message = new LegacyEvent();
        var ct = TestContext.Current.CancellationToken;

        await subscription.HandleAsync(db, services, message, ct);

        Assert.Same(db, handler.Context);
        Assert.Same(message, handler.Message);
        Assert.Equal(ct, handler.Token);
    }

    [Fact]
    public void Explicit_event_implementation_works_as_a_typed_and_untyped_envelope()
    {
        IEventEnvelope<string> envelope = new LegacyEvent();
        IEventEnvelope untyped = envelope;
        Assert.Equal("payload", envelope.Data);
        Assert.Equal(envelope.Data, untyped.Data);
        Assert.Equal(typeof(string), untyped.EventType);
        Assert.Equal(((IEvent)envelope).Id, untyped.Id);
    }

    private sealed class LegacySubscription : IScopedSubscription
    {
        public DbContext? Context { get; private set; }
        public IEvent? Message { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task Handle(IEvent @event, CancellationToken ct) => throw new NotSupportedException();

        public Task HandleAsync(DbContext dbContext, IEvent @event, CancellationToken ct)
        {
            (Context, Message, Token) = (dbContext, @event, ct);
            return Task.CompletedTask;
        }
    }

    private sealed class LegacyEvent : IEvent<string>
    {
        string IEvent<string>.Data => "payload";
        object IEvent.Data => "payload";
        Guid IEvent.Id { get; } = Guid.NewGuid();
        Type IEvent.EventType => typeof(string);
        Guid IEvent.TenantId => Guid.Empty;
        DateTimeOffset IEvent.Timestamp => DateTimeOffset.UnixEpoch;
        public Guid StreamId => Guid.Empty;
        public long Version => 1;
    }
}
