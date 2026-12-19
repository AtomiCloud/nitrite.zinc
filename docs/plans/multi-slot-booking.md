# Multi-slot booking (plan)

Status: draft, 2026-12-19. Owner ask: "multi-slot booking of the same day. On reservation, we search for bookings that
HAVE the time of day, so we can buy A or B, and complete."

**In one line:** one booking can list up to 3 departure times on the same date and direction. Tin buys whichever of
them frees up first, the booking becomes `Completed` on that time, and the other times stop being watched. One
passenger, one booking row, one ticket — never two.

## 1. How it works today (what this builds on)

| Step           | Today                                                                                                                                                                                                                                                       |
| -------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Booking        | One row = one passenger on one Timeslot (`Date`, `Time`, `Direction`). A cart line (`submit-lines`) is one booking. `Domain/Booking/Model.cs`                                                                                                               |
| Demand         | Zinc CDC pings tin; tin reads `GET Booking/machine/counts` = pending count per (direction, date, time) and writes it to Redis. `tin lib/cdc/cdc.go:102-184`                                                                                                 |
| Supply         | Helium publishes seats per time on `ktmb:schedule:{dir}:{date}`; the reserver diffs it against demand and holds `min(demand, new seats)` KTMB seats, one seat per hold, bound to a time but to no booking. `tin lib/reserver/reserver.go:153-235`           |
| Queue          | Each hold goes on ONE Redis list `reserver` as a `ReserveDto{Direction, Date, Time, …}`.                                                                                                                                                                    |
| Claim          | The buyer pops one hold, `GET Booking/reserve/{dir}/{date}/{time}` (a read: first Pending booking of that slot, priority first) then `POST Booking/buying/{id}` (the guarded Pending → Buying move). `tin lib/buyer/offer.go:263-341`                       |
| Race safety    | Only zinc: `Buying` reads + writes the row in one RepeatableRead transaction and refuses anything not `Pending` with no booking number. Card: `OpenAuthorizing` allows one live charge per booking. `Domain/Booking/Service.cs:189`, `Domain/Card/Buyer.cs` |
| Money (card)   | Nothing is charged at submit. The card is authorised at `buying` for the booking's price + priority fee, captured at `complete`, voided on revert.                                                                                                          |
| Money (PayNow) | In flight (zinc PR #47, owner jorden): one QR pays 1..N bookings up front; bookings wait in `AwaitingPayment` and become `Pending` when paid. A booking owes at most ONE `PayNowRefunds` row (unique booking id).                                           |
| Unfulfilled    | `RefundList` ends `Pending` bookings whose `Date`+`Time` has passed.                                                                                                                                                                                        |

## 2. Is buying serial, so no conflict is possible? (owner question)

**Mostly serial, but we do not rely on it.**

- Today the buyer is one pod (`replicaCount: 1`, every landscape) running one `BRPOP` loop, so in steady state it handles
  one hold at a time.
- That is not a guarantee: `replicaCount` is a chart value, a Deployment rollout briefly runs the old and new pod
  together, and the recoverer, reverter cron and admins also move bookings.
- So the guarantee stays where it is today: **zinc's single-row Pending → Buying guard**. A multi-slot booking is still
  ONE row, so two holds (08:30 and 09:00) can both find it, but only one `buying` call can win; the other is refused.

Remaining double-buy risks, and why each is covered. Today, a second purchase on the **same** train is also stopped by
KTMB ("duplicated passport for onward trip"); a multi-slot booking can be re-bought on a **different** train, where KTMB
does not stop us. So the plan adds one new fence (the pay fence, §4.4) and never relies on KTMB for safety.

| Risk                                                                    | Why it cannot buy a second ticket                                                                                                                                                                                                                                                                                                                                                                                          |
| ----------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| KTMB result unknown (timeout, crash after Pay, before zinc recorded it) | Before KTMB Pay, tin records the pay start **in zinc** (`POST machine/paying`, §4.4). From then on a multi-slot or party booking is **never re-opened for another train**: it ends with a ticket for that attempt, or staff end it (refund or complete). A ticket-list miss, a KTMB error text or a timeout is never taken as proof (Pay and Complete are separate KTMB calls).                                            |
| Stuck-Buying reverter cron (helium, 5 min)                              | Today it can revert a `Buying` booking whose Pay is still in flight at KTMB (zinc does not know about tin's Redis pay intent). With the pay fence, zinc refuses a non-force revert once pay started; before pay started no money was asked of KTMB, so reverting is safe.                                                                                                                                                  |
| Queue redelivery of the same hold                                       | Unchanged: `SETNX buyer:hold:{holdId}` (24 h) drops duplicates before any zinc or KTMB call; and the zinc guard would refuse a second `buying` anyway.                                                                                                                                                                                                                                                                     |
| A hold on 08:30 still open while 09:00 is processed                     | Holds are seats, not bookings. Whichever `buying` wins owns the booking; the other hold's `buying` is refused and the seat is handed to the next booking or released (§5). A failed 08:30 buy that never reached Pay releases its hold, then reverts; only then can 09:00 claim the booking.                                                                                                                               |
| Old tin + new zinc during rollout                                       | A multi-slot or party booking is **invisible** to `GET reserve` without `slotAware=true`, and `buying` **without** `time` is refused (409 `slot_required`) for such a booking. So old tin can never claim one, even if a party pin moves a member between its reserve and buying calls.                                                                                                                                    |
| New tin + old zinc (zinc rolled back)                                   | Tin turns slot-aware mode on only while zinc's `GET Booking/machine/capabilities` reports `multiSlot` and `payFence`; otherwise it behaves exactly like old tin and refuses to buy any booking that carries `slotOptions` or `partyId`. Rolling zinc back below this release after the flag was ever on is forbidden by runbook (flag off and zero active multi-slot/party bookings first); the migration is forward-only. |
| Late ticket from an older attempt                                       | Every transition of a multi-slot or party booking must carry the current attempt id (`BuyAttemptId`). With the fence, a paid attempt is never followed by another, so a stale proof is a tripwire: it never changes status or voids a charge; it stores the evidence and alerts ops (§4.4).                                                                                                                                |
| Same passenger, overlapping times, in two bookings or two cart lines    | Refused (`already_booked` / `duplicate_line`) when the **requested** time sets overlap (immutable, never the party pin), checked pairwise inside the cart and against stored bookings, in submit, PayNow orders and the legacy purchase, under the same slot locks (§4.1).                                                                                                                                                 |

## 3. Data model

**Decision: one booking with an ordered set of acceptable times (not linked bookings).** Linked bookings would be N
rows for one ticket and would need a cross-row lock to never buy two; one row gets that for free from the existing
guard, and every money rule (one charge, one refund row, one termination) stays per booking.

New nullable columns on `Bookings`:

| Column                     | Type                       | Meaning                                                                                                                                                           |
| -------------------------- | -------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `SlotOptions`              | `time without time zone[]` | All accepted times in the customer's order (first = first choice). NULL for a normal booking. Immutable after submit.                                             |
| `LastSlotTime`             | `time without time zone`   | `max(SlotOptions)`, stored at submit so SQL can find the booking's eligibility deadline. NULL for a normal booking.                                               |
| `PartyId`                  | `uuid` → `BookingParties`  | Passengers of one submit who must travel on the same train (§7). NULL = independent.                                                                              |
| `BuyAttemptId`             | `uuid`                     | New id for every Pending → Buying of a multi-slot/party booking (card: equals the charge id). Returned as `paymentAttemptId`.                                     |
| `PassportKey`              | `bytea`                    | HMAC of the normalized passport, kept through erasure until protection ends (§4.3).                                                                               |
| `PayStartedAt`, `PayToken` | `timestamptz`, `uuid`      | Set by `machine/paying` for the current attempt (§4.4); cleared only by `pay-not-sent` with the same token. NULL = Pay not begun.                                 |
| `FenceResolvedAt`          | `timestamptz`              | Set only by the fence sweep once the **latest requested departure** (`LastSlotTime`, else `Time`, immutable; never the pin) has passed (§4.4). Never set by hand. |

New table `BookingParties(Id uuid PK, UserId, PinnedTime time NULL, PinnedByBookingId uuid NULL, CreatedAt)`.

"Feature row" below = a booking with `SlotOptions` or `PartyId`. v1 feature rows are card bookings only (decision 5).

Words used below:

- **Attempt time** = `Time`. The first choice at submit, then the train of the latest buy attempt, written in the same
  transaction as Pending → Buying, and the train actually bought once Completed. Everything about a ticket (complete,
  recovery scan, termination, emails, stats) keeps reading `Time` unchanged.
- **Effective options** = `{party.PinnedTime}` when the booking's party is pinned, else `SlotOptions`, else `{Time}`.
  The one predicate `Accepts(booking, t)` = `t ∈ effective options` is shared by reserve, counts, queue position and
  `buying` (one EF expression, like `BookingQueue.AheadOf`).
- **Deadline time** = `LastSlotTime`, else `Time` — the latest **requested** departure, never the pin (a pin can still
  lift, which would re-open a later time). Used for "ended unfulfilled" (refund) and recovery's departure rule.

- **Requested times** = `SlotOptions`, else `{Time}` as submitted. Immutable. Used only for duplicate admission (§4.1).

Migration `AddMultiSlotBookings`: the new columns, the table, a GIN index on `SlotOptions`. Additive; forward-only
like `AddBookingSubmissions` (party rows anchor live bookings).

## 4. Zinc changes

### 4.1 Submit and quote (`quote-lines`, `submit-lines`; PayNow orders reuse the same line)

Each line gains optional `alternativeTimes: ["HH:mm:ss"]` (0–2 entries; total times per line ≤
`Booking:MaxSlotsPerLine`, default 3) and optional `together: bool` (default **false** in the API; argon pre-ticks it,
§8). Validation, all in the existing submit transaction:

1. Gate (the same function as `Payment/features`, §4.6): a line with alternatives needs `multiSlot` (else 422
   `line_problems` reason `multi_slot_unavailable`); `together: true` needs `partyTogether` (else `party_unavailable`).
   Feature lines need card payment in v1 (else `payment_method_unavailable`). With every flag off the request and
   response shapes are today's (the new fields are optional and omitted when null).
2. Every time runs (timetable + schedule exclusions) and is before its cutoff at submit → else `not_running` /
   `past_cutoff`.
3. Duplicate times inside a line → `duplicate_line`.
4. **Same price rule (v1, agreed with summer for PayNow):** every time must quote the same final price for this user →
   else `slots_price_differs` (the quote returns per-time prices so argon can show them).
5. Priority on a multi-slot line → `priority_unavailable`; `POST {id}/prioritize` also refuses a multi-slot or party
   booking (`priority_unavailable`) (decision 4).
6. **One-ticket scope:** for one passport, date and direction, two active requests may not share any time. Checked
   pairwise between the cart's lines (`duplicate_line`) and against this account's active bookings' **requested
   times** (`already_booked`) — never the party pin, so the check cannot shrink or grow while a pin comes and goes.
   Disjoint requests (08:30–09:30 and 18:00) stay allowed, as today. The legacy `POST purchase` applies the same check
   (its single time against stored requested times). "Active" here also counts a `Terminated` booking whose KTMB
   cancellation is not yet confirmed (an open `BookingCancellations` row), and any ended feature row with an unresolved
   fence (§4.4): its ticket may still be live. The widened rule applies only when either side is a feature row;
   ordinary vs ordinary keeps today's exact-time check and statuses. The new line fields are left out of the
   Idempotency-Key request hash when absent, so retries of pre-deploy ordinary submits still replay.
   **Mixed pairs** (a new feature line vs an ordinary booking of the same passport, date and direction): the feature
   line is refused if it overlaps an ordinary booking that is active, `Terminated` without a **positive** KTMB
   cancellation confirmation (`ktmb-cancellation-confirmed` recorded; a wallet termination has no cancellation row, so
   it counts as unconfirmed until its departure passes), or
   ended without a booking number after it ever entered `Buying` (`LastBuyingAt` set) while its departure has not
   passed — an ordinary row has no fence, so zinc cannot know its Pay never reached KTMB. Ordinary-vs-ordinary keeps
   today's rule.
7. `together: true` lines must share date, direction and the same time set, else `party_mismatch`.
8. Locks: the existing sorted train-slot advisory locks are taken for **every** time of every line (one sorted list),
   user row first — the same single lock order as today. The legacy purchase and `prioritize` keep taking their slot
   lock, which now also covers multi-slot rows that include that time.

### 4.2 Machine reads

- Every **expanded feature option** is filtered by its own departure cutoff (the same closing buffer tin uses) before it is counted or matched in reserve; an option past its cutoff simply stops counting. Ordinary rows keep today's exact counts/reserve queries (snapshot-tested).
- `GET machine/counts` and `GET counts/{dir}/{date}`: ordinary rows keep today's query exactly (`SlotOptions IS NULL`
  and `PartyId IS NULL`, group by `Time`, same `Pickable`). A second query reads pending multi-slot/party rows (same
  `Pickable`) and adds 1 to each effective option. The two are **merged into one row per (direction, date, time)**
  before returning, because tin's CDC overwrites a repeated key (`tin lib/cdc/cdc.go:158-170`). Over-reserving is
  the known cost (up to 3 holds for one person); the buyer hands spare seats on or releases them (§5).
- `GET reserve/{dir}/{date}/{time}`: without `slotAware=true`, today's query **plus** `SlotOptions IS NULL AND PartyId
IS NULL` (old tin never sees the new rows). With `slotAware=true`: `Accepts(x, t)`. Ordering unchanged (priority,
  boost time, created, id) — a multi-slot booking queues in each of its times by its own age (decision 6).
- `GET {id}/queue`: adds `slots: [{time, position, total}]`, one per effective option, using `Accepts` + `AheadOf`.
- Booking reads add, **for feature rows only** (ordinary rows omit every new field, so their JSON is unchanged; the
  existing `paymentAttemptId` of ordinary card bookings on `buying` and machine reads stays exactly as today):
  `slotOptions`, `partyId`, `acceptedTimes` (= effective options, so a pinned member with no `SlotOptions` still
  reports the pin), `paymentAttemptId` (= `BuyAttemptId`) and `payStartedAt` — on every machine read, in every status
  (Buying, Recovering, RMI), so the recoverer always sees the attempt and the fence.
- `GET machine/capabilities` → `{multiSlot: true, payFence: true}` for tin's mode switch (§5).
- Every pin change and every revert **of a feature row** emits a CDC event, so tin's demand counts follow (ordinary
  reverts keep today's behaviour: no event).

### 4.3 `POST buying/{id}?time=HH:mm:ss`

- `time` missing: today's behaviour for an ordinary booking; **409 `slot_required`** for a multi-slot or party booking.
- `time` given: must satisfy `Accepts(booking, time)` (party pin included) **and be before its own closing cutoff**
  (re-checked again at `paying`), else 409 `slot_not_acceptable`, or
  `party_pinned` when the party is pinned to another time. Nothing moves.
- **Same passport, any account (feature rows):** submit only checks the caller's own account (privacy rule: a quote
  never reveals another account's bookings). So **every** final Pending → Buying transition — feature and ordinary, wallet and card (`AuthorizeAndStartBuying`) —
  takes a **passport lock** whenever the database **passport guard** is on (a singleton `MultiSlotSafety` row read
  inside the same transaction, so every zinc replica and writer agrees regardless of its own config) — a transaction advisory lock on
  hash(`PassportKey`, date, direction) — in the one lock order **user → party → passport → booking**, then re-reads
  with a fresh snapshot (read committed, like submit-lines' slot locks) and refuses (409 `passenger_busy`, a hand-off
  code, never shown to customers) when **any** other booking of that passport, date and direction — any account — on
  an overlapping time (overlap = intersection of the immutable **requested** time sets, for pinned parties too):
  - is `Buying`, `Recovering` or `RequireManualIntervention`, or holds a ticket, or has an unresolved fence; or
  - is an **ordinary** row without a booking number that ever entered `Buying` (`LastBuyingAt` set) — in any
    status, incl. recycled `Pending` and ended rows — while its departure has not passed (an ordinary row has no
    fence, so a reverted ordinary attempt may still have a Pay in flight).
    Two concurrent claims for one passport therefore serialize on the passport lock, and a ticket can never be adopted by
    the wrong booking. The guard is evaluated only **after** the lock is held, so an ordinary claim racing a new feature
    submit of another account still serializes. For ordinary-vs-ordinary pairs the guard never refuses (today's
    behaviour); the lock only orders them. Two accounts holding tickets on **different, non-overlapping** trains stays
    possible, as today.
- **`PassportKey`** = a keyed hash (HMAC, server secret) of the normalized passport number, stored on every booking at
  submit. Erasure blanks the passport but keeps `PassportKey` until the booking's protection ends (latest requested
  departure passed and no unresolved fence), then a sweep clears it. The guard and the passport lock use only
  `PassportKey`, so erasure cannot open a hole. From this release every new booking (ordinary too) gets a key.
  **Passport guard lifecycle:** every claim and every feature admission takes a **shared** advisory lock on the guard
  key and reads the guard inside its transaction; turning the guard on or off takes the **exclusive** lock (and, for
  off, checks the drain list under it), so no claim or admission can straddle a toggle. An admin endpoint turns it on
  only after the backfill below; zinc refuses to admit
  any feature line while it is off; it can be turned off only when the drain list (§4.6) is empty. Config flags never
  turn it off.
  **Backfill before activation:** a job keys every existing booking whose departure has not passed; zinc honours
  `SlotAwareBuyerConfirmed` only once the job reports zero un-keyed protected rows. Rows already erased before the
  backfill (blank passport, departure not passed) cannot be keyed: while any exists on a date+direction, feature
  claims on that date+direction are refused (`passenger_busy`) until it departs.
- **Ticket ownership is one table:** Every write of KTMB identifiers (completion, `verified` evidence, and
  the existing `AttachTicket` backfill on a Completed row) goes through the same ticket-key lock and ownership check,
  in any arrival order. `KtmbTickets(BookingNumber, TicketNumber, BookingId, AttemptId, Ambiguous,
CreatedAt)`, written under an advisory lock on the ticket key in the same transaction as completion or `verified`
  evidence, before any capture. **Ordinary-vs-ordinary keeps today's behaviour:** a second ordinary owner is recorded
  with `Ambiguous = true`, never refused. A **feature** claim fails atomically whenever any other owner (incl. an
  ambiguous one) exists; the same owner's evidence and completion coexist. The migration backfills from
  `Completed`/`Terminated` bookings (duplicates recorded as ambiguous).
- Not `Pending` any more (taken on another time) → 409 `booking_not_pending` **for feature rows only**; an ordinary
  row keeps today's generic 409, so tin keeps releasing the seat for it exactly as today.
- Lock order for every transition of a party or feature booking: **user row → party row (`FOR UPDATE`) → passport
  lock → booking row**. The wallet
  path does the check and the `Time = time` + Pending → Buying write in one transaction. The card path checks in
  `Open` and **re-checks in `AuthorizeAndStartBuying`** under the same locks; a lost race (booking taken, or party
  pinned elsewhere) takes the existing "booking changed" branch, which voids the authorisation
  (`Domain/Card/Buyer.cs:126-150`).
- Pin (party only, same transaction): if the party is not pinned, set `PinnedTime = time`,
  `PinnedByBookingId = id` (§7.1).
- Feature rows: a new `BuyAttemptId` is written with the status change (card: the charge id) and returned; every
  later machine transition (`paying`, `complete`, `revert`, `recovering`, `recover-revert`, `manual-intervention`,
  `pay-not-sent`) must carry it (`attemptRequired = true`), else 409 `stale`. **One narrow exception:** helium's
  non-force `revert` (it sends no attempt id, `helium src/lib/reverter.ts:41`) is accepted for a feature row only when
  it is `Buying`, uncaptured, **unfenced** and stuck longer than 5 min — the same rule as today plus "unfenced".

### 4.4 Pay fence: `POST machine/paying/{id}?attemptId=&payToken=`

The one new safety step, for **feature rows only** (ordinary rows keep today's behaviour exactly). Rule: **once Pay
may have reached KTMB, a feature row is never re-opened for another train.** It ends with a ticket, or a human ends it
(refund or complete). It is never re-bought automatically. A ticket-list miss, a KTMB error text or a timeout is never
treated as proof that no money moved (Pay and Complete are separate KTMB calls, `tin lib/buyer/buyer.go:154-183`).

- Tin generates a `payToken` (uuid) per Pay invocation and calls `paying` **once**, after writing its Redis pay intent
  and **before** KTMB Pay. Zinc grants (2xx) only on the **initial** write: `Buying`, no booking number, current
  `BuyAttemptId`, `PayToken` NULL → sets `PayStartedAt` + `PayToken` under the booking row lock (the lock every other
  transition of the row takes, so it is serialized with revert, recovery and duplicate). A repeat with the same token
  answers 409 `already_granted` (never a second grant); tin never retries `paying` — any non-2xx or lost answer goes
  to `pay-not-sent`. Tin Pays only after a 2xx.
- `pay-not-sent` is a compare-and-set under the row lock: it acts only if the row is still `Buying`, uncaptured, on
  the same `BuyAttemptId`, and `PayToken` is NULL or equal to the given token; then it clears the fence and moves to
  `Pending` with today's revert settlement in the same transaction: the exact card authorisation of this attempt is
  claimed for voiding (`BeginCardVoid`, voided after commit), the party pin is recomputed and a feature CDC event is
  emitted. In any other state (already ended by staff, completed, another attempt) it is a no-op 409 `stale`, so a
  delayed abort can never re-open a closed row.
- The 2xx answer also carries `PayStartedAt`; machine reads expose `payStartedAt` and `paymentAttemptId` so the
  recoverer always knows whether an attempt is fenced.

| Transition on a feature row                                                                                           | Unfenced (`PayStartedAt` NULL)                                                         | Fenced                                                                                                                                                                                                             |
| --------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `complete?attemptId=` (current attempt)                                                                               | allowed                                                                                | allowed → `Completed` on the attempt time                                                                                                                                                                          |
| `pay-not-sent?attemptId=&payToken=` (tin never called Pay for this token)                                             | allowed → Pending (abort before the fence write)                                       | allowed only for the **same** `payToken` → clears the fence, Pending                                                                                                                                               |
| non-force `revert` (helium cron, no attempt id; tin's pre-Pay failures)                                               | allowed as today (5 min, no booking number). Safe: `paying` would then fail, so no Pay | refused 409 `pay_started`                                                                                                                                                                                          |
| `recovering` / `manual-intervention` (current attempt)                                                                | allowed                                                                                | allowed; fence kept                                                                                                                                                                                                |
| `recover-revert`, `duplicate`, `refund`, `cancel`, **any** `revert` (automation or admin `force`, from Buying or RMI) | as today                                                                               | refused 409 `pay_started` — every exit to `Pending` checks the fence in the same transaction; the only exception is token-bound `pay-not-sent`                                                                     |
| Admin from `RequireManualIntervention`                                                                                | as today                                                                               | `complete` with the ticket, or **end** it: `refund` / `cancel` with `acceptLoss=true` (customer gets money back; no claim that no ticket exists). Never back to `Pending`. The fence stays unresolved (see below). |

- **Ending is not releasing.** A staff refund gives the customer their money back, but the attempt's possible ticket
  still counts. A row with **no booking number** that ended with `PayStartedAt` set and `FenceResolvedAt` NULL keeps
  **holding the party pin** (§7.1) and stays **active for duplicate admission** (§4.1). Nobody can release it by hand
  (a ticket-list check is a snapshot and cannot rule out a Pay still in flight). It resolves only when the
  **latest requested departure** of the request has passed (`LastSlotTime`, else `Time` — immutable, never the party
  pin), stamped by a sweep. From then on no time of that request (or of its party, which shares the time set) can be
  bought, so nothing is left to protect. The sweep runs independently of the refund job: until it stamps, the
  pin and the guard hold even if members were already refunded.
  v1 has **no** earlier release path (no release by a KTMB cancellation of an observed ticket): an observation is not
  proof of ownership (below).
  Rows **with** a booking number never hold through the fence: their ticket is already tracked by `Completed` /
  `Terminated` + the cancellation outbox (§7.1).

- Known KTMB Pay refusals (today's `revertPatterns`, e.g. wallet empty) are text matches, so for feature rows they
  are treated as uncertain: `recovering`, then RMI. (Decision 10: the safe default costs a few customers their other
  times during a KTMB-wallet incident; staff refund them.)
- Uncertain Pay: tin parks as today (`recovering`, Recovering keeps the recoverer's positive reconciliation: a ticket
  found → `complete` with the item's attempt id). A miss after the grace → `manual-intervention`, never recycle.
- The recoverer first reads zinc's evidence for the attempt (`GET machine/attempt-evidence/{id}?attemptId=`): a
  `verified` record there is enough to complete even if tin crashed before parking the ticket. A Redis-only
  booking-number link counts only together with the attempt's grant token.
- Auto-complete of a fenced feature row needs **attempt-bound** evidence: the recover item of that attempt carries the
  KTMB booking and ticket numbers (the buyer got them from Complete), or the buyer's booking-number link for that
  attempt exists (`tin lib/recoverer/process.go:1013`). A passport-and-train match alone is not enough: without
  attempt-bound evidence the recoverer records what it saw with `attempt-evidence` and parks the row
  (`manual-intervention`).
- **Completion of any feature row** (machine or admin, incl. `complete-no-collect`) must name the ticket's train
  time. Zinc checks it is in the effective options, writes `Time = train` and establishes or validates the party pin
  in the same transaction under user → party → booking locks. Without the buyer's own current-attempt `complete`,
  it also needs a `verified` evidence record whose numbers and train match (an admin cannot complete a pending member
  at 08:30 while the party is pinned to 09:00).
- **Verified evidence is written as soon as KTMB returns it:** right after KTMB Complete answers with booking and
  ticket numbers (before printing), the buyer calls `POST machine/attempt-evidence/{id}?attemptId=&payToken=` with
  kind `verified`. Only the holder of the current attempt's pay grant (`attemptId` + `payToken`, OnlyTin) can write
  `verified`; anything else is `observed`. The buyer's own `complete` of a feature row also carries `payToken`, so a
  completion without a verified record is only ever the grant holder's. If the evidence write fails, the buyer puts the
  train, booking and ticket numbers and the grant token into the encrypted recover item it parks, so any worker can
  retry the write. The buyer keeps its pay intent until zinc committed either the completion
  or this evidence. A `complete` answered 409 `stale` for a feature row is **not** success: the buyer writes the
  verified evidence and keeps the intent until it commits.
- **Staff and an observed-only ticket (v1 keeps it simple):** if tin crashed after KTMB issued a ticket but before
  verified evidence was durable, the row stays in `RequireManualIntervention`. Staff may **refund** the customer
  (`refund` from RMI with `acceptLoss=true`: money back, no claim about KTMB); the pay fence, the pin and the guard stay
  until the fence sweep, so no other train is bought, and the observed ticket stays on our KTMB account as a cost.
  There is no adopt or cancel-then-refund path in v1 (both need trustworthy KTMB status and issue time, which tin's
  scanner does not give today); a later release can add them.
- **Observation vs proof.** `attempt-evidence` rows are observations (kind `observed`), never proof. Only
  attempt-bound evidence (above) counts as `verified`. Admin `complete` of a fenced row requires a `verified` record
  for that attempt whose booking and ticket numbers match what the admin enters; with only observations the admin can
  end the row (refund/cancel), never complete it.
- Late or stale proof (a ticket for an older attempt, or for the current attempt after staff ended the row): tin first
  calls `POST machine/attempt-evidence/{id}` and waits for its 2xx before acknowledging the item — no status guard,
  append-only, deduplicated against the ticket already recorded on the booking, stores booking/ticket numbers with the
  attempt id and train, raises an ops alert, marks the row's party as "unreconciled" — and only then applies its
  usual terminal-state drop. The "unreconciled" marker clears at the fence sweep (latest requested departure passed);
  the evidence is kept. Same-attempt evidence arriving after an `acceptLoss` refund is just recorded under the existing
  fence. Zinc never changes status or voids a charge for it. With the fence this cannot happen in
  normal operation; it is a tripwire that keeps evidence.

### 4.5 Ending unfulfilled bookings

- `RefundList` selects `Pending` rows whose **deadline time** has passed (`coalesce(LastSlotTime, Time)`).
- `Refund(id)` of a **feature row** re-checks the deadline inside its transaction under the same user → party →
  booking locks, so a pin change cannot race it. Ordinary rows: unchanged.
- Recovery's `Departure` rule uses the deadline time for a `Pending`/`Recovering` multi-slot booking; tin still scans
  KTMB for the attempted train (`Time`).
- Tin already stops watching each time at its own closing buffer, so earlier times simply drop out.

### 4.6 Flags (`Booking` options; exposed on `GET Payment/features`)

| Setting                           | Default | Staging | Prod  |
| --------------------------------- | ------- | ------- | ----- |
| `Booking:MultiSlotEnabled`        | false   | true    | false |
| `Booking:MaxSlotsPerLine`         | 3       | 3       | 3     |
| `Booking:PartyTogetherEnabled`    | false   | true    | false |
| `Booking:SlotAwareBuyerConfirmed` | false   | true    | false |

One gate function, used by submit, quote, `Payment/features` and startup:

- `multiSlot` = `MultiSlotEnabled` AND `SlotAwareBuyerConfirmed` AND the database passport guard on AND the existing `multiTripSubmit` gate (card on,
  card bookings on, multi-trip submit on).
- `partyTogether` = `PartyTogetherEnabled` AND `multiSlot`.
- Feature lines are admitted only while the database passport guard (§4.3) is on as well.
- Startup fails if `MultiSlotEnabled` or `PartyTogetherEnabled` is true while `SlotAwareBuyerConfirmed` is false (a
  config mistake should stop the deploy, not run half on).

`Payment/features` adds `multiSlot`, `partyTogether` and `maxSlotsPerLine` **only when on** (absent = off), so the
flags-off answer is byte-identical to today. Turning a flag off stops
**new** submits only; existing feature rows keep their rules (reserve, pin, fence) until they end. Argon gates only the
**pick-times UI** on the flags; existing feature bookings always render from their own row fields.

Runbook (in the zinc PR's docs):

1. Deploy zinc with all flags off; wait until every zinc replica runs it (old and new pods may overlap only while no
   feature row can exist).
2. Deploy tin; `buyer.slotAware: true`; confirm tin logs "slot-aware mode on" (capabilities seen).
3. After every old zinc writer is gone, re-run the `KtmbTickets` ownership backfill over every identifier-bearing
   status and require full coverage.
4. Run the PassportKey backfill, turn the database passport guard on, set `SlotAwareBuyerConfirmed`, then the two
   flags.
5. Rolling back tin or zinc: flags off, wait until `GET Booking/admin/multi-slot-drain` is empty — it lists feature rows (multi-slot **or** party-only) that are active, hold an unresolved fence, carry unreconciled stale proof, or are `Terminated` without a confirmed cancellation — then roll back.

## 5. Tin changes

| Where                            | Change                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| -------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| config `buyer.slotAware` (bool)  | Default false; staging true. Off = byte-for-byte today's calls.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| mode switch                      | With `slotAware` on, tin reads `GET Booking/machine/capabilities` at start and every 5 min; slot-aware mode is on only while it reports `multiSlot` and `payFence`. Otherwise tin acts as old tin and releases the seat for any **feature row** (one carrying `slotOptions` or `partyId`) — fail closed. Ordinary rows (no new fields) are bought as today. No 404 fallback.                                                                                                                                                                                                                                                                                                                                                                                                |
| `offer.go` `GET reserve`         | Adds `slotAware=true` (slot-aware mode only).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| `offer.go` `POST buying`         | **Feature rows only:** adds `time=<hold's time>` after asserting `acceptedTimes` contains it (a mismatch is logged and the seat handed on), and carries `paymentAttemptId` (card and non-card) on every later call. Ordinary rows: today's call, unchanged.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| buyer, before KTMB Pay           | Feature rows only: new `payToken`, then `machine/paying/{id}?attemptId=&payToken=` after `beginPayIntent`. 2xx → Pay. Anything else (or no answer) → withdraw the intent, do **not** Pay, release the seat, `pay-not-sent` with the same token. Ordinary rows: unchanged.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| buyer, Pay failed (feature rows) | Any Pay failure, including today's `revertPatterns` text, is uncertain: never release, `recovering` as today. Ordinary rows: unchanged.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| recoverer                        | For a fenced feature row (`payStartedAt` on the machine read): a found ticket → `complete` with the item's attempt id; a miss after the grace, or a ticket on another booking → `manual-intervention` (never `recover-revert` or `duplicate`).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| `offer.go` hand-off codes        | Feature rows only: 409 `booking_not_pending`, `slot_not_acceptable`, `party_pinned`, `slot_required`, `passenger_busy` join the card codes as "offer the seat to the next booking" (exclude list + existing budget: 3 offers / 30 s / seat age 120 s). Anything else releases.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| CDC / reserver / differ          | No change: zinc's counts already merge every effective option into one row per slot.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| recoverer, durable feature queue | Feature items are routed **at enqueue** (buyer park and pay-intent promotion) to a separate `recover-feature` queue whose entries carry `bookingId` + `attemptId` in clear next to the encrypted payload. Workers claim with a lease (move into a processing sorted set scored by lease expiry, renewed by a heartbeat); any worker reclaims an expired claim atomically (retry, or dead-letter with an alert after the retry budget). An item is removed only after zinc commits the outcome (transition or `attempt-evidence`). Acknowledgement requires the claim's lease token. Tin's weaker sweeps (pay-intent drain, expiry) defer to any queued, claimed or reclaimable feature item for the same booking+attempt; zinc's fence already refuses the helium reverter. |
| recoverer, late proof            | Before dropping an item because the booking is terminal or on another attempt, calls `machine/attempt-evidence/{id}` with what it found (§4.4).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| SDK                              | `BookingPrincipalRes` gains `slotOptions`, `partyId`, `acceptedTimes`, `paymentAttemptId`, `payStartedAt` (optional); new `paying`, `pay-not-sent`, `attempt-evidence`, `capabilities` calls (hand-edit + `pls sdk:gen` when a zinc is up).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |

Rollout: see the runbook in §4.6.

## 6. Pricing

- v1: **every accepted time must cost the same** for this customer (rule 4.1.4). So there is one price, quoted once,
  shown once, authorised once (card) or paid once (PayNow). No partial refunds (PayNow refunds are one row per booking,
  which a later termination refund needs).
- Card: authorised at seat time for the snapshot price, captured at complete — unchanged.
- Wallet: not offered for multi-slot (customer wallet buying is off).
- Later (decision 3): if different prices are wanted, card can authorise the actual time's price at `buying` with a per-time
  price snapshot; PayNow would then need the max up front plus a second refund kind — out of scope.

## 7. Groups: several passengers, several times (owner question "group buy + multi-slot — possible?")

**Yes.** A party = the lines of one submit with `together: true` and the same date, direction and time set. Each
passenger is still its own booking (KTMB sells one passenger per hold today), linked by `PartyId`.

### 7.1 v1 (this build): "same train" — pin on first seat

- **Pin:** the first member whose `buying` wins on time T pins the party: `BookingParties.PinnedTime = T`, written in
  that same transaction under user → party → booking locks (§4.3). Other members' rows are not rewritten; their
  effective options become `{T}` through the shared `Accepts` predicate, so reserve, counts, queue position and
  `buying` all see the pin at once.
- **Recomputed after every transition of any member** (not only the pinner), in the same transaction, under user →
  party → booking locks: the pin stays while **any** member is `Buying`, `Recovering`, `RequireManualIntervention`,
  `Completed`, `Terminated` with its KTMB cancellation not yet confirmed (an open `BookingCancellations` row), or has
  an unreconciled stale proof, or ended with a fence that is not resolved (§4.4) — a
  seat may exist on T. Otherwise it is lifted (`PinnedTime = NULL`) and members match all their times again.
- The recompute also runs on `ktmb-cancellation-confirmed` (it changes no status but can free the pin). A pin change
  emits a CDC event so tin's demand counts follow.
- A `buying` for a member on another time while pinned → 409 `party_pinned`; tin hands the seat on. The card path
  re-checks the pin when adopting the authorisation and voids it on a lost race.
- Honest limit: everyone who gets a seat is **on the same train**, but it is **not all-or-nothing**: if T sells out
  after 2 of 4 seats, 2 travel and 2 are refunded at their deadline (the 2 tickets can be terminated with the normal
  fee). Argon says this plainly before booking.
- Default: argon pre-ticks "Keep us on the same train" for 2+ passengers with the same times (owner: "group-together
  default"); the API default is `false`, so a client that sends nothing gets independent bookings.

### 7.2 Phase 2 (designed, not built): all-or-nothing on one of A/B/C

What it needs, and why it is not in this build:

1. **Gather:** when a hold for time T is offered to a party member, tin parks the hold in `party:{id}:{T}` instead of
   buying. When a set reaches N holds, tin calls `POST buying-party/{partyId}?time=T` (all N Pending → Buying in one
   transaction, one authorisation per booking; any decline voids all and reverts all), then buys the N seats.
2. **Partial holds on A while B could complete:** A and B gather in parallel; the first set to reach N wins, the other
   set's holds are immediately offered to other bookings (exclude the party) or released.
3. **The 12 h rule (owner product rule):** an all-or-nothing party that does not have all N seats on one accepted
   time by **departure − 12 h** fails as a whole. At that moment tin first ramps up the buyer for that time (so our
   own waiting customers are next in line), then releases every seat it was gathering for the party, so those seats
   go to our other customers on that time; the party's bookings end `Refunded` under the guarantee rules. Gathered
   holds are also released earlier when older than the KTMB hold lifetime minus a margin (unknown today: the prober's
   "hold TTL" probe, `tin docs/contributor/prober/features/epoch-prober.mdx` §10.3, must run first).
4. **Atomic pay risk:** N separate KTMB purchases can still fail half way (seat 3 refused at Pay). Either KTMB lets one
   booking carry N passengers on one hold (to probe), or a half-bought party is terminated (fee cost to us). Owner call.
5. **Success model (ferret eron, `docs/research/success-model/` on branch `docs/success-model`):** consumed as
   `multiSlotOutcome({n, slots, sameDay: true}) → {pAllOnAtLeastOneSlot, pNone, perSlot[]}` **by departure − 12 h**
   (the 12 h rule above), built on `ticketChance(...) → {pEver, pBy12h}` with a two-level day/slot factor so times on
   one day are not treated as independent. v1 pin mode (single tickets) shows `ticketChance.pEver` per time and, for
   several times, `1 − P(none of the times frees a seat)` from the same two-level model. Zinc will port the pure
   functions to C# later and return `chance` + band on `quote-lines`; until that port exists this build shows no chance
   figure. Adding `PartyId` and `SlotOptions` to `booking_stats` lets the model learn from v1.

## 8. What the customer sees (argon, mobile first, en / ms / zh)

- **Where:** the checkout trip card (and each cart line in the cart being built by ferret dusty) gets
  "**Other times that work for you**" under the chosen time. Tapping opens a bottom sheet (dialog on desktop) of time
  chips for the same day and direction, each with its price; pick up to 2 more. Chips that cost differently are
  disabled with "Different price"; past-cutoff and not-running times are hidden.
- **Trip summary:** "08:30 · 09:00 · 09:30 — we buy the first one that frees up. You get one ticket." Price shown
  once.
- **Group:** with 2+ passengers on a multi-time trip, a "**Keep us on the same train**" switch (on by default) with the
  plain limit: "Everyone goes on the same train. If not everyone gets a seat, the ones without a seat are refunded."
- **Booking list/detail:** while waiting, "Watching 08:30 · 09:00 · 09:30" with the queue place for each; once bought,
  "Bought 09:00" (other times greyed "no longer watched"). Statuses unchanged.
- **Emails:** booking-received lists all times; booking-completed shows the bought time (it reads `Time`); refunded
  says "none of 08:30, 09:00, 09:30 freed up".
- **Copy:** new keys under `purchaseFlow.multiSlot.*`, `bookings.slots.*` in `{en,ms,zh}.json`, added to
  `CUSTOMER_NAMESPACES`; catalog integrity/ICU tests cover them.
- Gate: the **pick-times UI** (creating a multi-time booking) shows only when `Payment/features.multiSlot` is true. Existing multi-time bookings always render from their own fields, whatever the flags.

## 9. Cancellation, termination, admin

- **Cancel** (while Pending): cancels the whole booking, all times, as today. No per-time removal in v1 (decision 7).
- **Terminate** (after bought): unchanged — the bought ticket, the normal termination fee.
- **Party:** each member cancels/terminates on its own; cancelling a member does not cancel the others (it may lift
  the pin, §7.1).
- **Admin:** booking table shows "08:30 (+2)" with a tooltip of all times and the party id; detail shows all accepted
  times, the attempt time, whether pay started, the party pin and members. A pay-started feature row in RMI offers
  only "complete with ticket" or "refund anyway" with the acknowledgement "a KTMB ticket for <attempt time> may still
  exist; we keep this passenger blocked from other times until <latest requested time>" (`acceptLoss`); never
  "re-open". Filters: `multiSlot=true`, `partyId`.

## 10. Tests

**Zinc (unit + `ZINC_TEST_PG`):**

- submit: alternatives accepted; `slots_price_differs`; `priority_unavailable` (submit and `prioritize`);
  `duplicate_line` for overlapping cart lines (pairwise); `already_booked` against stored requested times (a pin never changes it), also
  from the legacy purchase; disjoint times allowed; flag off → `multi_slot_unavailable` / `party_unavailable`; max 3;
  `party_mismatch`; Idempotency-Key replay.
- reserve: without `slotAware` multi-slot and party rows are invisible; with it `Accepts` matches; queue order mirrors
  `QueuePosition` per time.
- counts: ordinary rows unchanged (snapshot of today's output); a multi-slot booking counts once per effective option;
  ordinary and multi-slot counts for one slot come back as **one** merged row; `Pickable` applied to both.
- **race:** two connections `buying` the same multi-slot booking on 08:30 and 09:00 at once → exactly one Buying, the
  other 409 `booking_not_pending`; card path: exactly one live charge, the loser's authorisation voided. 200 runs.
- `buying` without `time` on a multi-slot/party row → `slot_required`; unaccepted `time` → `slot_not_acceptable`.
- **pay fence:** `paying` then non-force `revert` → 409 `pay_started`, booking stays Buying; `recover-revert`,
  `duplicate`, `refund`, `cancel` of a fenced feature row by automation → 409; admin end from RMI without
  `acceptLoss` refused and never returns to Pending; `pay-not-sent` before and after the fence write, only
  with the same `payToken`; second `paying` with another token refused; `paying` racing a non-force revert (two
  connections) → never both succeed; ordinary rows: none of these rules apply (snapshot of today's transitions).
- **stale proof:** `complete` with an older attempt id → status unchanged (incl. Completed / Terminated), no void,
  evidence stored, alert raised, party pin kept.
- **fence lifecycle:** `paying` repeat with the same token → 409 `already_granted`; delayed `pay-not-sent` after staff
  ended the row, or after completion → no-op 409; staff refund of a fenced row keeps the pin and the duplicate guard
  until the fence sweep; helium revert without attempt id accepted only for an unfenced feature row stuck > 5 min.
- **compatibility:** ordinary rows: booking JSON has no new fields; ordinary revert emits no CDC event; ordinary
  refund path unchanged; a pre-deploy ordinary submit retried after deploy replays (same request hash).
- `attempt-evidence` stores evidence for a Completed / Terminated / Refunded row without changing it.
- **no re-open:** admin `revert?force=true` of a fenced row in Buying or RMI → 409 `pay_started`; staff refund keeps
  the pin and the duplicate guard; only the fence sweep (latest requested departure passed) sets
  `FenceResolvedAt`; `pay-not-sent` voids exactly this attempt's authorisation, recomputes the pin, emits CDC.
- ordinary card bookings: `buying` and machine reads keep today's `paymentAttemptId` (snapshot with flags off).
- **fence expiry:** sweep uses the latest requested departure, never the pin: a party pinned to 08:30 with a
  refunded fenced member keeps the pin and the guard after 08:30 until the latest requested time passes; sweep before
  the refund job and after it give the same result.
- **evidence:** an `observed` record never allows admin `complete` or releases anything; a `verified` one with
  matching numbers does allow `complete`.
- ordinary row taken by another buyer → today's generic 409 (no new code).
- **mixed admission:** an ordinary 08:30 booking cancelled from RMI without a booking number (ever Buying, departure
  not passed) blocks a new {08:30, 09:00} line for that passport; ordinary-vs-ordinary unchanged.
- **feature completion:** admin complete of a pending party member at a time other than the pin → refused; machine or
  admin completion writes `Time = train` and the pin atomically; `complete` 409 `stale` on a feature row is not success.
- option cutoff: an option past its cutoff is not counted, not matched, refused at `buying` and at `paying`.
- mixed admission: an ordinary **wallet** ticket `Terminated` on 08:30 (no cancellation row) blocks a new {08:30,
  09:00} line until its departure passes; a confirmed cancellation unblocks it.
- buyer `complete` of a feature row without `payToken` and without a verified record → refused.
- flags off: `Payment/features` JSON byte-identical to today.
- **cross-account:** a feature `buying` while another account's booking of the same passport is Buying / Recovering /
  RMI / ticketed / fenced on an overlapping time → 409 `passenger_busy`, nothing moves; same for an ordinary `buying`
  against such a feature row.
- recoverer completes from zinc's `verified` evidence after a crash before parking; Redis-only link without grant
  token → parked.
- **passport lock:** two accounts, same passport, identical options, two connections `buying` 08:30 and 09:00 at
  once → exactly one Buying, the other `passenger_busy` (200 runs); an ordinary row reverted by helium while its Pay
  may be in flight (LastBuyingAt set, no booking number) blocks a feature claim on an overlapping time until departure;
  erasure of a fenced/completed row keeps `PassportKey` and the guard still holds.
- ticket ownership: second owner of the same KTMB booking+ticket refused before capture; owner's evidence + completion
  coexist; backfill leaves pre-existing duplicates unclaimed.
- ordinary claim racing another account's new feature submit for the same passport (two connections) → never both
  Buying on overlapping trains; ordinary-vs-ordinary claims never refused by the guard.
- PassportKey backfill: un-keyed protected rows block `SlotAwareBuyerConfirmed`; an erased-before-backfill row blocks
  feature claims on its date+direction until departure.
- second ordinary owner of a KTMB ticket → recorded ambiguous, completion still succeeds as today; feature claim with
  any other owner → refused.
- passport guard: two zinc instances with different config share the DB guard (ordinary claim on a replica with the
  flags off still takes the passport lock); guard off refuses feature admission; guard cannot be turned off while the
  drain list is non-empty; a claim that read the guard off cannot commit after it was turned on (shared vs exclusive
  lock race test), and turning it off cannot miss an uncommitted feature admission; refund from RMI with `acceptLoss`
  keeps the fence, pin and guard.
- `AttachTicket` on a Completed row uses the ownership lock; a feature/ordinary ownership clash is refused in either
  arrival order.
- attempt ids: every machine transition of a feature row without the current `BuyAttemptId` → 409 `stale`.
- CDC: pin change and revert each add one CDC event.
- deadline: `RefundList` uses pin / `LastSlotTime`; `Refund` re-checks under lock (pin set between list and refund).
- party (pin also counts a member with an unreconciled stale proof): pin on first buy; concurrent buys of two members on different times → one wins, other `party_pinned`
  (card path, incl. the re-check at authorisation adoption); pin held through Recovering / RMI / Completed / Terminated-unconfirmed, recomputed after a non-pinner member changes; lifted only when no member holds it.
- Payment/features gate matrix; startup refuses either flag without `SlotAwareBuyerConfirmed`; `PartyTogetherEnabled` alone never opens submit; with all flags off the submit/quote/booking JSON is byte-identical to today (snapshot).

**Tin (`go test`):** offer loop with `slotAware` on/off (exact query params, byte-identical when off); capabilities
mode switch (zinc without capabilities → old behaviour, feature rows released); accepted-time guard; `paying` called
after the pay intent and before Pay (feature rows only), Pay skipped + `pay-not-sent` when it fails or times out; any Pay
failure on a feature row is parked, never released; recoverer parks a fenced feature row on a miss or a foreign ticket and calls `attempt-evidence` before any terminal drop; ordinary rows: every call byte-identical to today; attempt id carried for
non-card feature rows; new hand-off codes (feature rows only) use the exclude list and offer budget; feature recover queue: routing at enqueue, lease claim, reclaim of a dead worker's claim, crash between claim and zinc commit loses nothing, retry exhaustion goes to the dead-letter list; verified evidence written right after KTMB Complete; a stale `complete` keeps the pay intent.

**Argon (vitest + Playwright, mock zinc):** time-chip sheet (max, disabled different-price chips, hidden past cutoff),
summary copy, party switch pre-ticked for 2+ passengers, booking detail watching/bought states, admin column, en/ms/zh
catalogs, phone + desktop screenshots.

## 11. Owner decisions (safe default in brackets; the build uses the default)

1. **Groups:** same train only, not all-or-nothing, for now? [Yes. All-or-nothing comes later.]
2. **How many times per booking?** [Up to 3.]
3. **Times with different prices?** [Not allowed; the customer drops one.]
4. **Priority boost on a multi-time booking?** [Not allowed.]
5. **Payment:** [Card now; PayNow once it ships; no wallet.]
6. **Queue order on the extra times:** [Same as everyone: priority, then who booked first.]
7. **Change times after booking?** [No; cancel and rebook.]
8. **When does an unfilled booking end?** [After its last time departs.]
9. **Same passenger on two different trains that day (e.g. 08:30 and 18:00)?** [Still allowed, as today.]
10. **A multi-time booking whose payment to KTMB failed or is unclear:** [Staff refund or complete it; it is
    never re-tried on another time automatically, to rule out two tickets.]

## 12. Build plan (after review)

1. zinc PR: model + migration, submit/quote, counts, reserve, buying, pay fence, refund deadline, party pin, flags +
   activation guard, tests, docs.
2. tin PR: `buyer.slotAware`, offer loop params, accepted-time guard, `paying` call, hand-off codes, tests.
3. argon PR: features flags, time-chip sheet, party switch, trips views, admin column, i18n, tests, screenshots.
4. infra PR (staging only): `Booking:MultiSlotEnabled`, `Booking:PartyTogetherEnabled`,
   `Booking:SlotAwareBuyerConfirmed`, tin `buyer.slotAware`. Prod untouched.
