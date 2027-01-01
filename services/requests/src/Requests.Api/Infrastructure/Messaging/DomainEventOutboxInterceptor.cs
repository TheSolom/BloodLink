using BloodLink.BuildingBlocks.Domain;
using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Requests.Api.Infrastructure.Messaging.Mappers;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.BloodRequests.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BloodLink.Requests.Api.Infrastructure.Messaging;

/// <summary>
/// EF Core SaveChangesInterceptor that captures domain events raised by <see cref="BloodRequest"/>
/// and dispatches corresponding integration events into the MassTransit Transactional Outbox
/// before SaveChanges commits (mirrors the Inventory interceptor, ADR-0006). The submitted event
/// initiates the fulfillment saga; every transition also publishes BloodRequestStatusChanged.
/// </summary>
public class DomainEventOutboxInterceptor : SaveChangesInterceptor
{
    private readonly Func<IEventPublisher> _eventPublisherProvider;

    public DomainEventOutboxInterceptor(IEventPublisher eventPublisher)
    {
        ArgumentNullException.ThrowIfNull(eventPublisher);
        _eventPublisherProvider = () => eventPublisher;
    }

    public DomainEventOutboxInterceptor(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _eventPublisherProvider = serviceProvider.GetRequiredService<IEventPublisher>;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is not null)
        {
            await DispatchDomainEventsAsync(eventData.Context, cancellationToken);
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public async Task DispatchDomainEventsAsync(
        DbContext context,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);

        List<object> integrationEvents = ExtractIntegrationEvents(context);
        if (integrationEvents.Count == 0)
        {
            return;
        }

        IEventPublisher eventPublisher = _eventPublisherProvider();
        foreach (object evt in integrationEvents)
        {
            await eventPublisher.PublishAsync(evt, cancellationToken);
        }
    }

    private static List<object> ExtractIntegrationEvents(DbContext context)
    {
        var entries = context
            .ChangeTracker.Entries<IHasDomainEvents>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToList();

        var integrationEvents = new List<object>();

        foreach (IHasDomainEvents entity in entries)
        {
            IReadOnlyCollection<IDomainEvent> domainEvents = entity.ClearDomainEvents();
            foreach (IDomainEvent domainEvent in domainEvents)
            {
                MapDomainEvent(domainEvent, entity, integrationEvents);
            }
        }

        return integrationEvents;
    }

    private static void MapDomainEvent(
        IDomainEvent domainEvent,
        IHasDomainEvents entity,
        List<object> integrationEvents
    )
    {
        if (domainEvent is BloodRequestSubmittedDomainEvent submitted)
        {
            integrationEvents.Add(
                RequestsIntegrationEventMapper.ToSubmittedIntegrationEvent(submitted)
            );
        }

        if (
            domainEvent
                is BloodRequestSubmittedDomainEvent
                    or BloodRequestMatchingStartedDomainEvent
                    or BloodRequestReservingStartedDomainEvent
                    or BloodRequestDispatchingStartedDomainEvent
                    or BloodRequestInTransitDomainEvent
                    or BloodRequestFulfilledDomainEvent
                    or BloodRequestFailedDomainEvent
                    or BloodRequestCancelledDomainEvent
            && entity is BloodRequest request
        )
        {
            integrationEvents.Add(RequestsIntegrationEventMapper.ToStatusChangedEvent(request));
        }
    }
}
