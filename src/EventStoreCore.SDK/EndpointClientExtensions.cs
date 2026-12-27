using Microsoft.Extensions.DependencyInjection;
using Refit;

namespace EventStoreCore.SDK;


/// <summary>
/// Factory for creating projection admin clients.
/// </summary>
public static class EndpointClientExtensions
{
    /// <summary>
    /// Registers both <see cref="IEventStoreEndpointsClient"/> and <see cref="IEventStoreAdminClient"/>
    /// with the same HTTP configuration and handler pipeline.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureClient">Configuration action for the HttpClient.</param>
    /// <returns>The IHttpClientBuilder for further configuration.</returns>
    public static IHttpClientBuilder AddEventStoreEndpointsClient(
        this IServiceCollection services,
        Action<HttpClient> configureClient)
    {
        return services
            .AddRefitClient<IEventStoreEndpointsClient>()
            .ConfigureHttpClient(configureClient)
            .AddTypedClient<IEventStoreAdminClient>(client => RestService.For<IEventStoreAdminClient>(client));
    }
}

