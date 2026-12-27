using System.Net;
using System.Net.Http.Json;
using Azure.Messaging;
using EventStoreCore;
using EventStoreCore.Abstractions;
using EventStoreCore.CloudEvents;
using EventStoreCore.Postgres;
using EventStoreCore.SDK;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Refit;

// Keep this consumer compilable against the published 1.0.1 packages.
var row = new DbEvent
{
    EventId = Guid.NewGuid(),
    Type = typeof(string).AssemblyQualifiedName!,
    Data = "\"approved\"",
    Version = 1
};
var message = new Event<string>(row);
Check(message.Data == "approved" && row.ToEvent().Id == message.Id);
IEvent<string> explicitEvent = new LegacyEvent();
Check(explicitEvent.Data == "explicit");
Check(new EventMaterializationException("invalid", row).DbEvent == row);
using var db = new Orders(new DbContextOptions<Orders>());
Check(db.Events == db.Set<DbEvent>());
Check(new DbProjectionStatus { ProjectionName = "orders" }.ToDto().ProjectionName == "orders");

IReadOnlyStream stream = new LegacyStream();
Check(stream.Version == 1);
IStream<State> typed = new LegacyTypedStream();
typed.Append(message);
Check(typed.Version == 1 && typed.Events.Single() == message && typed.Id != Guid.Empty);
IScopedSubscription scoped = new LegacySubscription();
await scoped.HandleAsync(db, message, default);
Check(((LegacySubscription)scoped).Received == message);
IEventStoreBuilder customBuilder = new LegacyBuilder();
Check(customBuilder.AddSubscription<LegacySubscription>() == customBuilder);

var projection = new ProjectionOptions();
projection.Version(3);
projection.Handles<string>();
Check(projection.IsHandeled(typeof(string)) && !projection.IsHandeled(typeof(int)));
var services = new ServiceCollection();
services.AddEventStore(builder =>
{
    builder.ExistingDbContext<Orders>();
    builder.AddSubscriptionDaemon<Orders>(options => options.BatchSize = 17);
});
using var provider = services.BuildServiceProvider();
Check(provider.GetRequiredService<IOptions<SubscriptionOptions>>().Value.BatchSize == 17);

var mappings = new CloudEventTransformerOptions();
mappings.MapEvent<string>(e => new CloudEvent("orders", "approved", e.Data) { Id = "custom" });
using var http = new HttpClient(new Stub()) { BaseAddress = new Uri("https://example.test") };
var client = RestService.For<IEventStoreEndpointsClient>(http);
ProjectionStatusDto? status = await client.GetProjectionAsync("orders");
Check(status?.ProjectionName == "orders");
Console.WriteLine("Legacy consumer passed.");

static void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))] string? check = null)
{
    if (!success) throw new InvalidOperationException(check);
}

sealed class Orders(DbContextOptions<Orders> options) : DbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=localhost;Database=unused");

    protected override void OnModelCreating(ModelBuilder builder) => builder.UseEventStore();
}

sealed class LegacyStream : IReadOnlyStream
{
    public Guid Id { get; } = Guid.NewGuid();
    public long Version => 1;
    public IReadOnlyList<IEvent> Events => [];
}

sealed class State : IState
{
    public void Apply(IEvent @event) { }
}

sealed class LegacyTypedStream : IStream<State>
{
    private readonly List<IEvent> events = [];
    Guid IReadOnlyStream<State>.Id { get; } = Guid.NewGuid();
    long IReadOnlyStream<State>.Version => events.Count;
    IReadOnlyList<IEvent> IReadOnlyStream<State>.Events => events;
    public State State { get; } = new();
    void IStream<State>.Append(IEnumerable<object> items) => events.AddRange(items.Cast<IEvent>());
}

sealed class LegacySubscription : IScopedSubscription
{
    public IEvent? Received { get; private set; }
    public Task Handle(IEvent @event, CancellationToken ct) => throw new NotSupportedException();
    public Task HandleAsync(DbContext dbContext, IEvent @event, CancellationToken ct)
    {
        Received = @event;
        return Task.CompletedTask;
    }
}

sealed class LegacyBuilder : IEventStoreBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();
    public object? Provider { get; private set; }
    public void UseProvider(object provider) => Provider = provider;
    public IEventStoreBuilder AddSubscription<T>() where T : ISubscription => this;
}

sealed class LegacyEvent : IEvent<string>
{
    string IEvent<string>.Data => "explicit";
    object IEvent.Data => "explicit";
    Guid IEvent.Id => Guid.Empty;
    Type IEvent.EventType => typeof(string);
    Guid IEvent.TenantId => Guid.Empty;
    DateTimeOffset IEvent.Timestamp => DateTimeOffset.UnixEpoch;
    public Guid StreamId => Guid.Empty;
    public long Version => 1;
}

sealed class Stub : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = JsonContent.Create(new { projectionName = "orders" })
        });
}
