using BloodLink.Dispatch.Contracts;
using BloodLink.Inventory.Contracts;

namespace BloodLink.Requests.IntegrationTests.Fixtures;

/// <summary>
/// Shared state recorded by the test-side Inventory/Dispatch stub consumers running on a real
/// RabbitMQ bus alongside the Requests host under test.
/// </summary>
public class SagaIntegrationState
{
    private readonly Lock _lock = new();

    public bool SuppressReserveResponse { get; set; }
    public bool SuppressDispatchResponse { get; set; }

    public List<ReserveUnitsCommand> ReserveCommands { get; } = [];
    public List<ReleaseUnitsCommand> ReleaseCommands { get; } = [];
    public List<AssignCourierCommand> AssignCourierCommands { get; } = [];

    public void RecordReserve(ReserveUnitsCommand command)
    {
        lock (_lock)
        {
            ReserveCommands.Add(command);
        }
    }

    public void RecordRelease(ReleaseUnitsCommand command)
    {
        lock (_lock)
        {
            ReleaseCommands.Add(command);
        }
    }

    public void RecordAssignCourier(AssignCourierCommand command)
    {
        lock (_lock)
        {
            AssignCourierCommands.Add(command);
        }
    }

    public int ReleaseCount(Guid requestId)
    {
        lock (_lock)
        {
            return ReleaseCommands.Count(c => c.RequestId == requestId);
        }
    }
}
