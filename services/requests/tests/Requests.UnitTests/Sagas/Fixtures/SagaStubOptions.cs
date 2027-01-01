namespace BloodLink.Requests.UnitTests.Sagas.Fixtures;

/// <summary>Controls stub consumer behavior in saga harness tests.</summary>
public class SagaStubOptions
{
    /// <summary>Number of initial ReserveUnits attempts to reject before accepting.</summary>
    public int RejectReservationAttempts { get; set; }

    public bool RejectAllReservations { get; set; }

    /// <summary>When true, the reserve stub never responds (saga stays in Reserving).</summary>
    public bool SuppressReserveResponse { get; set; }

    public bool NoCourierAvailable { get; set; }

    /// <summary>When true, the dispatch stub never responds (saga stays in Dispatching).</summary>
    public bool SuppressDispatchResponse { get; set; }
}
