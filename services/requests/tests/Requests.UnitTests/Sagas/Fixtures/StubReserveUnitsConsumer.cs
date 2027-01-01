using BloodLink.Inventory.Contracts;
using MassTransit;

namespace BloodLink.Requests.UnitTests.Sagas.Fixtures;

/// <summary>Test-only stand-in for Inventory's ReserveUnits consumer.</summary>
public class StubReserveUnitsConsumer(SagaStubOptions options) : IConsumer<ReserveUnitsCommand>
{
    public async Task Consume(ConsumeContext<ReserveUnitsCommand> context)
    {
        if (options.SuppressReserveResponse)
        {
            return;
        }

        if (options.RejectAllReservations || options.RejectReservationAttempts > 0)
        {
            options.RejectReservationAttempts--;
            await context.Publish(
                new ReservationRejectedIntegrationEvent(
                    context.Message.RequestId,
                    context.Message.UnitIds.ToList(),
                    "Stub rejection."
                ),
                context.CancellationToken
            );
            return;
        }

        await context.Publish(
            new UnitsReservedIntegrationEvent(context.Message.RequestId, context.Message.UnitIds),
            context.CancellationToken
        );
    }
}
