using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Dispatch.Contracts;
using BloodLink.Inventory.Contracts;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Api.Infrastructure.Persistence.ReadModels;
using BloodLink.Requests.Api.Sagas;
using BloodLink.Requests.Contracts;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.Matching;
using BloodLink.Requests.Domain.ValueObjects;
using BloodLink.Requests.UnitTests.Sagas.Fixtures;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace BloodLink.Requests.UnitTests.Sagas;

/// <summary>
/// Saga harness tests for the Phase 6 fulfillment saga. Stub consumers stand in for Inventory
/// (reserve/release) and Dispatch (courier assignment, real service in Phase 7).
/// Timeout events are published directly to simulate the scheduler firing; real delayed-exchange
/// scheduling is proven by the integration tests against RabbitMQ.
/// </summary>
public class BloodRequestSagaTests
{
    private static readonly Guid HospitalId = Guid.NewGuid();
    private static readonly Guid BankId = Guid.NewGuid();
    private static readonly GeoLocation HospitalLocation = new(51.5, -0.12);
    private static readonly GeoLocation BankLocation = new(51.51, -0.13);

    private sealed class SagaTestHost : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required ITestHarness Harness { get; init; }
        public required string DatabaseName { get; init; }
        public required SagaStubOptions StubOptions { get; init; }

        public DbContextOptions<RequestsDbContext> CreateOptions() =>
            new DbContextOptionsBuilder<RequestsDbContext>()
                .UseInMemoryDatabase(DatabaseName)
                .Options;

