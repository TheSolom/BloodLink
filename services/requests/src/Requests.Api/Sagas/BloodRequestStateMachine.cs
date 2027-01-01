using System.Text.Json;
using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Dispatch.Contracts;
using BloodLink.Inventory.Contracts;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Api.Infrastructure.Persistence.ReadModels;
using BloodLink.Requests.Contracts;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.Matching;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BloodLink.Requests.Api.Sagas;

/// <summary>
/// Fulfillment saga for a <see cref="BloodRequest"/> (Phase 6, ADR-0008): orchestrates
/// Matching → Reserving → Dispatching → InTransit → Fulfilled across Inventory and Dispatch,
/// with re-matching on reservation rejection, compensation (unit release) on no-courier,
/// cancellation and deadline expiry, and scheduled timeouts throughout.
///
/// Activities load the aggregate in their own scope, call domain methods, publish commands via
/// <see cref="IEventPublisher"/> (transactional outbox in production) and save — the saga instance
/// itself is persisted by the MassTransit EF Core saga repository in the same DbContext.
/// The parameterless constructor exists for EF Core model building (ConfigureSagaStateMachine);
/// the DI constructor is used when MassTransit creates the state machine.
/// </summary>
public class BloodRequestStateMachine : MassTransitStateMachine<BloodRequestSagaState>
{
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly SagaOptions _options;
    private readonly TimeProvider _timeProvider;

    public BloodRequestStateMachine()
    {
        _options = new SagaOptions();
        _timeProvider = TimeProvider.System;
        ConfigureStateMachine();
    }

