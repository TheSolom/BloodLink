using BloodLink.Inventory.Contracts;
using MassTransit;

namespace BloodLink.Requests.IntegrationTests.Fixtures;

public class TestReserveUnitsConsumer(SagaIntegrationState state) : IConsumer<ReserveUnitsCommand>
{
    public async Task Consume(ConsumeContext<ReserveUnitsCommand> context)
    {
        state.RecordReserve(context.Message);
        if (state.SuppressReserveResponse)
        {
            return;
        }

        await context.Publish(
            new UnitsReservedIntegrationEvent(context.Message.RequestId, context.Message.UnitIds),
            context.CancellationToken
        );
    }
}
