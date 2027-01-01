using BloodLink.Inventory.Contracts;
using MassTransit;

namespace BloodLink.Requests.IntegrationTests.Fixtures;

public class TestReleaseUnitsConsumer(SagaIntegrationState state) : IConsumer<ReleaseUnitsCommand>
{
    public Task Consume(ConsumeContext<ReleaseUnitsCommand> context)
    {
        state.RecordRelease(context.Message);
        return context.Publish(
            new UnitsReleasedIntegrationEvent(context.Message.RequestId, context.Message.UnitIds),
            context.CancellationToken
        );
    }
}
