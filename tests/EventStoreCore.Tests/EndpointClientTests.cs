using System.Net;
using EventStoreCore.SDK;
using Microsoft.Extensions.DependencyInjection;
using Refit;

namespace EventStoreCore.Tests;

public sealed class EndpointClientTests
{
    [Fact]
    public async Task LookupMethodsExposeNotFoundResponsesWithoutThrowing()
    {
        using var httpClient = new HttpClient(new StubHandler(HttpStatusCode.NotFound))
        {
            BaseAddress = new Uri("https://event-store.test")
        };
        var client = RestService.For<IEventStoreAdminClient>(httpClient);

        using var projection = await client.GetProjectionResponseAsync(
            "missing",
            TestContext.Current.CancellationToken);
        using var subscription = await client.GetSubscriptionResponseAsync(
            "missing",
            TestContext.Current.CancellationToken);
        using var outboxSubscription = await client.GetOutboxSubscriptionAsync(
            "missing",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, projection.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, subscription.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, outboxSubscription.StatusCode);
        Assert.False(projection.IsSuccessful);
        Assert.False(subscription.IsSuccessful);
        Assert.False(outboxSubscription.IsSuccessful);
    }

    [Fact]
    public async Task Original_and_extended_clients_share_the_configured_http_pipeline()
    {
        var services = new ServiceCollection();
        services.AddEventStoreEndpointsClient(c => c.BaseAddress = new Uri("https://event-store.test"))
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(HttpStatusCode.NotFound));
        using var provider = services.BuildServiceProvider();
        var legacy = provider.GetRequiredService<IEventStoreEndpointsClient>();
        var admin = provider.GetRequiredService<IEventStoreAdminClient>();
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();

        var error = await Assert.ThrowsAsync<ApiException>(() => legacy.GetProjectionAsync("missing", ct));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        using var response = await admin.GetProjectionForTenantResponseAsync("missing", tenant, ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal($"/projections/missing?tenantId={tenant}", response.RequestMessage!.RequestUri!.PathAndQuery);
        using var outbox = await admin.GetOutboxSubscriptionAsync("missing", ct);
        Assert.Equal(HttpStatusCode.NotFound, outbox.StatusCode);
    }

    private sealed class StubHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                RequestMessage = request
            });
        }
    }
}
