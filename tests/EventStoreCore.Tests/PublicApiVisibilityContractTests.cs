using EventStoreCore.Abstractions;
using System.Runtime.CompilerServices;

namespace EventStoreCore.Tests;

public sealed class PublicApiVisibilityContractTests
{
    [Fact]
    public void Legacy_projection_version_is_available_only_on_the_concrete_options()
    {
        Assert.Null(typeof(IProjectionOptions).GetMethod("Version"));
        Assert.Equal(3, new ProjectionVersionAttribute(3).Version);
        var options = new ProjectionOptions();
        options.Version(4);
        Assert.Equal(4, options.ProjectionVersion);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.Version(0));
    }

    [Fact]
    public void Legacy_projection_matching_helper_delegates_to_current_filters()
    {
        Assert.Null(typeof(IProjectionOptions).GetMethod("IsHandeled"));
        Assert.Null(typeof(IProjectionOptions).GetMethod("IsHandled"));
        Assert.Null(typeof(ProjectionOptions).GetMethod("IsHandled"));
        var options = new ProjectionOptions();
        options.Handles<string>();
        Assert.True(options.IsHandeled(typeof(string)));
        Assert.False(options.IsHandeled(typeof(object)));
    }

    [Theory]
    [InlineData(typeof(DbEvent))]
    [InlineData(typeof(DbStream))]
    [InlineData(typeof(DbProjectionStatus))]
    [InlineData(typeof(DbSubscription))]
    [InlineData(typeof(DbContextEventStore))]
    [InlineData(typeof(DbContextStream))]
    [InlineData(typeof(DbContextStream<>))]
    [InlineData(typeof(ProjectionOptions))]
    [InlineData(typeof(ProjectionInterceptor<,>))]
    [InlineData(typeof(EventualProjectionSubscription<,,>))]
    [InlineData(typeof(EventExtensions))]
    [InlineData(typeof(global::SubscriptionOptions))]
    public void Published_1_0_types_remain_public(Type type)
    {
        Assert.True(type.IsPublic);
    }

    [Theory]
    [InlineData(typeof(DbSnapshot))]
    [InlineData(typeof(DbSchedulerEventApplication))]
    [InlineData(typeof(DbContextEventLogReader))]
    public void New_persistence_and_ef_implementation_types_stay_internal(Type type)
    {
        Assert.False(type.IsPublic);
    }

    [Fact]
    public void Public_stream_contract_does_not_expose_concrete_ef_types()
    {
        var publicStreamTypes = typeof(IStream).Assembly
            .GetExportedTypes()
            .Where(type => type.Name.Contains("Stream", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(typeof(IReadOnlyStream), publicStreamTypes);
        Assert.Contains(typeof(IReadOnlyStream<>), publicStreamTypes);
        Assert.Contains(typeof(IStream), publicStreamTypes);
        Assert.Contains(typeof(IStream<>), publicStreamTypes);
    }

    [Fact]
    public void Existing_outbox_persistence_types_remain_public_for_compatibility()
    {
        Assert.True(typeof(DbOutboxMessage).IsPublic);
        Assert.True(typeof(DbOutboxSubscription).IsPublic);
    }

    [Fact]
    public void Official_relational_providers_receive_internal_persistence_access()
    {
        var friendAssemblies = typeof(IEventStoreBuilder).Assembly
            .GetCustomAttributes(typeof(InternalsVisibleToAttribute), inherit: false)
            .Cast<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .ToArray();

        Assert.Contains("EventStoreCore.Postgres", friendAssemblies);
        Assert.Contains("EventStoreCore.Sqlite", friendAssemblies);
        Assert.Contains("EventStoreCore.SqlServer", friendAssemblies);
    }
}