    public BloodRequestStateMachine(
        IServiceScopeFactory scopeFactory,
        IOptions<SagaOptions> options,
        TimeProvider timeProvider
    )
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _timeProvider = timeProvider;
        ConfigureStateMachine();
    }

    public State AwaitingMatchOutcome { get; private set; } = null!;
    public State Reserving { get; private set; } = null!;
    public State Dispatching { get; private set; } = null!;
    public State Releasing { get; private set; } = null!;
    public State InTransit { get; private set; } = null!;

    public Event<BloodRequestSubmittedIntegrationEvent> BloodRequestSubmitted
    {
        get;
        private set;
    } = null!;
    public Event<UnitsReservedIntegrationEvent> UnitsReserved { get; private set; } = null!;
    public Event<ReservationRejectedIntegrationEvent> ReservationRejected { get; private set; } =
        null!;
    public Event<UnitsReleasedIntegrationEvent> UnitsReleased { get; private set; } = null!;
    public Event<CourierAssignedIntegrationEvent> CourierAssigned { get; private set; } = null!;
    public Event<NoCourierAvailableIntegrationEvent> NoCourierAvailable { get; private set; } =
        null!;
    public Event<DeliveryCompletedIntegrationEvent> DeliveryCompleted { get; private set; } = null!;
    public Event<CancelBloodRequestCommand> CancelRequested { get; private set; } = null!;
    public Event<MatchingCompleted> MatchingCompleted { get; private set; } = null!;

    public Schedule<BloodRequestSagaState, DeadlineExceeded> DeadlineSchedule
    {
        get;
        private set;
    } = null!;
    public Schedule<BloodRequestSagaState, CourierAssignmentTimedOut> CourierTimeoutSchedule
    {
        get;
        private set;
    } = null!;
    public Schedule<BloodRequestSagaState, DeliveryTimedOut> DeliveryTimeoutSchedule
    {
        get;
        private set;
    } = null!;

    private void ConfigureStateMachine()
    {
        InstanceState(x => x.CurrentState);

        Schedule(
            () => DeadlineSchedule,
            instance => instance.DeadlineScheduleTokenId,
            s =>
            {
                s.Received = r => r.CorrelateById(context => context.Message.CorrelationId);
            }
        );
        Schedule(
            () => CourierTimeoutSchedule,
            instance => instance.CourierTimeoutScheduleTokenId,
            s =>
            {
                s.Delay = _options.CourierAssignmentTimeout;
                s.Received = r => r.CorrelateById(context => context.Message.CorrelationId);
            }
        );
        Schedule(
            () => DeliveryTimeoutSchedule,
            instance => instance.DeliveryTimeoutScheduleTokenId,
            s =>
            {
                s.Delay = _options.DeliveryTimeout;
                s.Received = r => r.CorrelateById(context => context.Message.CorrelationId);
            }
        );

        Event(() => BloodRequestSubmitted, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => UnitsReserved, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => ReservationRejected, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => UnitsReleased, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => CourierAssigned, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => NoCourierAvailable, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => DeliveryCompleted, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => CancelRequested, e => e.CorrelateById(m => m.Message.RequestId));
        Event(() => MatchingCompleted, e => e.CorrelateById(m => m.Message.CorrelationId));

        async Task cancelHandler(
            BehaviorContext<BloodRequestSagaState, CancelBloodRequestCommand> context
        )
        {
            await HandleCancelAsync(
                context.Saga,
                context.Message.Reason,
                context.CancellationToken
            );
        }

        Initially(
            When(BloodRequestSubmitted)
                .Then(context => context.Saga.NeededBy = context.Message.NeededBy)
                .ThenAsync(async context =>
                {
                    MatchEvaluation evaluation = await EvaluateMatchingAsync(
                        context.Saga.CorrelationId,
                        new HashSet<Guid>(),
                        context.CancellationToken
                    );
                    StorePendingOutcome(context.Saga, evaluation);
                })
                .Schedule(
                    DeadlineSchedule,
                    context => new DeadlineExceeded(context.Saga.CorrelationId),
                    context => context.Saga.NeededBy - _timeProvider.GetUtcNow()
                )
                .TransitionTo(AwaitingMatchOutcome)
                .ThenAsync(async context =>
                    await PublishMatchingCompletedAsync(context.Saga, context.CancellationToken)
                )
        );

        DuringAny(
            When(DeadlineSchedule.Received)
                .ThenAsync(async context =>
                {
                    if (context.Saga.UnitsReservedWithInventory)
                    {
                        await PublishReleaseAsync(context.Saga, context.CancellationToken);
                    }

                    await FailRequestAsync(
                        context.Saga.CorrelationId,
                        "Request deadline (NeededBy) exceeded.",
                        context.CancellationToken
                    );
                })
                .Finalize()
        );

        During(
            AwaitingMatchOutcome,
            When(MatchingCompleted, context => context.Message.Succeeded)
                .ThenAsync(async context =>
                    await ApplyMatchSuccessAsync(context.Saga, context.CancellationToken)
                )
                .TransitionTo(Reserving),
            When(MatchingCompleted, context => !context.Message.Succeeded)
                .ThenAsync(async context =>
                    await FailRequestAsync(
                        context.Saga.CorrelationId,
                        context.Saga.PendingMatchFailureReason
                            ?? context.Message.FailureReason
                            ?? "Matching failed.",
                        context.CancellationToken
                    )
                )
                .Finalize()
        );

        During(
            Reserving,
            When(ReservationRejected)
                .ThenAsync(async context =>
                {
                    var excluded = ParseUnitIds(context.Saga.ExcludedUnitIdsJson).ToHashSet();
                    foreach (Guid unitId in context.Message.UnavailableUnitIds)
                    {
                        excluded.Add(unitId);
                    }

                    context.Saga.ExcludedUnitIdsJson = SerializeUnitIds(excluded);
                    context.Saga.AttemptCount++;
                    await EvaluateAndStorePendingAsync(context.Saga, context.CancellationToken);
                })
                .TransitionTo(AwaitingMatchOutcome)
                .ThenAsync(async context =>
                    await PublishMatchingCompletedAsync(context.Saga, context.CancellationToken)
                ),
            When(UnitsReserved)
                .ThenAsync(async context =>
                    await HandleUnitsReservedAsync(context.Saga, context.CancellationToken)
                )
                .Schedule(CourierTimeoutSchedule, context => new CourierAssignmentTimedOut(
                    context.Saga.CorrelationId
                ))
                .TransitionTo(Dispatching),
            When(CancelRequested).ThenAsync(cancelHandler).Finalize()
        );

        During(AwaitingMatchOutcome, When(CancelRequested).ThenAsync(cancelHandler).Finalize());

        During(
            Dispatching,
            When(CourierAssigned)
                .ThenAsync(async context =>
                {
                    context.Saga.CourierId = context.Message.CourierId;
                    context.Saga.UnitsReservedWithInventory = false;
                    using IServiceScope scope = CreateScope();
                    RequestsDbContext dbContext =
                        scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
                    BloodRequest? request = await LoadRequestAsync(
                        dbContext,
                        context.Saga.CorrelationId,
                        context.CancellationToken
                    );
                    if (request is { Status: BloodRequestStatus.Dispatching })
                    {
                        request.MarkInTransit();
                        await dbContext.SaveChangesAsync(context.CancellationToken);
                    }
                })
                .Schedule(DeliveryTimeoutSchedule, context => new DeliveryTimedOut(
                    context.Saga.CorrelationId
                ))
                .TransitionTo(InTransit),
            When(NoCourierAvailable)
                .ThenAsync(async context =>
                    await PublishReleaseAsync(context.Saga, context.CancellationToken)
                )
                .TransitionTo(Releasing),
            When(CourierTimeoutSchedule.Received)
                .ThenAsync(async context =>
                    await PublishReleaseAsync(context.Saga, context.CancellationToken)
                )
                .TransitionTo(Releasing),
            When(CancelRequested).ThenAsync(cancelHandler).Finalize()
        );

        During(
            Releasing,
            When(UnitsReleased)
                .ThenAsync(async context =>
                {
                    context.Saga.AssignedUnitIdsJson = "[]";
                    context.Saga.AttemptCount++;
                    await EvaluateAndStorePendingAsync(context.Saga, context.CancellationToken);
                })
                .TransitionTo(AwaitingMatchOutcome)
                .ThenAsync(async context =>
                    await PublishMatchingCompletedAsync(context.Saga, context.CancellationToken)
                ),
            When(CancelRequested).ThenAsync(cancelHandler).Finalize()
        );

        During(
            InTransit,
            When(DeliveryCompleted)
                .ThenAsync(async context =>
                {
                    using IServiceScope scope = CreateScope();
                    RequestsDbContext dbContext =
                        scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
                    BloodRequest? request = await LoadRequestAsync(
                        dbContext,
                        context.Saga.CorrelationId,
                        context.CancellationToken
                    );
                    if (request is { Status: BloodRequestStatus.InTransit })
                    {
                        request.MarkFulfilled();
                        await dbContext.SaveChangesAsync(context.CancellationToken);
                    }
                })
                .Finalize(),
            When(DeliveryTimeoutSchedule.Received)
                .ThenAsync(async context =>
                    await FailRequestAsync(
                        context.Saga.CorrelationId,
                        "Delivery overdue; flagged for manual review.",
                        context.CancellationToken
                    )
                )
                .Finalize()
        );
    }

    private IServiceScope CreateScope() =>
        _scopeFactory?.CreateScope()
        ?? throw new InvalidOperationException(
            "BloodRequestStateMachine was created without dependency injection (design-time model building only)."
        );

    private async Task EvaluateAndStorePendingAsync(
        BloodRequestSagaState instance,
        CancellationToken cancellationToken
    )
    {
        if (instance.AttemptCount > _options.MaxRematchAttempts)
        {
            StorePendingOutcome(
                instance,
                MatchEvaluation.Failed(
                    $"Reservation re-matching budget exhausted after {instance.AttemptCount} attempts."
                )
            );
            return;
        }

        var excluded = ParseUnitIds(instance.ExcludedUnitIdsJson).ToHashSet();
        MatchEvaluation evaluation = await EvaluateMatchingAsync(
            instance.CorrelationId,
            excluded,
            cancellationToken
        );
        StorePendingOutcome(instance, evaluation);
    }

    private static void StorePendingOutcome(
        BloodRequestSagaState instance,
        MatchEvaluation evaluation
    )
    {
        instance.PendingMatchSucceeded = evaluation.Succeeded;
        instance.PendingMatchFailureReason = evaluation.FailureReason;
        instance.PendingUnitIdsJson = SerializeUnitIds(evaluation.UnitIds);
        instance.ChosenBankId = evaluation.BankId;
        instance.BankLatitude = evaluation.BankLatitude;
        instance.BankLongitude = evaluation.BankLongitude;
        instance.AssignedUnitIdsJson = "[]";
        instance.UnitsReservedWithInventory = false;
    }

    private async Task<MatchEvaluation> EvaluateMatchingAsync(
        Guid requestId,
        IReadOnlySet<Guid> excludedUnitIds,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        IStockReadModelService readModelService =
            scope.ServiceProvider.GetRequiredService<IStockReadModelService>();
        IMatchingPolicy matchingPolicy =
            scope.ServiceProvider.GetRequiredService<IMatchingPolicy>();
        MatchingOptions matchingOptions = scope.ServiceProvider.GetService<MatchingOptions>()
            ?? new MatchingOptions();
        TimeProvider timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        BloodRequest? request = await LoadRequestAsync(dbContext, requestId, cancellationToken);
        if (request == null)
        {
            return MatchEvaluation.Failed($"Blood request '{requestId}' was not found.");
        }

        bool mutated = false;
        if (request.Status == BloodRequestStatus.Submitted)
        {
            request.StartMatching();
            mutated = true;
        }
        else if (request.Status is BloodRequestStatus.Reserving or BloodRequestStatus.Dispatching)
        {
            request.ReturnToMatching();
            mutated = true;
        }
        else if (request.Status != BloodRequestStatus.Matching)
        {
            return MatchEvaluation.Failed(
                $"Blood request '{requestId}' is in status '{request.Status}' and cannot be matched."
            );
        }

        if (mutated)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        IReadOnlyList<CandidateUnitSnapshot> candidates =
            await readModelService.GetAvailableCandidateUnitsAsync(cancellationToken);
        MatchResult result = matchingPolicy.Match(
            request,
            candidates,
            timeProvider.GetUtcNow(),
            excludedUnitIds,
            matchingOptions
        );

        return result.IsSuccess
            ? new MatchEvaluation(
                true,
                result.AssignedUnitIds.ToList(),
                result.ChosenBankId,
                result.ChosenBankLocation?.Latitude,
                result.ChosenBankLocation?.Longitude,
                null
            )
            : MatchEvaluation.Failed(
                result.ReasonDescription ?? "No suitable stock found for the request."
            );
    }

    private async Task ApplyMatchSuccessAsync(
        BloodRequestSagaState instance,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        IEventPublisher publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        BloodRequest? request = await LoadRequestAsync(
            dbContext,
            instance.CorrelationId,
            cancellationToken
        );
        if (request == null)
        {
            return;
        }

        List<Guid> unitIds = ParseUnitIds(instance.PendingUnitIdsJson);
        if (request.Status == BloodRequestStatus.Submitted)
        {
            request.StartMatching();
        }

        if (request.Status is BloodRequestStatus.Reserving or BloodRequestStatus.Dispatching)
        {
            request.ReturnToMatching();
        }

        request.StartReserving(unitIds);
        instance.AssignedUnitIdsJson = instance.PendingUnitIdsJson;
        instance.UnitsReservedWithInventory = true;

        await publisher.PublishAsync(
            new ReserveUnitsCommand(instance.CorrelationId, unitIds),
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task HandleUnitsReservedAsync(
        BloodRequestSagaState instance,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        IEventPublisher publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        BloodRequest? request = await LoadRequestAsync(
            dbContext,
            instance.CorrelationId,
            cancellationToken
        );
        if (request == null)
        {
            return;
        }

        if (request.Status == BloodRequestStatus.Reserving)
        {
            request.StartDispatching();
        }

        List<Guid> unitIds = ParseUnitIds(instance.AssignedUnitIdsJson);
        await publisher.PublishAsync(
            new AssignCourierCommand(
                instance.CorrelationId,
                unitIds,
                instance.ChosenBankId ?? Guid.Empty,
                instance.BankLatitude ?? 0,
                instance.BankLongitude ?? 0,
                request.HospitalLocation.Latitude,
                request.HospitalLocation.Longitude
            ),
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task PublishReleaseAsync(
        BloodRequestSagaState instance,
        CancellationToken cancellationToken
    )
    {
        List<Guid> unitIds = ParseUnitIds(instance.AssignedUnitIdsJson);
        if (unitIds.Count == 0)
        {
            return;
        }

        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        IEventPublisher publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
        await publisher.PublishAsync(
            new ReleaseUnitsCommand(instance.CorrelationId, unitIds),
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task HandleCancelAsync(
        BloodRequestSagaState instance,
        string reason,
        CancellationToken cancellationToken
    )
    {
        if (instance.UnitsReservedWithInventory)
        {
            await PublishReleaseAsync(instance, cancellationToken);
        }

        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        BloodRequest? request = await LoadRequestAsync(
            dbContext,
            instance.CorrelationId,
            cancellationToken
        );
        if (
            request == null
            || request.Status
                is BloodRequestStatus.Fulfilled
                    or BloodRequestStatus.Failed
                    or BloodRequestStatus.Cancelled
                    or BloodRequestStatus.InTransit
        )
        {
            return;
        }

        request.Cancel(reason);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task FailRequestAsync(
        Guid requestId,
        string reason,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        BloodRequest? request = await LoadRequestAsync(dbContext, requestId, cancellationToken);
        if (
            request == null
            || request.Status
                is BloodRequestStatus.Fulfilled
                    or BloodRequestStatus.Failed
                    or BloodRequestStatus.Cancelled
        )
        {
            return;
        }

        request.MarkFailed(reason);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task PublishMatchingCompletedAsync(
        BloodRequestSagaState instance,
        CancellationToken cancellationToken
    )
    {
        using IServiceScope scope = CreateScope();
        RequestsDbContext dbContext = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
        IEventPublisher publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
        await publisher.PublishAsync(
            new MatchingCompleted(
                instance.CorrelationId,
                instance.PendingMatchSucceeded,
                instance.PendingMatchFailureReason
            ),
            cancellationToken
        );
        // Flush the EF outbox row written for this scope; without SaveChanges the message is lost.
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static Task<BloodRequest?> LoadRequestAsync(
        RequestsDbContext dbContext,
        Guid requestId,
        CancellationToken cancellationToken
    ) => dbContext.BloodRequests.FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken);

    private static List<Guid> ParseUnitIds(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<Guid>>(json) ?? [];

    private static string SerializeUnitIds(IEnumerable<Guid> unitIds) =>
        JsonSerializer.Serialize(unitIds.ToList());

    private sealed record MatchEvaluation(
        bool Succeeded,
        List<Guid> UnitIds,
        Guid? BankId,
        double? BankLatitude,
        double? BankLongitude,
        string? FailureReason
    )
    {
        public static MatchEvaluation Failed(string reason) =>
            new(false, [], null, null, null, reason);
    }
}
