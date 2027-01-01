using MassTransit;

namespace BloodLink.Requests.Api.Sagas;

/// <summary>
/// Persisted saga state for one blood request fulfillment. Collections of unit IDs are stored as
/// JSON strings because the MassTransit EF Core saga repository maps scalar properties only.
/// </summary>
public class BloodRequestSagaState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = string.Empty;

    public DateTimeOffset NeededBy { get; set; }
    public string? FailureReason { get; set; }

    /// <summary>Number of re-match attempts consumed (rejected reservations / no-courier outcomes).</summary>
    public int AttemptCount { get; set; }

    /// <summary>Units rejected by Inventory, excluded from subsequent matching evaluations (JSON array).</summary>
    public string ExcludedUnitIdsJson { get; set; } = "[]";

    /// <summary>Units from the latest successful match evaluation (JSON array).</summary>
    public string PendingUnitIdsJson { get; set; } = "[]";

    /// <summary>Units currently reserved in Inventory for this request (JSON array).</summary>
    public string AssignedUnitIdsJson { get; set; } = "[]";

    /// <summary>Outcome of the latest matching evaluation, consumed by the MatchingCompleted event.</summary>
    public bool PendingMatchSucceeded { get; set; }

    public string? PendingMatchFailureReason { get; set; }
    public Guid? ChosenBankId { get; set; }
    public double? BankLatitude { get; set; }
    public double? BankLongitude { get; set; }
    public Guid? CourierId { get; set; }

    /// <summary>
    /// True while units are reserved in Inventory and releasable (Reserving/Dispatching/Releasing).
    /// False from courier assignment onwards (units physically with the courier).
    /// </summary>
    public bool UnitsReservedWithInventory { get; set; }

    // Schedule tokens managed by the state machine scheduling activities.
    public Guid? DeadlineScheduleTokenId { get; set; }
    public Guid? CourierTimeoutScheduleTokenId { get; set; }
    public Guid? DeliveryTimeoutScheduleTokenId { get; set; }
}
