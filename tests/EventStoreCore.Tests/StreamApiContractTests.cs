using EventStoreCore.Abstractions;

namespace EventStoreCore.Tests;

public sealed class StreamApiContractTests
{
    [Fact]
    public void Typed_read_stream_is_substitutable_for_untyped_read_stream()
    {
        IReadOnlyStream<TestState> typed = CreateTypedStream();
        IReadOnlyStream untyped = typed;

        Assert.Same(typed, untyped);
        Assert.Equal(typed.Id, untyped.Id);
        Assert.Equal(typed.StreamType, untyped.StreamType);
        Assert.Equal(typed.TenantId, untyped.TenantId);
    }

    [Fact]
    public void Typed_write_stream_is_substitutable_for_untyped_write_stream()
    {
        IStream<TestState> typed = CreateTypedStream();
        IStream untyped = typed;

        untyped.Append(new TestEvent());

        Assert.Single(untyped.Events);
        Assert.Equal(1, untyped.Version);
    }

    [Fact]
    public void Legacy_explicit_stream_implementations_are_usable_through_the_untyped_contract()
    {
        IStream<TestState> typed = new LegacyStream();
        IStream untyped = typed;
        untyped.Append(new TestEvent());

        Assert.Equal(typed.Id, untyped.Id);
        Assert.Equal(1, untyped.Version);
        Assert.Equal(typed.Version, untyped.Version);
        Assert.Same(typed.Events, untyped.Events);
        Assert.Equal(string.Empty, untyped.StreamType);
        Assert.Equal(Guid.Empty, untyped.TenantId);
    }

    private sealed class LegacyStream : IStream<TestState>
    {
        private long _version;
        Guid IReadOnlyStream<TestState>.Id { get; } = Guid.NewGuid();
        long IReadOnlyStream<TestState>.Version => _version;
        IReadOnlyList<IEvent> IReadOnlyStream<TestState>.Events { get; } = [];
        public TestState State { get; } = new();
        void IStream<TestState>.Append(IEnumerable<object> events) => _version += events.Count();
    }

    private static DbContextStream<TestState> CreateTypedStream()
    {
        return new DbContextStream<TestState>(new DbStream
        {
            Id = Guid.NewGuid(),
            StreamType = "orders",
            TenantId = Guid.NewGuid()
        });
    }

    private sealed class TestEvent;

    private sealed class TestState : IState
    {
        public void Apply(IEvent @event)
        {
        }
    }
}
