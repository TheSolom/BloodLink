using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Requests.Api.Infrastructure.Messaging;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Contracts;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.ValueObjects;
using BloodLink.Requests.UnitTests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace BloodLink.Requests.UnitTests.Messaging;

public class RequestsDomainEventOutboxInterceptorTests
{
    private sealed class FakeEventPublisher : IEventPublisher
    {
        public List<object> PublishedMessages { get; } = [];

        public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default)
            where T : class
        {
            PublishedMessages.Add(message);
            return Task.CompletedTask;
        }

        public Task PublishBatchAsync<T>(
            IEnumerable<T> messages,
            CancellationToken cancellationToken = default
        )
            where T : class
        {
            PublishedMessages.AddRange(messages);
            return Task.CompletedTask;
        }
    }

    private static (RequestsDbContext DbContext, FakeTimeProvider TimeProvider) CreateContext()
    {
        DbContextOptions<RequestsDbContext> options =
            new DbContextOptionsBuilder<RequestsDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        var timeProvider = new FakeTimeProvider(
            new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero)
        );
        return (new RequestsDbContext(options), timeProvider);
    }

    private static BloodRequest CreateSubmittedRequest(FakeTimeProvider timeProvider)
    {
        return BloodRequest.Submit(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new GeoLocation(51.5, -0.12),
            new BloodRequestDetails(
                BloodType.OPositive,
                BloodComponent.RedCells,
                UnitsNeeded: 2,
                RequestUrgency.Urgent,
                timeProvider.GetUtcNow().AddHours(4)
            ),
            "interceptor-test-key",
            timeProvider
        );
    }

    [Fact]
    public async Task DispatchDomainEventsAsync_WhenRequestSubmitted_ShouldPublishSubmittedAndStatusChanged()
    {
        (RequestsDbContext dbContext, FakeTimeProvider timeProvider) = CreateContext();
        var fakePublisher = new FakeEventPublisher();
        var interceptor = new DomainEventOutboxInterceptor(fakePublisher);

        BloodRequest request = CreateSubmittedRequest(timeProvider);
        dbContext.BloodRequests.Add(request);

        await interceptor.DispatchDomainEventsAsync(dbContext);

        BloodRequestSubmittedIntegrationEvent submitted = fakePublisher
            .PublishedMessages.OfType<BloodRequestSubmittedIntegrationEvent>()
            .Single();
        submitted.RequestId.ShouldBe(request.Id);
        submitted.BloodType.ShouldBe("O+");
        submitted.Component.ShouldBe("RedCells");
        submitted.Urgency.ShouldBe("Urgent");
        submitted.UnitsNeeded.ShouldBe(2);
        submitted.NeededBy.ShouldBe(request.NeededBy);

        BloodRequestStatusChangedIntegrationEvent statusChanged = fakePublisher
            .PublishedMessages.OfType<BloodRequestStatusChangedIntegrationEvent>()
            .Single();
        statusChanged.RequestId.ShouldBe(request.Id);
        statusChanged.Status.ShouldBe("Submitted");

        request.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchDomainEventsAsync_WhenStatusTransitions_ShouldPublishStatusChangedPerTransition()
    {
        (RequestsDbContext dbContext, FakeTimeProvider timeProvider) = CreateContext();
        var fakePublisher = new FakeEventPublisher();
        var interceptor = new DomainEventOutboxInterceptor(fakePublisher);

        BloodRequest request = CreateSubmittedRequest(timeProvider);
        dbContext.BloodRequests.Add(request);

        // Each transition is saved separately in production (one saga activity per save),
        // so dispatch per transition here.
        await interceptor.DispatchDomainEventsAsync(dbContext);
        request.StartMatching();
        await interceptor.DispatchDomainEventsAsync(dbContext);
        request.StartReserving([Guid.NewGuid(), Guid.NewGuid()]);
        await interceptor.DispatchDomainEventsAsync(dbContext);

        var statusChanges = fakePublisher
            .PublishedMessages.OfType<BloodRequestStatusChangedIntegrationEvent>()
            .ToList();
        statusChanges.Count.ShouldBe(3);
        statusChanges.Select(s => s.Status).ShouldBe(["Submitted", "Matching", "Reserving"]);
    }
}
