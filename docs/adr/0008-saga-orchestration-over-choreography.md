# ADR-0008: Saga Orchestration over Choreography

* **Status:** Accepted
* **Date:** 2027-01-01
* **Decision Makers:** Core Engineering Team

---

## Context

A hospital blood request moves through a multi-step, multi-service fulfillment flow: match candidate units (Requests), reserve them all-or-nothing (Inventory), assign a courier and deliver (Dispatch). Any step can fail — a reservation can be rejected because the local read model was stale, no courier may be available, the request can be cancelled mid-flight, or the `NeededBy` deadline can pass — and each failure needs a defined compensation (re-match excluding rejected units, release reserved units, fail the request).

Two coordination styles are available:

1. **Choreography:** services react to each other's events independently; no service owns the fulfillment flow as a whole.
2. **Orchestration:** one stateful coordinator (a saga) owns the flow, issues commands, and reacts to outcomes.

## Decision

We decide to implement fulfillment as an **orchestrated saga** in the Requests service (`Requests.Api/Sagas/BloodRequestStateMachine`, MassTransit state machine):

1. **Single owner of the flow.** The saga is initiated by `BloodRequestSubmittedIntegrationEvent` (published through the Requests transactional outbox when a request is accepted) and is the only component that decides the next step: run matching, reserve, assign a courier, release and re-match, fail, or cancel.
2. **EF-persisted saga state in RequestsDb.** The saga instance is stored in the `requests` schema (`BloodRequestSagas`) through MassTransit's EF Core saga repository, sharing the DbContext (and transaction/outbox) with the `BloodRequest` aggregate. Saga activities load the aggregate, call domain methods, publish commands, and save — so aggregate state and saga state never diverge silently.
3. **Durable timeouts via the RabbitMQ delayed-message exchange.** Courier-wait, delivery-overdue, and the `NeededBy` deadline are scheduled saga timeouts delivered by the broker's delayed exchange (`UseDelayedMessageScheduler`), configured on the existing `masstransit/rabbitmq` image which ships the plugin enabled. Scheduled messages survive both a Requests restart and a broker restart (data volume), unlike in-memory scheduling.
4. **Compensation is explicit and bounded.** Reservation rejection excludes the rejected units and re-matches up to `SagaOptions.MaxRematchAttempts`, then fails the request. No-courier (event or timeout) releases the reserved units, waits for `UnitsReleased`, then re-matches within the same budget. Cancellation and deadline expiry release any reserved units before failing/cancelling. Cancellation after `InTransit` is refused (domain rule, also guarded synchronously in the cancel slice).
5. **Timeout messages arriving after completion are harmless.** The saga is finalized on Fulfilled/Failed/Cancelled, so late timeout deliveries correlate to a missing instance and are discarded.

## Alternatives Considered

- **Choreography:** Rejected. With compensation paths this deep (release → re-match → re-reserve loops with retry budgets), pure choreography scatters the flow across every service, makes the end-to-end state impossible to inspect in one place, and duplicates retry-budget logic in each participant.
- **Quartz-backed scheduler:** Rejected for now. It is durable and broker-independent, but adds a scheduler service, its own job-store tables, and operational surface to run and test. The RabbitMQ delayed exchange already deployed for messaging provides the same durability for this project's scale; Quartz remains the fallback if broker-based scheduling ever becomes a limitation.
- **In-memory saga scheduling:** Rejected. Scheduled timeouts would be lost on restart, and Phase 6 explicitly requires the saga to resume after a service restart — proven by an integration test that kills the host mid-saga.

## Consequences

### Positive

- **One inspectable flow:** the saga instance row shows exactly where a request is, how many re-match attempts it consumed, which units are excluded, and which bank/courier are involved (`docs/saga-flows.md`).
- **Restart-safe:** saga state (EF), outbound messages (transactional outbox), and scheduled timeouts (delayed exchange) all survive a Requests restart; an integration test proves the courier timeout scheduled before a restart fires into the new host instance.
- **Bounded failure handling:** every failure scenario in section 6 of the project plan has an automated test (harness unit tests for each transition/compensation, Testcontainers integration tests for cross-broker flow, deadline scheduling, and restart resume).

### Negative / Trade-offs

- **Requests becomes a coordination point:** its availability gates fulfillment progression (though request submission and matching remain available; only saga steps stall). Acceptable at this scale — Requests already owns the request lifecycle.
- **Broker-coupled scheduling:** timeouts depend on the delayed-message exchange being enabled in the RabbitMQ image. The pinned `masstransit/rabbitmq` image enables it (verified), but this is now an operational requirement to protect when upgrading the image.
- **Saga/aggregate dual state:** the saga mirrors some aggregate-adjacent data (assigned/excluded unit IDs, chosen bank). Activities keep them in sync within one DbContext transaction, but the duplication must be maintained consciously when either side changes.
