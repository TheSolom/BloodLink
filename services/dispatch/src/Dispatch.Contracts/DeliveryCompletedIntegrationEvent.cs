namespace BloodLink.Dispatch.Contracts;

/// <summary>Published by Dispatch when the assigned courier has delivered the blood units.</summary>
public record DeliveryCompletedIntegrationEvent(Guid RequestId, DateTimeOffset DeliveredAt);
