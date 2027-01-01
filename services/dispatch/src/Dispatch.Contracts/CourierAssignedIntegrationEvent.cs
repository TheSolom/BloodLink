namespace BloodLink.Dispatch.Contracts;

/// <summary>Published by Dispatch when a courier has been assigned to a blood request.</summary>
public record CourierAssignedIntegrationEvent(
    Guid RequestId,
    Guid CourierId,
    DateTimeOffset AssignedAt
);
