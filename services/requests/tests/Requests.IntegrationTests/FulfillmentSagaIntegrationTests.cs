using BloodLink.Dispatch.Contracts;
using BloodLink.Requests.Api.Features.Requests.SubmitRequest;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Api.Infrastructure.Persistence.ReadModels;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.IntegrationTests.Fixtures;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace BloodLink.Requests.IntegrationTests;

/// <summary>
/// End-to-end fulfillment saga tests against real SQL Server + RabbitMQ (Testcontainers).
/// A test-side bus hosts stub Inventory/Dispatch consumers. These tests prove: saga progression
/// across the real broker, EF saga persistence surviving a host restart, and durable
/// delayed-exchange timeout scheduling (courier timeout + NeededBy deadline).
/// </summary>
[Collection("RequestsIntegration")]
public class FulfillmentSagaIntegrationTests(DatabaseFixture databaseFixture) : IAsyncLifetime
{
    private static readonly Guid BankId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public Task InitializeAsync() => databaseFixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task HappyPath_SubmitToFulfilled_ViaRealBroker()
    {
        var state = new SagaIntegrationState();
        await using SagaApiFactory factory = new(databaseFixture, []);
        await using StubBusHost stubBus = await StartStubBusAsync(state);

        HttpClient client = factory.CreateClient();

        await SeedHospitalAndStockAsync(factory);
        Guid requestId = await SubmitAsync(
            client,
            factory,
            unitsNeeded: 2,
            neededBy: factory.TimeProvider.GetUtcNow().AddHours(2),
            idempotencyKey: "saga-e2e-happy-1"
        );

        await WaitForStatusAsync(factory, requestId, BloodRequestStatus.InTransit);
        state.ReserveCommands.Count.ShouldBe(1);
        state.ReserveCommands[0].UnitIds.Count.ShouldBe(2);
        state.AssignCourierCommands.Count.ShouldBe(1);
        state.AssignCourierCommands[0].OriginBloodBankId.ShouldBe(BankId);

        await stubBus.Bus.Publish(
            new DeliveryCompletedIntegrationEvent(requestId, DateTimeOffset.UtcNow)
        );

        await WaitForStatusAsync(factory, requestId, BloodRequestStatus.Fulfilled);
    }

    [Fact]
    public async Task DeadlineScheduling_NeededByTimeout_ReleasesUnitsAndFails()
    {
        var state = new SagaIntegrationState { SuppressReserveResponse = true };
        await using SagaApiFactory factory = new(databaseFixture, []);
        await using StubBusHost stubBus = await StartStubBusAsync(state);
        HttpClient client = factory.CreateClient();

        await SeedHospitalAndStockAsync(factory);
        // NeededBy 6s after the factory's frozen clock: the saga's deadline delay is computed
        // against the injected TimeProvider, so the broker fires it ~6s later in real time.
        Guid requestId = await SubmitAsync(
            client,
            factory,
            unitsNeeded: 2,
            neededBy: factory.TimeProvider.GetUtcNow().AddSeconds(6),
            idempotencyKey: "saga-e2e-deadline-1"
        );

        await WaitForStatusAsync(factory, requestId, BloodRequestStatus.Reserving);
        await WaitForStatusAsync(
            factory,
            requestId,
            BloodRequestStatus.Failed,
            timeout: TimeSpan.FromSeconds(30)
        );
        state.ReleaseCount(requestId).ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task RestartResume_CourierTimeoutScheduledBeforeRestart_FiresAfterRestart()
    {
        var state = new SagaIntegrationState { SuppressDispatchResponse = true };
        var settings = new Dictionary<string, string>
        {
            ["Saga:CourierAssignmentTimeout"] = "00:00:08",
            ["Saga:MaxRematchAttempts"] = "0",
        };
        await using StubBusHost stubBus = await StartStubBusAsync(state);

        Guid requestId;
        await using (SagaApiFactory factory1 = new(databaseFixture, settings))
        {
            HttpClient client1 = factory1.CreateClient();
            await SeedHospitalAndStockAsync(factory1);
            requestId = await SubmitAsync(
                client1,
                factory1,
                unitsNeeded: 2,
                neededBy: factory1.TimeProvider.GetUtcNow().AddHours(2),
                idempotencyKey: "saga-e2e-restart-1"
            );
            await WaitForStatusAsync(factory1, requestId, BloodRequestStatus.Dispatching);
            client1.Dispose();
            // factory1 disposed here (host + bus stop) while the saga is mid-flight.
        }

        // New host instance against the same database/broker: the EF-persisted saga instance
        // and the broker-delayed courier timeout (scheduled before the restart) must resume it.
        await using SagaApiFactory factory2 = new(databaseFixture, settings);
        _ = factory2.CreateClient();

        await WaitForStatusAsync(
            factory2,
            requestId,
            BloodRequestStatus.Failed,
            timeout: TimeSpan.FromSeconds(30)
        );
        state.ReleaseCount(requestId).ShouldBeGreaterThanOrEqualTo(1);
    }

    private sealed class StubBusHost(ServiceProvider provider, IBusControl bus) : IAsyncDisposable
    {
        public IBusControl Bus { get; } = bus;

        public async ValueTask DisposeAsync()
        {
            await Bus.StopAsync();
            await provider.DisposeAsync();
        }
    }

    private async Task<StubBusHost> StartStubBusAsync(SagaIntegrationState state)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(state);
        services.AddMassTransit(cfg =>
        {
            cfg.AddConsumer<TestReserveUnitsConsumer>();
            cfg.AddConsumer<TestReleaseUnitsConsumer>();
            cfg.AddConsumer<TestAssignCourierConsumer>();
            cfg.UsingRabbitMq(
                (context, configurator) =>
                {
                    configurator.Host(
                        databaseFixture.RabbitMqHost,
                        databaseFixture.RabbitMqPort,
                        "/",
                        h =>
                        {
                            h.Username(databaseFixture.RabbitMqUsername);
                            h.Password(databaseFixture.RabbitMqPassword);
                        }
                    );
                    configurator.ReceiveEndpoint("bloodlink-it-inventory-stub", e =>
                    {
                        e.Consumer<TestReserveUnitsConsumer>(context);
                        e.Consumer<TestReleaseUnitsConsumer>(context);
                    });
                    configurator.ReceiveEndpoint("bloodlink-it-dispatch-stub", e =>
                        e.Consumer<TestAssignCourierConsumer>(context)
                    );
                }
            );
        });

        ServiceProvider provider = services.BuildServiceProvider(true);
        IBusControl bus = provider.GetRequiredService<IBusControl>();
        await bus.StartAsync();
        return new StubBusHost(provider, bus);
    }

