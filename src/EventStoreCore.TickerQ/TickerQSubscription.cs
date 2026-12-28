using EventStoreCore.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EventStoreCore.TickerQ;

internal sealed class TickerQSubscription(
    IServiceScopeFactory scopeFactory,
    ISchedulerEventApplicationStore applicationStore,
    IOptions<SchedulerOptions> options)
    : SchedulerSubscription(TickerQSchedulerExtensions.ProviderName, scopeFactory, applicationStore, options);
