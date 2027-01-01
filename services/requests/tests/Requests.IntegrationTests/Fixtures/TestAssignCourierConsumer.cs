using BloodLink.Dispatch.Contracts;
using MassTransit;

namespace BloodLink.Requests.IntegrationTests.Fixtures;

public class TestAssignCourierConsumer(SagaIntegrationState state) : IConsumer<AssignCourierCommand>
{
    public async Task Consume(ConsumeContext<AssignCourierCommand> context)
    {
        state.RecordAssignCourier(context.Message);
        if (state.SuppressDispatchResponse)
        {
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
