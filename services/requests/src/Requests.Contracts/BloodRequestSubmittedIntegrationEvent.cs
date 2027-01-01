namespace BloodLink.Requests.Contracts;

/// <summary>
/// Published by Requests (via the transactional outbox) when a hospital blood request is accepted.
/// Initiates the fulfillment saga (Phase 6); correlated by <see cref="RequestId"/>.
/// </summary>
public record BloodRequestSubmittedIntegrationEvent(
    Guid RequestId,
    Guid HospitalId,
    string BloodType,
    string Component,
    int UnitsNeeded,
    string Urgency,
    DateTimeOffset NeededBy,
    string IdempotencyKey,
    DateTimeOffset OccurredOn
);
