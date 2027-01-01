namespace BloodLink.Requests.Contracts;

/// <summary>
/// Command (owned by Requests) published by the cancel slice and consumed by the fulfillment saga,
/// which compensates based on the saga's current state (e.g. releasing reserved units) before
/// cancelling the <c>BloodRequest</c> aggregate.
/// </summary>
public record CancelBloodRequestCommand(Guid RequestId, string Reason);
