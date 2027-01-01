namespace BloodLink.Requests.Api.Sagas;

/// <summary>Internal saga timeout: no courier assigned within the configured window.</summary>
public record CourierAssignmentTimedOut(Guid CorrelationId);
