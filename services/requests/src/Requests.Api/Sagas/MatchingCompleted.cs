namespace BloodLink.Requests.Api.Sagas;

/// <summary>
/// Internal saga event published to itself after a matching evaluation, carrying only the outcome flag.
/// The saga instance holds the pending unit IDs/bank from the evaluation; this event drives the
/// conditional transition to Reserving (success) or failure (no match / budget exhausted).
/// </summary>
public record MatchingCompleted(Guid CorrelationId, bool Succeeded, string? FailureReason);
