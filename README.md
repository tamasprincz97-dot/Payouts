# Payment saga with Wolverine

This demo models a payout across three services. For a local example, see [Run it](#run-it).

- Transfers: HTTP API and saga orchestrator
- Accounts: reserves, settles and releases funds
- Payments: sends the payment to a payment provider (simulated by default: it accepts, rejects or never decides)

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

Accounts reserves funds before Payments submits the payout. Once the provider accepts, Transfers retries settlement
until Accounts confirms it or the step pauses for operator review. On a payment timeout, Transfers sends
`CancelPayment` and holds the reservation until it gets a definitive outcome.

| Situation | What the system does | Section |
|---|---|---|
| A saga timer is lost | A watchdog fires overdue timers again, independent of the scheduler | [Timeouts and resends](#timeouts-and-resends) |
| A retrying step runs out of attempts or Accounts refuses it | The API reports `NeedsAttention`. An operator can resend, or close a refusal after verifying and correcting the outcome | [Saga states](#saga-states), [Operator actions](#operator-actions) |
| A reply contradicts the committed outcome | A permanent `inconsistent` flag and a stored `TransferFlagged` alert | [Saga states](#saga-states), [Alerts and unrouted messages](#alerts-and-unrouted-messages) |
| A participant stays down | Resends back off exponentially with jitter, up to an attempt and age limit | [Timeouts and resends](#timeouts-and-resends) |
| A reserve or submit waits too long in the broker | `ReserveFunds` and `SubmitPayment` carry a TTL | [Timeouts and resends](#timeouts-and-resends) |
| A message has no route | The broker holds it in `payouts-unrouted` | [Alerts and unrouted messages](#alerts-and-unrouted-messages) |
| The provider's answer is unclear (timeout, 5xx) | Payments stores `Unknown`, says nothing to the saga, and asks the provider again | [Payment provider](#payment-provider) |

## Saga states

```mermaid
flowchart LR
    Start([POST /transfers]) -->|ReserveFunds| Reserve[ReservingFunds]
    Reserve -->|"FundsReserved / SubmitPayment"| Submit[SubmittingPayment]
    Submit -->|"PaymentAccepted / SettleFunds"| Settle[SettlingFunds]
    Settle -->|FundsSettled| Completed([Completed])

    Reserve -->|FundsReservationFailed| Failed([Failed])
    Reserve -->|"TransferTimedOut / ReleaseFunds"| Release[ReleasingFunds]
    Submit -->|"PaymentRejected or PaymentCancelled / ReleaseFunds"| Release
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
An expected late reply can still advance the saga and clear the flag. After fixing a handler failure, use the
operator resend rather than moving its dead-lettered message back unchanged. The inbox retains handled IDs for
one day. A resend uses a fresh message ID and the same transfer ID so the participant can reuse its stored result.

A separate `inconsistent` flag records a recognised contradictory reply, such as `PaymentRejected` for a transfer
that already completed, or a refused command. It never clears. A contradictory reply doesn't change the state, the
timer or the outcome: the path the transfer already committed to still finishes. A refused command does stop the
timer and set `NeedsAttention`, as described above, but only when it refuses the command the current step sent. A
refusal of the other command while a step is retrying (a release refused during settlement, or the reverse) is
recorded like any other contradictory reply. The recognised pairs are listed in `ContradictsCommittedOutcome`.
Settle and release commands carry the attempt sequence. An Accounts refusal with an older sequence cannot stop the
current attempt. Legacy in-flight messages without a sequence still follow the original state and reason checks.

### When Accounts refuses

The transfer stops with `ParticipantRefused`. The two services disagree about where the money is, and someone
has to check which side is right. Compare the transfer with `reservations` in the Accounts database and
`payments` in the Payments database (all keyed by transfer ID):

| Refusal and stored state | Verified Payments decision | Action |
|---|---|---|
| Release refused, reservation `Settled` | `Accepted` | Keep the debit. Close as `Completed` with the stored bank reference. |
| Release refused, reservation `Settled` | `Rejected` or `Cancelled` | Apply `CreditSettled`, then resend. Accounts confirms the release. |
| Settle refused, reservation `Released` with its account | `Accepted` | Apply `DebitReleased`, then resend. If the debit fails, investigate or recover the payout before closing as `Failed`. |
| Either refusal | Missing or open (`Requested`, `Unknown`) payment, or missing or unexpected reservation data | Leave it at `NeedsAttention` and investigate. A missing row or an open payment is no evidence of the outcome. |

Install the correction function in the **Accounts** database from [ops/accounts-correction.sql](ops/accounts-correction.sql).
Run it only after confirming the Payments decision and the Accounts state. Supply a UUID saved with the incident and
reuse it for a retry of the same correction. The evidence is the operator's bank, payment record, or incident reference.

```sql
SELECT correct_reservation('<correction UUID>', '<transfer UUID>', 'CreditSettled', 'Cancelled', 'INC-1234');
-- For an accepted payout whose released reservation must be debited:
-- SELECT correct_reservation('<correction UUID>', '<transfer UUID>', 'DebitReleased', 'Accepted', 'INC-1234');
```

The function returns `true` for a new correction and records its UUID in `account_corrections` atomically with the
reservation and balance changes. A retry of that UUID returns `false` even after an intervening status change.
Check the correction receipt if the result is `false`; it can also mean the preconditions failed. Insufficient
funds roll back the debit and its receipt. Accounts checks the supplied decision against the operation. The
operator verifies the decision in Payments.

### Operator actions

```powershell
$transferUrl = "http://127.0.0.1:5180/transfers/$id"
$transfer = Invoke-RestMethod $transferUrl
$body = @{ action = 'Resend'; operator = 'anna'; reference = 'INC-1234'; expectedVersion = $transfer.version } | ConvertTo-Json
Invoke-RestMethod "$transferUrl/operator-actions" -Method Post -ContentType application/json -Body $body
```

`Resend` applies to a transfer that needs attention in one of the three retrying states. While a step is still
retrying, the saga resends by itself and an operator resend answers 409. It sends the stopped step's command again as
a new message, clears `attention` and restarts the step's attempts and timer; a transfer past `MaxResendAge` gets
this one attempt and stops again if it stays unanswered.

`Close` takes an `outcome` of `Completed` or `Failed` and applies only to a transfer stopped with
`ParticipantRefused`, where the disagreement is known. It also takes the `evidence` the outcome rests on: the bank's
reference for `Completed`, the recovery's reference for `Failed`. A `Completed` close whose evidence differs from the
bank reference the saga already holds answers 409; if the saga holds none (a refused release), the evidence becomes
the transfer's bank reference. The service records the evidence without checking it against the bank. `Close`
ends the transfer without sending anything, `inconsistent` stays `true`, and a `Failed` close of a refused settlement
gets the reason `PayoutRecovered`. A `StepExhausted` transfer can't be closed, because nobody knows its outcome yet:
resend it, or investigate.

```powershell
$body = @{ action = 'Close'; operator = 'anna'; reference = 'INC-1234'; expectedVersion = $transfer.version; outcome = 'Completed'; evidence = 'SIM-0A1B2C3D4E5F' } | ConvertTo-Json
```

An action must quote the `version` the operator read (`expectedVersion`), so it applies only to the transfer as the
operator saw it. A stale request answers 409, even if a new refusal has stopped the same step again in the meantime,
and so does a repeat of a request that already went through. A reply or another operator saving at the same moment
also gives 409: whichever saves second loses as a whole. Read the transfer again and decide again. The transfer, the
command, its timeout and a row in `operator_actions` commit in one transaction:

```sql
SELECT created_at, operator, action, reference, state_before, attention_before, state_after, evidence
FROM operator_actions WHERE transfer_id = '...';
```

`state_before` and `attention_before` together name the refusal: `SettlingFunds` was refused a settle
(`SettleWithoutReservation`), `ReleasingFunds` a release (`ReleaseOfSettledReservation`).

There is no auth in this demo, so `operator` is whatever the caller sends. Outside a demo it would be the
authenticated caller.

## Timeouts and resends

Each waiting state has a reply timeout. In the three retrying states the command is resent with capped exponential
backoff and "equal jitter": for resend `n` the cap is `d = min(MaxResendDelay, reply * 2^n)` and the wait is a random
value in `[max(reply, d/2), d)`. In a retrying step, the first wait also adds up to half a reply timeout of jitter,
limited by the cap. Reserve and submit still use their plain reply timeouts. Timers already overdue at a restart
can fire together. Subsequent waits are jittered. A reply timeout longer than
`MaxResendDelay` wins over the cap: every wait is then exactly the reply timeout.

| Setting (`SagaTimeouts:`) | Default | Meaning |
|---|---|---|
| `AccountsReply` | 60 s in Compose | Wait for Accounts and TTL of `ReserveFunds`. Override with `SAGA_W_ACCOUNTS_REPLY` |
| `PaymentsReply` | 30 s in Compose | Wait for Payments and TTL of `SubmitPayment`. Override with `SAGA_W_PAYMENTS_REPLY` |
| `MaxStepAttempts` | 8 | Resends per step before it stops with `StepExhausted` |
| `MaxResendDelay` | 5 min | Cap on the wait between resends (never below the reply timeout) |
| `MaxResendAge` | 1 h | How long after creation resends continue automatically. Age never makes a transfer `Failed` |
| `WatchdogInterval` | 30 s | How often the watchdog looks for overdue timers |
| `WatchdogGrace` | 30 s | How overdue a timer must be before the watchdog fires it |

A resend armed before the transfer's `MaxResendAge` deadline has its next timeout due by that deadline at the
latest, so the step stops there instead of one backoff later. The first command of a step
always gets its whole reply window, also when the step begins just before or after the deadline; it then stops at
that first timeout without resending. A late expected reply can finish a flagged step. If a real bank's SLA is
longer, raise `PaymentsReply` and `MaxResendAge`.

### Watchdog

Timeouts are Wolverine scheduled messages stored in the Transfers database, in the same transaction as
the saga row, so a full restore brings both back together. The watchdog is a second line of defence against the
scheduled message going missing anyway (purged message storage, a scheduler bug). Every `WatchdogInterval` it reads
the transfers whose `timeout_at` is more than `WatchdogGrace` in the past (filtered index on `(timeout_at, id)`), oldest
first in pages of 100, and fires the current timeout of up to 100 of them again. The limit applies to fires per
sweep; the number of rows read is not limited. Each fire is an ordinary durable local message, so it doesn't depend
on the scheduler it backs up. It never writes a saga row: if the original timer also fires, the saga's sequence check
drops whichever comes second. Each sweep that finds something logs one summary line (event 1203) with the count and
whether the batch was full. It is built for the single instance per service this demo runs.

A timeout that stays overdue after being fired is left alone for twice the sweep interval, then four times, and so
on up to `MaxResendDelay`, counted from when that fire was sent. The sweep pages past timeouts that are waiting
like this, so a batch of stuck transfers can't keep newer ones from being fired. With the defaults a stuck timeout
is fired 14 times an hour, down from 120. Each page starts after the last row of the one before, so transfers that are handled while a sweep
runs can't make it skip a later one. The third fire of the same timeout logs an Error (event 1204). The wait is
counted per transfer and timeout sequence, so the next step's timeout is fired at once. The counts live in memory;
after a restart every overdue timeout is fired once more and backs off again. A count is dropped once its timeout has
gone a full `MaxResendDelay` past due without being fired again, whether or not the sweeps in between were full.

If handling a timeout keeps failing, it is retried a few times right away, then rescheduled after 1 s, 5 s, 30 s,
2 min and 10 min (with jitter, 13 to 25 minutes in all), and then moved to `wolverine.wolverine_dead_letters` in the
Transfers database. Each watchdog fire can start another retry sequence. The watchdog limits how often it fires a
timeout. Retry sequences can overlap while the handler keeps failing.

### Command TTL

`ReserveFunds` and `SubmitPayment` expire after their reply timeout (`DeliverWithin`), because a
command that arrives after the saga timed out is no longer wanted. The two clocks are independent: the TTL runs from
when the command is sent, and the saga compensates when its timeout message is handled, so either can come first.
`ReleaseFunds`, `SettleFunds` and `CancelPayment` never expire, because they have to arrive. The TTL only saves work;
the outcome doesn't depend on it. A command taken off the queue just before it expires still runs; the release marker
in Accounts and the write-once decision in Payments decide the race. If the late submit wins, the saga settles the
accepted payment; if the cancel wins, the submit gets the stored `Cancelled` decision back. Either way no funds are
released next to an accepted payment.

An expired command that is still in RabbitMQ ends up in `reserve-funds-error` or `submit-payment-error` (Wolverine
also drops a command whose TTL ran out before it was sent, and that one never reaches an error queue). The receiving
service does not check the TTL itself: Wolverine's RabbitMQ mapping doesn't read the expiry back, so a command the
broker has already delivered is handled however late it is.

Expired commands in those error queues are normal. Wolverine passes the TTL to RabbitMQ as the message expiration,
and the queue's dead-letter exchange routes expired messages there with an `x-death` header of `reason: expired`.
RabbitMQ only expires a message when it reaches the head of its queue, so this can happen later than the TTL. Only
`reason: expired` entries are expected; anything else in those queues is a real failure. Two journey tests cover
this against a real broker: with Accounts not running, `ReserveFunds` turns up in its error queue with
`reason: expired`, the transfer ends `Failed` / `ReservationTimedOut` and nothing was ever held; with Payments not
running the same happens to `SubmitPayment`, ending in `PaymentCancelled`. Each test first sees the command waiting
in its own queue, and each failed when its TTL was removed. The reserve test also runs with the queue's binding
removed: the command then waits in `payouts-unrouted`, expires into `payouts-unrouted-expired`, and the transfer ends
the same way.

## Alerts and unrouted messages

When a transfer starts to need attention or first turns inconsistent, the saga puts a `TransferFlagged` event (flag,
state, cause) in the outbox in the same transaction that stores the flag, so the two can't disagree. The event
reaches RabbitMQ afterwards. A consumer in Transfers writes one row per event to `transfer_alerts`, keyed by the
Wolverine envelope ID, so a redelivered event adds no second row. A refusal sets both flags and is reported once, as
`ParticipantRefused`; a later refusal after a resend is a new alert.

```sql
SELECT * FROM transfer_alerts WHERE transfer_id = '...' ORDER BY created_at;
```

The table is a history for operators to query. Nothing pages anyone: an alerting tool would bind its own queue to
the `payouts` exchange with the routing key `transfer-flagged`, or watch the table and the Error log (event 1005 for
a stopped step, 1002 for a contradiction, 1204 for a timeout whose handler keeps failing).

Messages go through the `payouts` direct exchange, routed by destination queue name. If a queue or its binding is
missing, RabbitMQ confirms the publish anyway, so the exchange has an alternate exchange that keeps such a message in
`payouts-unrouted` (see it in the RabbitMQ UI). What to do with a held message:

- `ReserveFunds` or `SubmitPayment`: leave it. The transfer's timeout and compensation handle it, and the held copy
  expires into `payouts-unrouted-expired`. Don't replay either copy: moving it restarts its TTL, and the expired
  copy has none.
- Anything else: restore the queue and its binding, then move the message there with its body, Wolverine message ID
  and type headers unchanged, and acknowledge the held copy once the move is confirmed.

This covers messages published by this version. A message an older version left in its outbox still goes straight
to its queue.

## Payment provider

Payments sends requests through `IPaymentProvider` and reports definitive outcomes to the saga as
`PaymentAccepted`, `PaymentRejected` or `PaymentCancelled`. The process-local simulator is the default.

1. `SubmitPayment` commits a `Requested` row and a durable local `CallProvider` message together.
2. The worker records `call_started_at` before the first call. The HTTP call runs outside the database transaction
   and uses the transfer ID as its idempotency key.
3. `ProviderAnswered` commits the payment status and either a saga reply or a scheduled check. Final statuses
   are write-once. A repeated reply uses the stored decision.

If the worker already started a call, recovery begins with a status lookup, even if the answer to the first call
never reached the database. A missing key permits another submit only while the configured retention window
has more than one `CallTimeout` left. After that, a missing key leaves the outcome open. The provider must
guarantee deduplication for the configured window, including concurrent submissions using the same key. Keep
the provider and its key namespace stable while payments are open.

A timeout, network failure or undecided response is stored as `Unknown`, without sending a saga reply. Payments
schedules up to `MaxChecks` more checks, and after those the [reconciler](#reconciler) keeps asking. Before the
first provider call, Payments can cancel locally. Once the
call has started, cancellation goes to the provider. A definitive acceptance still leads to settlement. If the
provider reports `Cancelled` without being asked, the saga releases the funds. When
cancel retries run out without a definitive answer, the transfer remains in `CancellingPayment` with
`NeedsAttention` and the funds still held. An operator can resend the cancel.

| Setting (`Provider:`) | Default | Meaning |
|---|---|---|
| `CheckDelay` | 2 s | Delay before the first status check. Doubles to a cap of one day |
| `MaxChecks` | 8 | Scheduled status checks per payment. After them only the reconciler asks |
| `ReconcileInterval` | 1 min | How often the reconciler looks for open payments that have outlived their own checks |
| `IdempotencyWindow` | 24 h | Maximum replay window measured from the first claim. Set it within the provider's guaranteed retention period |
| `BaseUrl` | none | Absolute HTTP(S) URL. End a path prefix with `/`, and omit credentials, query strings and fragments |
| `CallTimeout` | 10 s | Time allowed for one HTTP request to return its response headers, and the minimum time reserved before key expiry for a retry |
| `CircuitBreakDuration` | 30 s | How long the HTTP adapter refuses calls after its circuit opens |
| `CircuitMinimumCalls` | 5 | HTTP calls within 30 s before the circuit may open. It opens when half of them failed |

The simulator accepts `DEMOAPPROVE`, leaves `DEMOTIMEOUT` open until cancelled and rejects the other demo input.
Its in-memory records are lost on restart. The lost-response test uses a separate HTTP test server whose records
survive the Payments restart.

### Reconciler

`PaymentReconciler` is a background sweep for payments that are still open after their own checks. Either a
scheduled check was lost, or all `MaxChecks` ran without a definitive answer. Every `ReconcileInterval` it reads
up to 100 open payments that are older than the longest time their own calls and checks can take, plus one
interval. That is 11 minutes with the defaults. For each it sends a durable local `CallProvider`, the same message
the scheduled checks use. The sweep writes no payment row. The answer goes through the usual handler, so the status
stays write-once and the saga reply commits with it.

What the call does depends on the row. A payment that was never called is submitted, a called one gets a status
lookup, and one with a waiting cancel gets the cancel request again. Every stored answer raises `check_attempts`
and the sweep takes the lowest count first, so payments the provider never decides cannot hold back the rest. The
query uses a filtered index on open payments. A sweep that asked about anything logs one summary line (event 3101).

The sweep compares nothing with the provider's statements. A payment the provider never decides stays open, and
the transfer is left to the saga's cancel flow and the operator.

### Over HTTP

`HttpPaymentProvider` uses the following demo protocol. Paths are relative to `Provider:BaseUrl`.

| Request | Meaning |
|---|---|
| `PUT payments/{key}` with `beneficiary` and `amount` in the JSON body | Submit with the transfer ID as the key |
| `GET payments/{key}` | Read status. A `404` means the provider has no record for the key |
| `POST payments/{key}/cancel` | Ask the provider to cancel, then report the known outcome |

A definitive response is a 2xx with JSON fields `status` and, for `Accepted`, a nonblank `reference`.
`Rejected` and `Cancelled` must rule out any previous or future payout under the key, even if a submit is already
in flight. A provider that cannot make that guarantee must return an undecided status. All other responses or
transport failures leave the outcome unknown, except for the status lookup's `404`. The adapter does not follow
redirects and never sends a request twice.

A circuit breaker (`Microsoft.Extensions.Http.Resilience`) sits in front of the adapter. A request fails when it
returns a 5xx, 408 or 429, when the connection breaks, or when no response headers arrive within `CallTimeout`.
The status lookup's `404` is an answer and does not count. Once `CircuitMinimumCalls` requests were made within
30 s and half of them failed, the adapter refuses calls for `CircuitBreakDuration` without contacting the provider.
Payments stores a refused call like any other unknown outcome, so it uses up one of the scheduled checks.

`Lost_provider_response_is_checked_after_a_restart_and_paid_once` runs the three services against a provider on a
real HTTP port. The provider carries the payment out and drops the connection before it answers. The row becomes
`Unknown` and the funds stay held. The test stops Payments cleanly, makes the stored check due and starts a new
host on the same database. The new host sends a `GET` and the transfer completes. The test provider sees one
`PUT` and records one simulated payout.

An integration with a specific PSP still needs a verified mapping of provider statuses, authentication, webhooks,
reconciliation against the provider's statements and timeouts matched to its SLA.

## Run it

Needs Docker. The tests also need the .NET 10 SDK or newer.

```bash
docker compose up --build --wait
```

The Compose reply windows allow for cold handler compilation. They also set the broker TTL on reserve and submit.

Balances, transfers and messages survive a restart in named volumes. For a disposable demo, `docker compose down -v`
deletes the project's database and broker volumes.
For a fresh database, the services create their schema with `EnsureCreated`. To preserve an existing demo volume,
stop admitting transfers and let old work drain where possible. Pending outbox messages retain their original
destination and pending timers retain their scheduled time. Stop the old app containers, leave PostgreSQL running,
and apply the additive Transfers and Payments upgrades before starting the new version. The Accounts script is
needed only for manual balance corrections.

```powershell
Get-Content -Raw ops/transfers-schema-upgrade.sql | docker compose exec -T transfers-db psql -v ON_ERROR_STOP=1 -U saga_demo -d saga
Get-Content -Raw ops/payments-schema-upgrade.sql | docker compose exec -T payments-db psql -v ON_ERROR_STOP=1 -U saga_demo -d saga
Get-Content -Raw ops/accounts-correction.sql | docker compose exec -T accounts-db psql -v ON_ERROR_STOP=1 -U saga_demo -d saga
```

Or open `Payouts.slnx` in Visual Studio and start the `docker-compose` project.

Send a transfer from the seeded account `...0001` (EUR 1,000), then poll the `Location` it returns:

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
| `DEMOAPPROVE` | `Completed` with a `SIM-...` bank reference |
| `DEMOREJECT` | `Failed`, `BeneficiaryRejected`, funds released |
| `DEMOTIMEOUT` | `Failed`, `PaymentCancelled` after the Payments reply window (30 s by default in Compose) |
| account `...0002` (EUR 50), amount 60 | `Failed`, `InsufficientFunds` |

`outcome` is `Pending`, `Completed`, `Failed`, or `NeedsAttention` (not final, see above). The response also has
`attention` and `inconsistent`. Transfers that need an operator:

```sql
SELECT id, state, attention, inconsistent FROM transfers WHERE attention IS NOT NULL OR inconsistent;
```

Sending the same request again returns 200, even when both requests arrive at once. Reusing the same ID with a
different request returns 409. RabbitMQ management is at http://127.0.0.1:15673 (`saga_demo` / `saga_demo_local`).

## Code

| Path | What |
|---|---|
| `src/Payouts.Shared` | Message records and the shared Wolverine/RabbitMQ setup (one queue per message type, the `payouts` exchange and its hold queue) |
| `src/Payouts.Transfers` | `Transfer.cs` (saga), `TransferStateMachine.cs`, `TransfersApp.cs` (API, operator actions), `TimeoutWatchdog.cs`, `TransferAlertHandler.cs` (stores `TransferFlagged` events) |
| `src/Payouts.Accounts` | `FundsHandler.cs`: reserve, release and settle, all idempotent per transfer |
| `src/Payouts.Payments` | `PaymentHandler.cs` (write-once payment status, provider calls), `PaymentProvider.cs` (the provider port, its simulator and the HTTP adapter), `PaymentReconciler.cs` |
| `ops` | Transfers and Payments schema upgrades, and the Accounts correction function |
| `tests/Payouts.Tests` | Tests for the state machine, the participants and the full stack |

## Tests

```bash
dotnet test --solution Payouts.slnx
```

The journey tests use PostgreSQL and RabbitMQ through Testcontainers. The database participant tests use PostgreSQL.
Run only the state-machine tests without Docker:

```bash
dotnet test --solution Payouts.slnx -- --filter-class Payouts.Tests.TransferTests
```

## Demo limits

- Nothing is authenticated, the operator endpoint included. `operator` is whatever the caller sends.
- Alerts are stored and nobody is notified. There is no paging and no admin UI. Operator actions are plain HTTP
  calls and the runbook's corrections are SQL run by hand.
- Fresh databases use `EnsureCreated`. The scripts under `ops` cover the upgrades described in [Run it](#run-it).
- Each service runs once. The watchdog, the payment reconciler and Wolverine's `Solo` durability mode assume it.
- The provider is a simulator or the demo [HTTP protocol](#over-http). There is no adapter for a real PSP, no
  webhook and no reconciliation against provider statements.
- A close and a manual correction record the reference the operator gives. Nothing checks it against the bank.
- The `Shared` project is a source-level contract between the three services. Services released separately would
  need contract compatibility tests. One case is already known: a refusal sent by an older version carries no
  attempt sequence, so it can still stop a newer attempt of the same step.

A RabbitMQ message that keeps failing goes to its `*-error` queue. The default policy retries three times. Transient
PostgreSQL errors can also be rescheduled after 5 s, 30 s and 2 min, with jitter.
