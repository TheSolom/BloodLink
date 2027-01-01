using BloodLink.Dispatch.Contracts;
using MassTransit;

namespace BloodLink.Requests.UnitTests.Sagas.Fixtures;

/// <summary>Test-only stand-in for the Dispatch AssignCourier consumer (real service is Phase 7).</summary>
public class StubAssignCourierConsumer(SagaStubOptions options) : IConsumer<AssignCourierCommand>
{
    public async Task Consume(ConsumeContext<AssignCourierCommand> context)
    {
        if (options.SuppressDispatchResponse)
        {
            return;
        }

        if (options.NoCourierAvailable)
        {
            await context.Publish(
                new NoCourierAvailableIntegrationEvent(
                    context.Message.RequestId,
                    "Stub: no courier available."
                ),
                context.CancellationToken
            );
            return;
        }

        await context.Publish(
            new CourierAssignedIntegrationEvent(
                context.Message.RequestId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow
            ),
            context.CancellationToken
        );
    }
}