        public async Task<BloodRequestStatus> WaitForStatusAsync(
            Guid requestId,
            BloodRequestStatus expected,
            TimeSpan? timeout = null
        )
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(
                timeout ?? TimeSpan.FromSeconds(10)
            );
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using RequestsDbContext dbContext = new(CreateOptions());
                BloodRequest? request = await dbContext
                    .BloodRequests.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == requestId);
                if (request?.Status == expected)
                {
                    return expected;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException(
                $"Request {requestId} did not reach status {expected} within timeout."
            );
        }

        public async ValueTask DisposeAsync() => await Provider.DisposeAsync();
    }

    private static async Task<SagaTestHost> CreateHostAsync(
        SagaStubOptions stubOptions,
        int maxRematchAttempts = 3
    )
    {
        string databaseName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<RequestsDbContext>(options =>
            options.UseInMemoryDatabase(databaseName)
        );
        services.AddScoped<IStockReadModelService, StockReadModelService>();
        services.AddScoped<IEventPublisher, MassTransitEventPublisher>();
        services.AddSingleton<IMatchingProfileProvider, MatchingProfileProvider>();
        services.AddSingleton<IMatchingPolicy, WeightedMatchingPolicy>();
        services.AddSingleton(new MatchingOptions());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(stubOptions);
        services.Configure<SagaOptions>(options =>
        {
            options.MaxRematchAttempts = maxRematchAttempts;
            options.CourierAssignmentTimeout = TimeSpan.FromMinutes(2);
            options.DeliveryTimeout = TimeSpan.FromMinutes(30);
        });
        services.AddMassTransitTestHarness(cfg =>
        {
            cfg.AddSagaStateMachine<BloodRequestStateMachine, BloodRequestSagaState>();
            cfg.AddConsumer<StubReserveUnitsConsumer>();
            cfg.AddConsumer<StubReleaseUnitsConsumer>();
            cfg.AddConsumer<StubAssignCourierConsumer>();
        });

        ServiceProvider provider = services.BuildServiceProvider(true);
        ITestHarness harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        return new SagaTestHost
        {
            Provider = provider,
            Harness = harness,
            DatabaseName = databaseName,
            StubOptions = stubOptions,
        };
    }

    private static async Task<(BloodRequest Request, List<Guid> UnitIds)> SeedRequestAsync(
        SagaTestHost host,
        int availableUnits,
        int unitsNeeded = 2
    )
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using RequestsDbContext dbContext = new(host.CreateOptions());
        await dbContext.Database.EnsureCreatedAsync();

        var request = BloodRequest.Submit(
            Guid.NewGuid(),
            HospitalId,
            HospitalLocation,
            new BloodRequestDetails(
                BloodType.OPositive,
                BloodComponent.RedCells,
                unitsNeeded,
                RequestUrgency.Urgent,
                now.AddHours(4)
            ),
            "saga-test-key",
            TimeProvider.System
        );
        dbContext.BloodRequests.Add(request);

        var unitIds = new List<Guid>();
        for (int i = 0; i < availableUnits; i++)
        {
            var unitId = Guid.NewGuid();
            unitIds.Add(unitId);
            dbContext.StockReadModels.Add(
                new StockItemReadModel
                {
                    UnitId = unitId,
                    BloodBankId = BankId,
                    Latitude = BankLocation.Latitude,
                    Longitude = BankLocation.Longitude,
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
        return (request, unitIds);
    }

    private static async Task PublishSubmittedAsync(SagaTestHost host, BloodRequest request)
    {
        await host.Harness.Bus.Publish(
            new BloodRequestSubmittedIntegrationEvent(
                request.Id,
                request.HospitalId,
                request.BloodType.ToString(),
                request.Component.ToString(),
                request.UnitsNeeded,
                request.Urgency.ToString(),
                request.NeededBy,
                request.IdempotencyKey,
                DateTimeOffset.UtcNow
            )
        );
    }

    [Fact]
    public async Task HappyPath_SubmittedToFulfilled()
    {
        await using SagaTestHost host = await CreateHostAsync(new SagaStubOptions());
        (BloodRequest request, List<Guid> unitIds) = await SeedRequestAsync(
            host,
            availableUnits: 2
        );

        await PublishSubmittedAsync(host, request);

        (await host.Harness.Consumed.Any<ReserveUnitsCommand>()).ShouldBeTrue();
        (await host.Harness.Consumed.Any<AssignCourierCommand>()).ShouldBeTrue();

        AssignCourierCommand assignCourier = host
            .Harness.Consumed.Select<AssignCourierCommand>()
            .Select(c => c.Context.Message)
            .First();

        assignCourier.OriginBloodBankId.ShouldBe(BankId);
        assignCourier.UnitIds.Count.ShouldBe(2);
        assignCourier.UnitIds.ToHashSet().SetEquals(unitIds).ShouldBeTrue();

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.InTransit);

        await host.Harness.Bus.Publish(
            new DeliveryCompletedIntegrationEvent(request.Id, DateTimeOffset.UtcNow)
        );

        BloodRequestStatus status = await host.WaitForStatusAsync(
            request.Id,
            BloodRequestStatus.Fulfilled
        );
        status.ShouldBe(BloodRequestStatus.Fulfilled);
    }

    [Fact]
    public async Task NoMatchingStock_Submitted_Fails()
    {
        await using SagaTestHost host = await CreateHostAsync(new SagaStubOptions());
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 0);

        await PublishSubmittedAsync(host, request);

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Failed);
        (await host.Harness.Consumed.Any<ReserveUnitsCommand>()).ShouldBeFalse();
    }

    [Fact]
    public async Task ReservationRejected_RematchesExcludingRejectedUnits()
    {
        var stub = new SagaStubOptions { RejectReservationAttempts = 1 };
        await using SagaTestHost host = await CreateHostAsync(stub);
        (BloodRequest request, List<Guid> unitIds) = await SeedRequestAsync(
            host,
            availableUnits: 4
        );

        await PublishSubmittedAsync(host, request);

        // Two reserve attempts: first rejected, second with the remaining (non-excluded) units.
        bool reachedSecondAttempt = false;
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var attempts = host.Harness.Consumed.Select<ReserveUnitsCommand>().ToList();
            if (attempts.Count >= 2)
            {
                reachedSecondAttempt = true;
                var firstAttemptUnits = attempts[0].Context.Message.UnitIds.ToHashSet();
                var secondAttemptUnits = attempts[1].Context.Message.UnitIds.ToHashSet();
                secondAttemptUnits.Overlaps(firstAttemptUnits).ShouldBeFalse();
                secondAttemptUnits.IsSubsetOf(unitIds.ToHashSet()).ShouldBeTrue();
                break;
            }

            await Task.Delay(50);
        }

        reachedSecondAttempt.ShouldBeTrue();
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.InTransit);
    }

    [Fact]
    public async Task ReservationRejected_BudgetExhausted_Fails()
    {
        var stub = new SagaStubOptions { RejectAllReservations = true };
        await using SagaTestHost host = await CreateHostAsync(stub, maxRematchAttempts: 1);
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 4);

        await PublishSubmittedAsync(host, request);

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Failed);
        var attempts = host.Harness.Consumed.Select<ReserveUnitsCommand>().ToList();
        attempts.Count.ShouldBe(2); // initial attempt + 1 re-match
    }

    [Fact]
    public async Task NoCourier_ReleasesUnitsAndRematches_WithinBudgetThenFails()
    {
        var stub = new SagaStubOptions { NoCourierAvailable = true };
        await using SagaTestHost host = await CreateHostAsync(stub, maxRematchAttempts: 1);
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Failed);

        var releases = host.Harness.Consumed.Select<ReleaseUnitsCommand>().ToList();
        releases.Count.ShouldBe(2);
        releases.All(r => r.Context.Message.RequestId == request.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task CourierTimeout_ReleasesUnitsAndRematches()
    {
        var stub = new SagaStubOptions { SuppressDispatchResponse = true };
        await using SagaTestHost host = await CreateHostAsync(stub);
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Dispatching);

        await host.Harness.Bus.Publish(new CourierAssignmentTimedOut(request.Id));

        (await host.Harness.Consumed.Any<ReleaseUnitsCommand>()).ShouldBeTrue();

        // After release the saga re-matches and reserves again (second ReserveUnitsCommand).
        bool reachedSecondAttempt = false;
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var attempts = host.Harness.Consumed.Select<ReserveUnitsCommand>().ToList();
            if (attempts.Count >= 2)
            {
                reachedSecondAttempt = true;
                break;
            }

            await Task.Delay(50);
        }

        reachedSecondAttempt.ShouldBeTrue();
    }

    [Fact]
    public async Task CancelDuringReserving_ReleasesUnitsAndCancels()
    {
        var stub = new SagaStubOptions { SuppressReserveResponse = true };
        await using SagaTestHost host = await CreateHostAsync(stub);
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Reserving);

        await host.Harness.Bus.Publish(
            new CancelBloodRequestCommand(request.Id, "Surgery rescheduled")
        );

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Cancelled);
        (await host.Harness.Consumed.Any<ReleaseUnitsCommand>()).ShouldBeTrue();
    }

    [Fact]
    public async Task CancelInTransit_IsIgnored()
    {
        await using SagaTestHost host = await CreateHostAsync(new SagaStubOptions());
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.InTransit);

        await host.Harness.Bus.Publish(new CancelBloodRequestCommand(request.Id, "Too late"));

        await Task.Delay(500);

        await using RequestsDbContext dbContext = new(host.CreateOptions());
        BloodRequest? stored = await dbContext
            .BloodRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.Id);

        stored.ShouldNotBeNull();
        stored.Status.ShouldBe(BloodRequestStatus.InTransit);
    }

    [Fact]
    public async Task DeadlineExceeded_DuringReserving_ReleasesUnitsAndFails()
    {
        var stub = new SagaStubOptions { SuppressReserveResponse = true };
        await using SagaTestHost host = await CreateHostAsync(stub);
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Reserving);

        await host.Harness.Bus.Publish(new DeadlineExceeded(request.Id));

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Failed);
        (await host.Harness.Consumed.Any<ReleaseUnitsCommand>()).ShouldBeTrue();
    }

    [Fact]
    public async Task DeliveryTimedOut_InTransit_FailsForManualReview()
    {
        await using SagaTestHost host = await CreateHostAsync(new SagaStubOptions());
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.InTransit);

        await host.Harness.Bus.Publish(new DeliveryTimedOut(request.Id));

        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Failed);
    }

    [Fact]
    public async Task DuplicateEventsAfterFulfilled_LeaveRequestFulfilled()
    {
        await using SagaTestHost host = await CreateHostAsync(new SagaStubOptions());
        (BloodRequest request, _) = await SeedRequestAsync(host, availableUnits: 2);

        await PublishSubmittedAsync(host, request);
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.InTransit);

        await host.Harness.Bus.Publish(
            new DeliveryCompletedIntegrationEvent(request.Id, DateTimeOffset.UtcNow)
        );
        await host.WaitForStatusAsync(request.Id, BloodRequestStatus.Fulfilled);

        // Duplicate/late deliveries against a finalized saga must have no effect.
        await host.Harness.Bus.Publish(
            new DeliveryCompletedIntegrationEvent(request.Id, DateTimeOffset.UtcNow)
        );
        await host.Harness.Bus.Publish(
            new CourierAssignedIntegrationEvent(request.Id, Guid.NewGuid(), DateTimeOffset.UtcNow)
        );

        await Task.Delay(500);

        await using RequestsDbContext dbContext = new(host.CreateOptions());
        BloodRequest? stored = await dbContext
            .BloodRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.Id);

        stored.ShouldNotBeNull();
        stored.Status.ShouldBe(BloodRequestStatus.Fulfilled);
    }
}
