namespace BloodLink.Requests.Api.Sagas;

/// <summary>Internal saga timeout: delivery did not complete within the configured window.</summary>
public record DeliveryTimedOut(Guid CorrelationId);