    private static async Task SeedHospitalAndStockAsync(SagaApiFactory factory)
    {
        await using RequestsDbContext dbContext = factory.CreateDbContext();
        if (!await dbContext.Hospitals.AnyAsync())
        {
            dbContext.Hospitals.AddRange(SeededHospitals.All);
        }

        DateTimeOffset now = factory.TimeProvider.GetUtcNow();
        for (int i = 0; i < 2; i++)
        {
            dbContext.StockReadModels.Add(
                new StockItemReadModel
                {
                    UnitId = Guid.NewGuid(),
                    BloodBankId = BankId,
                    Latitude = 51.51,
                    Longitude = -0.13,
                    BloodType = "O+",
                    Component = "RedCells",
                    ExpiresAt = now.AddDays(20),
                    Status = "Available",
                    Version = 1,
                    IsComplete = true,
                }
            );
        }

        await dbContext.SaveChangesAsync();
    }

    private static async Task<Guid> SubmitAsync(
        HttpClient client,
        SagaApiFactory factory,
        int unitsNeeded,
        DateTimeOffset neededBy,
        string idempotencyKey
    )
    {
        var command = new SubmitRequestCommand("O+", "RedCells", unitsNeeded, "Urgent", neededBy);
        var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/api/v1/requests")
        {
            Content = JsonContent.Create(command),
        };
        requestMessage.Headers.Add("Idempotency-Key", idempotencyKey);

        HttpResponseMessage response = await client.SendAsync(requestMessage);
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);

        SubmitRequestResponse? body =
            await response.Content.ReadFromJsonAsync<SubmitRequestResponse>();
        body.ShouldNotBeNull();

        return body.Id;
    }

    private static async Task WaitForStatusAsync(
        SagaApiFactory factory,
        Guid requestId,
        BloodRequestStatus expected,
        TimeSpan? timeout = null
    )
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(20));
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using RequestsDbContext dbContext = factory.CreateDbContext();
            BloodRequest? request = await dbContext
                .BloodRequests.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == requestId);

            if (request?.Status == expected)
            {
                return;
            }

            await Task.Delay(250);
        }

        await using RequestsDbContext diagContext = factory.CreateDbContext();
        BloodRequest? diagRequest = await diagContext
            .BloodRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == requestId);

        int sagaCount = await diagContext
            .Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM [requests].[BloodRequestSagas]"
            )
            .FirstOrDefaultAsync();

        int outboxCount = await diagContext
            .Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM [requests].[OutboxMessages]"
            )
            .FirstOrDefaultAsync();

        throw new TimeoutException(
            $"Request {requestId} did not reach status {expected} within timeout. "
                + $"CurrentStatus={diagRequest?.Status}, SagaRows={sagaCount}, OutboxMessages={outboxCount}."
        );
    }
}
