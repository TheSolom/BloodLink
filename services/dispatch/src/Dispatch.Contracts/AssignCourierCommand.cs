namespace BloodLink.Dispatch.Contracts;

/// <summary>
/// Command (owned by Dispatch) sent by the Requests fulfillment saga once units are reserved.
/// Carries the pickup bank and hospital drop-off coordinates so Dispatch can pick the nearest free courier.
/// </summary>
public record AssignCourierCommand(
    Guid RequestId,
    IReadOnlyList<Guid> UnitIds,
    Guid OriginBloodBankId,
    double PickupLatitude,
    double PickupLongitude,
    double DropoffLatitude,
    double DropoffLongitude
);
