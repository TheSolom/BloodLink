using BloodLink.Requests.Contracts;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.BloodRequests.Events;
using BloodLink.Requests.Domain.ValueObjects;
using Riok.Mapperly.Abstractions;

namespace BloodLink.Requests.Api.Infrastructure.Messaging.Mappers;

/// <summary>
/// Source-generated Mapperly mapper for translating internal domain events into outward integration
/// event contracts. Per ADR-0015, Mapperly is used exclusively for outbound mappings.
/// </summary>
[Mapper]
public static partial class RequestsIntegrationEventMapper
{
    [MapProperty(
        nameof(BloodRequestSubmittedDomainEvent.BloodType),
        nameof(BloodRequestSubmittedIntegrationEvent.BloodType),
        Use = nameof(MapBloodTypeToString)
    )]
    [MapProperty(
        nameof(BloodRequestSubmittedDomainEvent.Component),
        nameof(BloodRequestSubmittedIntegrationEvent.Component),
        Use = nameof(MapComponentToString)
    )]
    [MapProperty(
        nameof(BloodRequestSubmittedDomainEvent.Urgency),
        nameof(BloodRequestSubmittedIntegrationEvent.Urgency),
        Use = nameof(MapUrgencyToString)
    )]
    public static partial BloodRequestSubmittedIntegrationEvent ToSubmittedIntegrationEvent(
        BloodRequestSubmittedDomainEvent domainEvent
    );

    public static BloodRequestStatusChangedIntegrationEvent ToStatusChangedEvent(
        BloodRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        return new BloodRequestStatusChangedIntegrationEvent(
            request.Id,
            request.Status.ToString(),
            DateTimeOffset.UtcNow
        );
    }

    private static string MapBloodTypeToString(BloodType bloodType) => bloodType.ToString();

    private static string MapComponentToString(BloodComponent component) => component.ToString();

    private static string MapUrgencyToString(RequestUrgency urgency) => urgency.ToString();
}
