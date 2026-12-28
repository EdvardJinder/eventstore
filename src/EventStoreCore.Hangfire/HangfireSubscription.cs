using EventStoreCore.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EventStoreCore.Hangfire;

internal sealed class HangfireSubscription(
    IServiceScopeFactory scopeFactory,
    ISchedulerEventApplicationStore applicationStore,
    IOptions<SchedulerOptions> options)
    : SchedulerSubscription(HangfireSchedulerExtensions.ProviderName, scopeFactory, applicationStore, options);
