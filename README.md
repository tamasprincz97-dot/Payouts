# Payment saga with Wolverine

A customer sends money from their account to a beneficiary. Three services:

- **Transfers**: HTTP API and saga orchestrator
- **Accounts**: reserves, settles and releases funds
- **Payments**: simulated bank that accepts, rejects or never answers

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

The reservation can be undone, so it runs first. Once Payments accepts, the money is gone, so from there the saga
only moves forward and settlement is retried with capped backoff until it succeeds or the resend limits are reached.
A payment timeout doesn't release funds straight away. The bank may still have accepted, so Transfers sends
`CancelPayment` and waits for the bank's answer. Payments keeps the first decision it stores. A step that keeps
getting no answer, or whose command a participant refuses, stops and is flagged for an operator instead of failing
the transfer.

What happens when something goes wrong, and where it is described:

| Situation | What the system does | Section |
|---|---|---|
| A saga timer is lost | A watchdog fires overdue timers again, independent of the scheduler | [Timeouts and resends](#timeouts-and-resends) |
| A step can't finish (no reply, or Accounts refuses it) | The transfer stops as `NeedsAttention`, never `Failed`; an operator resends or closes it | [Saga states](#saga-states), [Operator actions](#operator-actions) |
| A reply contradicts the committed outcome | A permanent `inconsistent` flag and a stored `TransferFlagged` alert | [Saga states](#saga-states), [Alerts and unrouted messages](#alerts-and-unrouted-messages) |
| A participant stays down | Resends back off exponentially with jitter, up to an attempt and age limit | [Timeouts and resends](#timeouts-and-resends) |
| A command arrives after the saga gave up | `ReserveFunds` and `SubmitPayment` expire in the broker | [Timeouts and resends](#timeouts-and-resends) |
| A message has no route | The broker holds it in `payouts-unrouted` | [Alerts and unrouted messages](#alerts-and-unrouted-messages) |
| The bank is a real provider | Design only | [Real bank integration](#real-bank-integration-not-implemented) |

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
to a `*-error` queue (the handler kept failing), nothing resends it, and moving it back unchanged doesn't help:
Wolverine's inbox keeps the ID of a message it dead-lettered for a day (`KeepAfterMessageHandling`) and drops the
copy as a duplicate. Once the cause is fixed, an operator resends the step instead (see Operator actions). The
command goes out again as a new message, and because every command is idempotent per transfer, the participant
answers from what it stored without moving money twice.

A separate `inconsistent` flag records a recognised contradictory reply, such as `PaymentRejected` for a transfer
that already completed, or a refused command. It never clears. A contradictory reply doesn't change the state, the
timer or the outcome: the path the transfer already committed to still finishes. A refused command does stop the
timer and set `NeedsAttention`, as described above, but only when it refuses the command the current step sent. A
refusal of the other command while a step is retrying (a release refused during settlement, or the reverse) is
recorded like any other contradictory reply. The recognised pairs are listed in `ContradictsCommittedOutcome`.
Settle and release commands carry the attempt sequence. An Accounts refusal with an older sequence cannot stop the
current attempt. Legacy in-flight messages without a sequence still follow the original state and reason checks.

**When Accounts refuses (`ParticipantRefused`).** The two services disagree about where the money is, and someone
has to check which side is right. Compare the transfer with `reservations` in the Accounts database and
`payments` in the Payments database (all keyed by transfer ID):

| Refusal and stored state | Verified Payments decision | Action |
|---|---|---|
| Release refused, reservation `Settled` | `Accepted` | Keep the debit. Close as `Completed` with the stored bank reference. |
| Release refused, reservation `Settled` | `Rejected` or `Cancelled` | Apply `CreditSettled`, then resend. Accounts confirms the release. |
| Settle refused, reservation `Released` with its account | `Accepted` | Apply `DebitReleased`, then resend. If the debit fails, investigate or recover the payout before closing as `Failed`. |
| Either refusal | Unknown, missing payment decision, or missing or unexpected reservation data | Leave it at `NeedsAttention` and investigate. A missing row is insufficient evidence of the outcome. |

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
the transfer's bank reference. The service can't check the evidence against the bank, it only records it. `Close`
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
command, its timeout and a row in `operator_actions` commit in one transaction, so there is no action without its
audit row and no audit row without its action:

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
| `AccountsReply` | 10 s in compose | Wait for Accounts, and the TTL of `ReserveFunds` |
| `PaymentsReply` | 15 s in compose | Wait for Payments, and the TTL of `SubmitPayment` |
| `MaxStepAttempts` | 8 | Resends per step before it stops with `StepExhausted` |
| `MaxResendDelay` | 5 min | Cap on the wait between resends (never below the reply timeout) |
| `MaxResendAge` | 1 h | How long after creation resends continue automatically. Age never makes a transfer `Failed` |
| `WatchdogInterval` | 30 s | How often the watchdog looks for overdue timers |
| `WatchdogGrace` | 30 s | How overdue a timer must be before the watchdog fires it |

With the defaults and away from the deadline, a retrying step stops after roughly 13 to 28 minutes,
excluding scheduler delay. A resend armed before the transfer's `MaxResendAge` deadline has its next timeout due
by that deadline at the latest, so the step stops there instead of one backoff later. The first command of a step
always gets its whole reply window, also when the step begins just before or after the deadline; it then stops at
that first timeout without resending. A late expected reply can finish a flagged step. If a real bank's SLA is
longer, raise `PaymentsReply` and `MaxResendAge`.

**Watchdog.** Timeouts are Wolverine scheduled messages stored in the Transfers database, in the same transaction as
the saga row, so a full restore brings both back together. The watchdog is a second line of defence against the
scheduled message going missing anyway (purged message storage, a scheduler bug). Every `WatchdogInterval` it reads
the transfers whose `timeout_at` is more than `WatchdogGrace` in the past (filtered index on `(timeout_at, id)`), oldest
first in pages of 100, and fires the current timeout of up to 100 of them again. The limit is on fires per sweep, not
on rows read. Each fire is an ordinary durable local message rather than a scheduled one, so it doesn't depend on the
scheduler it backs up. It never writes a saga row: if the original timer also fires, the saga's sequence check
drops whichever comes second. Each sweep that finds something logs one summary line (event 1203) with the count and
whether the batch was full. It is built for the single instance per service this demo runs.

A timeout that stays overdue after being fired is left alone for twice the sweep interval, then four times, and so
on up to `MaxResendDelay`, counted from when that fire was sent. The sweep pages past timeouts that are waiting like this. So a batch of stuck
transfers can't keep newer ones from being fired, and a stuck timeout is fired 14 times an hour with the defaults
rather than 120. Each page starts after the last row of the one before, so transfers that are handled while a sweep
runs can't make it skip a later one. The third fire of the same timeout logs an Error (event 1204). The wait is
counted per transfer and timeout sequence, so the next step's timeout is fired at once. The counts live in memory;
after a restart every overdue timeout is fired once more and backs off again. A count is dropped once its timeout has
gone a full `MaxResendDelay` past due without being fired again, whether or not the sweeps in between were full.

If handling a timeout keeps failing, it is retried a few times right away, then rescheduled after 1 s, 5 s, 30 s,
2 min and 10 min (with jitter, 13 to 25 minutes in all), and then moved to `wolverine.wolverine_dead_letters` in the
Transfers database. Each watchdog fire starts one such run, and a stuck transfer recovers on its own once the handler
works again. What is bounded is how often a run starts, not how many are in flight: with the defaults that works out
to about five per stuck transfer (one fire every 5 minutes against a run of up to 25), and a shorter
`MaxResendDelay` allows proportionally more. That figure follows from the schedule and has not been measured.

**Command TTL.** `ReserveFunds` and `SubmitPayment` expire after their reply timeout (`DeliverWithin`), because a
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

## Run it

Needs Docker. The tests also need the .NET 10 SDK or newer.

```bash
docker compose up --build --wait
```

Balances and transfers live in named volumes, so they survive a restart. `docker compose down -v` resets them.
For a fresh database, the services create their schema with `EnsureCreated`. To preserve an existing demo volume,
stop admitting transfers and let old work drain where possible. Pending outbox messages retain their original
destination and pending timers retain their scheduled time. Stop the old app containers, leave PostgreSQL running,
and apply the additive Transfers upgrade before starting the new version. The Accounts script is needed only for
manual balance corrections.

```powershell
Get-Content -Raw ops/transfers-schema-upgrade.sql | docker compose exec -T transfers-db psql -v ON_ERROR_STOP=1 -U saga_demo -d saga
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
| `DEMOTIMEOUT` | `Failed`, `PaymentCancelled` after ~15 s (`SagaTimeouts:PaymentsReply`) |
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
| `src/Payouts.Payments` | `PaymentHandler.cs`: write-once bank decision |
| `ops` | SQL run by hand: the Transfers schema upgrade and the Accounts correction function |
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

This is a demo. What it leaves out:

- **Auth.** Nothing is authenticated, the operator endpoint included; `operator` is whatever the caller sends.
- **Alerting.** Alerts are stored, not delivered. There is no paging and no admin UI; operator actions are plain
  HTTP calls and the runbook's corrections are SQL run by hand.
- **Migrations.** The schema is created with `EnsureCreated`. An existing database is upgraded by hand with the
  script in `ops`.
- **More than one instance.** Each service runs once. The watchdog and Wolverine's `Solo` durability mode assume it.
- **A real bank.** Payments is a database table (see below).
- **Verified evidence.** A close and a manual correction record the reference the operator gives; nothing checks it
  against the bank.
- **Contract versioning.** The `Shared` project is a source-level contract between the three services. Services
  released separately would need contract compatibility tests. One case is already known: a refusal sent by an
  older version carries no attempt sequence, so it can still stop a newer attempt of the same step.

A message from RabbitMQ that still fails after three quick retries goes to its `*-error` queue, which you can see in
the RabbitMQ UI. A transient PostgreSQL error (`NpgsqlException.IsTransient`, for example during a failover) is first
rescheduled after 5 s, 30 s and 2 min, with jitter.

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

All of this assumes the provider's statuses can be mapped to final results, which depends on the provider.
