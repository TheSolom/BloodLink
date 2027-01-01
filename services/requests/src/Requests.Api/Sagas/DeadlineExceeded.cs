namespace BloodLink.Requests.Api.Sagas;

/// <summary>Internal saga timeout: scheduled at the request's NeededBy deadline.</summary>
public record DeadlineExceeded(Guid CorrelationId);
