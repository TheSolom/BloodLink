using BloodLink.Inventory.Contracts;
using MassTransit;

namespace BloodLink.Requests.UnitTests.Sagas.Fixtures;

/// <summary>Test-only stand-in for Inventory's ReleaseUnits consumer.</summary>
public class StubReleaseUnitsConsumer : IConsumer<ReleaseUnitsCommand>
{
    public Task Consume(ConsumeContext<ReleaseUnitsCommand> context) =>
        context.Publish(
            new UnitsReleasedIntegrationEvent(context.Message.RequestId, context.Message.UnitIds),
            context.CancellationToken
        );
}
