# Payment saga with Wolverine

A customer sends money from their account to a beneficiary. Three services:

- **Transfers** – HTTP API and saga orchestrator
- **Accounts** – reserves, settles and releases funds
- **Payments** – simulated bank that accepts, rejects or never answers

They talk over RabbitMQ. Each service has its own PostgreSQL database. [Wolverine](https://wolverinefx.net) handles
saga storage (EF Core), the durable inbox/outbox and the timeouts. The transitions use
[Stateless](https://github.com/dotnet-state-machine/stateless).

```mermaid
sequenceDiagram
    participant T as Transfers
    participant A as Accounts
    participant P as Payments
    T->>A: ReserveFunds
    A-->>T: FundsReserved
    T->>P: SubmitPayment
    P-->>T: PaymentAccepted (pivot)
    T->>A: SettleFunds
    A-->>T: FundsSettled
```

The reservation can be undone, so it runs first. Once Payments accepts, the money is gone, so from there the saga only
moves forward and settlement is retried with capped backoff until it succeeds or the resend limits are reached. A payment timeout doesn't release funds straight away. The
bank may still have accepted, so Transfers sends `CancelPayment` and waits for the bank's answer. Payments keeps the
first decision it stores. A step that keeps getting no answer, or whose command a participant refuses, stops and is
flagged for an operator instead of failing the transfer.

## Saga states

```mermaid
flowchart LR
    Start([POST /transfers]) -->|ReserveFunds| Reserve[ReservingFunds]
    Reserve -->|"FundsReserved / SubmitPayment"| Submit[SubmittingPayment]
    Submit -->|"PaymentAccepted / SettleFunds"| Settle[SettlingFunds]
    Settle -->|FundsSettled| Completed([Completed])

    Reserve -->|FundsReservationFailed| Failed([Failed])
    Reserve -->|"TransferTimedOut / ReleaseFunds"| Release[ReleasingFunds]
    Submit -->|"PaymentRejected / ReleaseFunds"| Release
    Submit -->|"TransferTimedOut / CancelPayment"| Cancel[CancellingPayment]
    Cancel -->|"PaymentAccepted / SettleFunds"| Settle
    Cancel -->|"PaymentRejected or PaymentCancelled / ReleaseFunds"| Release
    Release -->|FundsReleased| Failed

    Cancel -.->|"TransferTimedOut / retry"| Cancel
    Settle -.->|"TransferTimedOut / retry"| Settle
    Release -.->|"TransferTimedOut / retry"| Release

    classDef success fill:#dcfce7,stroke:#16a34a,color:#14532d
    classDef failure fill:#fee2e2,stroke:#dc2626,color:#7f1d1d
    classDef recovery fill:#fef3c7,stroke:#d97706,color:#78350f
    class Completed success
    class Failed failure
    class Cancel,Release recovery
```

A reservation timeout goes to `ReleasingFunds` instead of failing straight away, because the reserve may have gone
through even though its reply was lost. A late or duplicate reply that no longer fits the current state is ignored.

The three retrying states (dotted) never fail a transfer on their own. When a step runs out of resends, or Accounts
refuses its command as inconsistent with what it stored (`FundsCommandRefused`), the timer stops and the transfer gets
an `attention` flag (`StepExhausted` or `ParticipantRefused`); the API then reports the outcome as `NeedsAttention`.
That outcome is not final: if the expected reply still arrives, the saga moves on and the flag clears. This only
happens by itself if the command or reply is still in a queue, for example while a participant is down. If it went
to a `*-error` queue (the handler kept failing), nothing resends it: an operator has to move it back to its original
queue. Every command is idempotent, so that is safe.

A separate `inconsistent` flag records a recognised contradictory reply, such as `PaymentRejected` for a transfer
that already completed, or a refused command. It never clears. A contradictory reply doesn't change the state, the
timer or the outcome: the path the transfer already committed to still finishes. A refused command does stop the
timer and set `NeedsAttention`, as described above. "Recognised" means the pairs in
`ContradictsCommittedOutcome` plus refusals, not every contradiction one could imagine.

## Timeouts and resends

Each waiting state has a reply timeout. In the three retrying states the command is resent with capped exponential
backoff and "equal jitter": for resend `n` the cap is `d = min(MaxResendDelay, reply × 2^n)` and the wait is a random
value in `[max(reply, d/2), d)`. The first wait is the plain reply timeout. Jitter keeps resends apart even at the cap,
for example after Transfers restarts and every overdue timer fires at once.

| Setting (`SagaTimeouts:`) | Default | Meaning |
|---|---|---|
| `AccountsReply` | 10 s in compose | Wait for Accounts, and the TTL of `ReserveFunds` |
| `PaymentsReply` | 15 s in compose | Wait for Payments, and the TTL of `SubmitPayment` |
| `MaxStepAttempts` | 8 | Resends per step before it stops with `StepExhausted` |
| `MaxResendDelay` | 5 min | Cap on the wait between resends (never below the reply timeout) |
| `MaxResendAge` | 1 h | How long after creation resends continue automatically. Age never makes a transfer `Failed` |
| `WatchdogInterval` | 30 s | How often the watchdog looks for overdue timers |
| `WatchdogGrace` | 30 s | How overdue a timer must be before the watchdog fires it |

With the defaults a step stops 12:40 to 25:10 after it started (10 s reply timeout) or 14:00 to 27:45 (15 s),
not counting scheduler delay. `MaxResendAge` is checked when a resend timer fires, so a step stops at most one resend
delay after the age is reached, and a step entered after that age stops at its first timeout without resending. If a
real bank's SLA is longer, raise `PaymentsReply` and `MaxResendAge`.

**Watchdog.** Timeouts are Wolverine scheduled messages stored in the Transfers database, in the same transaction as
the saga row, so a full restore brings both back together. The watchdog is a second line of defence against the
scheduled message going missing anyway (purged message storage, a scheduler bug). Every `WatchdogInterval` it reads up
to 100 transfers whose `timeout_at` is more than `WatchdogGrace` in the past (filtered index on `timeout_at`) and fires
their current timeout again. It never writes a saga row: if the original timer also fires, the saga's sequence check
drops whichever comes second. It is built for the single instance per service this demo runs.

**Command TTL.** `ReserveFunds` and `SubmitPayment` expire after their reply timeout (`DeliverWithin`), because by then
the saga has already moved to compensation. `ReleaseFunds`, `SettleFunds` and `CancelPayment` never expire: they have
to arrive. The TTL is an optimisation, not the safety net. A command taken off the queue just before it expires still
runs; the release marker in Accounts and the write-once decision in Payments decide the race. If the late submit wins,
the saga settles the accepted payment; if the cancel wins, the submit gets the stored `Cancelled` decision back.
Either way no funds are released next to an accepted payment.

An expired command that is still in RabbitMQ ends up in `reserve-funds-error` or `submit-payment-error` (Wolverine
also discards expired envelopes itself, on send or on receipt, and those leave no trace). This is expected, not a failure:
Wolverine passes the TTL to RabbitMQ as the message expiration, and the queue's dead-letter exchange routes expired
messages there with an `x-death` header of `reason: expired`. RabbitMQ only expires a message when it reaches the head
of its queue, so this can happen later than the TTL. Only `reason: expired` entries are expected; anything else in
those queues is a real failure. Checked by hand: with `accounts` (or `payments`) stopped for 15 (20) seconds, the
command was never handled, the transfer ended `Failed` / `ReservationTimedOut` (`PaymentCancelled`), and the command
was in the error queue with `reason: expired`.

## Run it

Needs Docker. The tests also need the .NET 10 SDK or newer.

```bash
docker compose up --build --wait
```

Balances and transfers live in named volumes, so they survive a restart. `docker compose down -v` resets them.
The schema is created with `EnsureCreated`, so after the `attention`/`inconsistent` columns and the `timeout_at` index
were added, volumes from an older version must be dropped with `docker compose down -v`, which deletes all demo data.

Or open `Payouts.slnx` in Visual Studio and start the `docker-compose` project.

Send a transfer from the seeded account `…0001` (EUR 1,000), then poll the `Location` it returns:

```powershell
$body = @{ id = [guid]::NewGuid(); sourceAccountId = '00000000-0000-0000-0000-000000000001'
           beneficiary = 'DEMOAPPROVE'; amount = 12.34; currency = 'EUR' } | ConvertTo-Json
$created = Invoke-WebRequest http://127.0.0.1:5180/transfers -Method Post -ContentType application/json -Body $body -UseBasicParsing
do { Start-Sleep 1; $t = Invoke-RestMethod "http://127.0.0.1:5180$($created.Headers.Location)" } while ($t.outcome -eq 'Pending')
$t
```

The ID is chosen by the caller and must not be all zeros. The amount must be in whole cents.

| Request | Result |
|---|---|
| `DEMOAPPROVE` | `Completed` with a `SIM-…` bank reference |
| `DEMOREJECT` | `Failed`, `BeneficiaryRejected`, funds released |
| `DEMOTIMEOUT` | `Failed`, `PaymentCancelled` after ~15 s (`SagaTimeouts:PaymentsReply`) |
| account `…0002` (EUR 50), amount 60 | `Failed`, `InsufficientFunds` |

`outcome` is `Pending`, `Completed`, `Failed`, or `NeedsAttention` (not final, see above). The response also has
`attention` and `inconsistent`. Transfers that need an operator:

```sql
SELECT id, state, attention, inconsistent FROM transfers WHERE attention IS NOT NULL OR inconsistent;
```

Sending the same request again returns 200, even when both requests arrive at once. Reusing the same ID with a
different request returns 409. RabbitMQ
management is at http://127.0.0.1:15673 (`saga_demo` / `saga_demo_local`).

## Code

| Path | What |
|---|---|
| `src/Payouts.Shared` | Message records and the shared Wolverine/RabbitMQ setup (one queue per message type) |
| `src/Payouts.Transfers` | `Transfer.cs` (saga), `TransferStateMachine.cs`, `TransfersApp.cs` (API) |
| `src/Payouts.Accounts` | `FundsHandler.cs`: reserve, release and settle, all idempotent per transfer |
| `src/Payouts.Payments` | `PaymentHandler.cs`: write-once bank decision |
| `tests/Payouts.Tests` | Tests for the state machine, the participants and the full stack |

## Tests

```bash
dotnet test --solution Payouts.slnx
```

The journey and participant tests start PostgreSQL and RabbitMQ with Testcontainers, so they need Docker. The state
machine tests don't:

```bash
dotnet test --solution Payouts.slnx -- --filter-class Payouts.Tests.TransferTests
```

## Not covered

This is a demo. There's no auth, the schema is created with `EnsureCreated` rather than migrations, each service runs
as a single instance, and the bank is just a database table.

A message from RabbitMQ that still fails after three retries goes to its `*-error` queue, which you can see in the
RabbitMQ UI. There is no alerting integration: the `attention` and `inconsistent` columns and the Error log (event
1005 for a stopped step, 1002 for a contradiction) are where one would plug in. There is also no admin UI or command
to resume a stopped transfer; an operator replays the dead-lettered command or reply by hand. The `Shared` project
is a source-level contract between the three services; services released separately would need contract
compatibility tests.

## Real bank integration (not implemented)

Here the bank is a table, so a cancel atomically wins or loses against the decision. A real payment provider (PSP)
is an external HTTP API where a cancel is best effort and a call can end with an unknown outcome. The design would
keep the saga contract (`PaymentAccepted` / `PaymentRejected` / `PaymentCancelled`) and put everything below inside
Payments, as an anti-corruption layer:

- Payments would first record the intent (a `Requested` row, in its own transaction) and only then call out. The
  HTTP call would never run inside a database transaction.
- `TransferId` would be the idempotency key sent to the provider, so a repeated call can't charge twice, but only
  while the provider keeps the key (Stripe: at least 24 hours,
  [idempotent requests](https://docs.stripe.com/api/idempotent_requests)). After that window an unknown outcome is
  settled by a status query, and a new request is sent only if the original is known to have failed.
- After a timeout or a 5xx the outcome is unknown: the row would go to `Unknown` and no reply would go to the saga.
  Payments would retry with the same key or query the payment status until it gets a final answer
  ([Stripe: advanced error handling](https://docs.stripe.com/error-low-level)).
- `CancellingPayment` already accepts `PaymentAccepted`, so a cancel the provider refuses needs no saga change.
  `PaymentCancelled` would only be sent when the provider's answer rules out a later acceptance.
- A periodic reconciliation against the provider's statements would close out `Requested` and `Unknown` rows.
- A circuit breaker on the outgoing call would stop Payments from burning retries during a provider outage.
- The payment step could then wait much longer, so `PaymentsReply` and `MaxResendAge` would follow the provider's SLA.

This only holds if the adapter can map the provider's statuses to provably final results; that is provider-specific.
