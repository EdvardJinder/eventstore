using EventStoreCore.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EventStoreCore.Quartz;

internal sealed class QuartzSubscription(
    IServiceScopeFactory scopeFactory,
    ISchedulerEventApplicationStore applicationStore,
    IOptions<SchedulerOptions> options)
    : SchedulerSubscription(QuartzSchedulerExtensions.ProviderName, scopeFactory, applicationStore, options);
