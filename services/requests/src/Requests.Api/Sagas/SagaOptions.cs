namespace BloodLink.Requests.Api.Sagas;

/// <summary>
/// Configuration for the blood-request fulfillment saga (Phase 6).
/// </summary>
public class SagaOptions
{
    public const string SectionName = "Saga";

    /// <summary>Maximum number of re-match attempts after a rejected reservation or no-courier outcome.</summary>
    public int MaxRematchAttempts { get; set; } = 3;

    /// <summary>How long the saga waits in Dispatching for a courier assignment before releasing units and re-matching.</summary>
    public TimeSpan CourierAssignmentTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a delivery may remain InTransit before the request is flagged as failed (manual review).</summary>
    public TimeSpan DeliveryTimeout { get; set; } = TimeSpan.FromMinutes(30);
}
