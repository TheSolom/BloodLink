# Blood Request Fulfillment Saga — Flows

Phase 6 orchestrates hospital request fulfillment as a MassTransit state machine saga in the
Requests service (`services/requests/src/Requests.Api/Sagas/BloodRequestStateMachine.cs`,
ADR-0008). Saga state persists in the `requests.BloodRequestSagas` table; every transition also
drives the `BloodRequest` aggregate, whose domain events are published as
`BloodRequestStatusChangedIntegrationEvent` through the transactional outbox.

## State diagram

```mermaid
stateDiagram-v2
    [*] --> AwaitingMatchOutcome: BloodRequestSubmitted - matching evaluated
    AwaitingMatchOutcome --> Reserving: MatchingCompleted succeeded - ReserveUnitsCommand
    AwaitingMatchOutcome --> [*]: MatchingCompleted failed - MarkFailed, Finalize

    Reserving --> AwaitingMatchOutcome: ReservationRejected - exclude units and re-match within budget
    Reserving --> AwaitingMatchOutcome: ReservationRejected - budget exhausted, failed outcome
    Reserving --> Dispatching: UnitsReserved - AssignCourierCommand, schedule courier timeout

    Dispatching --> InTransit: CourierAssigned - schedule delivery timeout
    Dispatching --> Releasing: NoCourierAvailable or courier timeout - ReleaseUnitsCommand
    Releasing --> AwaitingMatchOutcome: UnitsReleased - re-match or fail within budget

    InTransit --> [*]: DeliveryCompleted - MarkFulfilled, Finalize
    InTransit --> [*]: Delivery timeout - MarkFailed for manual review, Finalize

    AwaitingMatchOutcome --> [*]: CancelBloodRequestCommand - Cancel, Finalize
    Reserving --> [*]: CancelBloodRequestCommand - release units, Cancel, Finalize
    Dispatching --> [*]: CancelBloodRequestCommand - release units, Cancel, Finalize
    Releasing --> [*]: CancelBloodRequestCommand - Cancel, Finalize

    AwaitingMatchOutcome --> [*]: DeadlineExceeded - MarkFailed, Finalize
    Reserving --> [*]: DeadlineExceeded - release units, MarkFailed, Finalize
    Dispatching --> [*]: DeadlineExceeded - release units, MarkFailed, Finalize
    Releasing --> [*]: DeadlineExceeded - MarkFailed, Finalize
    InTransit --> [*]: DeadlineExceeded - MarkFailed, Finalize
```

Cancellation is **not** handled in `InTransit`: the cancel slice refuses it synchronously
(`request.cannot_cancel_in_transit`) and the saga ignores late cancel commands in that state.

Timeouts are durable: scheduled through the RabbitMQ delayed-message exchange
(`UseDelayedMessageScheduler`), so they survive Requests and broker restarts (ADR-0008).
A timeout that fires after the saga finalized correlates to a missing instance and is discarded.

## Sequence diagram (happy path)

```mermaid
sequenceDiagram
    participant H as Hospital via HTTP
    participant R as Requests.Api
    participant Saga as Fulfillment Saga
    participant RM as Requests Read Model
    participant I as Inventory
    participant D as Dispatch - Phase 7, stub in tests

    H->>R: POST /requests with Idempotency-Key
    R->>R: Save BloodRequest and outbox events
    R-->>Saga: BloodRequestSubmittedIntegrationEvent
    Saga->>RM: GetAvailableCandidateUnits
    Saga->>Saga: IMatchingPolicy.Match - aggregate to Matching
    Saga-->>Saga: MatchingCompleted self-published via outbox
    Saga->>I: ReserveUnitsCommand - aggregate to Reserving
    I-->>Saga: UnitsReservedIntegrationEvent
    Saga->>Saga: aggregate to Dispatching, schedule courier timeout
    Saga->>D: AssignCourierCommand
    D-->>Saga: CourierAssignedIntegrationEvent
    Saga->>Saga: aggregate to InTransit, schedule delivery timeout
    D-->>Saga: DeliveryCompletedIntegrationEvent
    Saga->>Saga: aggregate to Fulfilled, Finalize
```

## Failure and compensation paths

| Scenario                                                 | Saga reaction                                                                                 | Aggregate outcome                |
| -------------------------------------------------------- | --------------------------------------------------------------------------------------------- | -------------------------------- |
| No suitable stock at matching                            | `MatchingCompleted` (failed)                                                                | `Failed` (no-match reason)     |
| `ReservationRejected` (stale read model / concurrency) | Exclude `UnavailableUnitIds`, re-match; after `Saga:MaxRematchAttempts` re-matches, fail  | `Failed` when budget exhausted |
| `NoCourierAvailable` or courier timeout in Dispatching | `ReleaseUnitsCommand`, wait `UnitsReleased`, re-match within the same attempt budget      | `Failed` when budget exhausted |
| Cancel (any state except InTransit)                      | Release reserved units if held, then cancel                                                   | `Cancelled`                    |
| `NeededBy` deadline reached (scheduled timeout)        | Release reserved units if held, then fail                                                     | `Failed` ("deadline exceeded") |
| Delivery overdue (scheduled timeout in InTransit)        | Fail for manual review; units are with the courier, so nothing to release                     | `Failed` ("delivery overdue")  |
| Duplicate / out-of-order delivery                        | Unhandled in current state or finalized instance → discarded; EF inbox dedupes in production | No duplicate effect              |

## Configuration

`Saga` section (see `appsettings.Development.json`):

| Setting                      | Default | Meaning                                                                  |
| ---------------------------- | ------- | ------------------------------------------------------------------------ |
| `MaxRematchAttempts`       | 3       | Re-match budget shared by reservation rejections and no-courier outcomes |
| `CourierAssignmentTimeout` | 2 min   | How long Dispatching waits for a courier before releasing + re-matching  |
| `DeliveryTimeout`          | 30 min  | How long InTransit may last before the request is flagged failed         |

## Testing

- **Harness tests** (`services/requests/tests/Requests.UnitTests/Sagas`): every transition and
  compensation path, with stub Inventory/Dispatch consumers. Timeout events are published
  directly to simulate the scheduler.
- **Integration tests** (`FulfillmentSagaIntegrationTests`): real RabbitMQ + SQL Server —
  full submit-to-fulfilled flow, real `NeededBy` deadline scheduling via the delayed exchange,
  and restart resume (courier timeout scheduled before a host restart fires into the new host).
