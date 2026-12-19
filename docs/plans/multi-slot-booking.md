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

| Risk                                                                    | Why it cannot buy a second ticket                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ----------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| KTMB result unknown (timeout, crash after Pay, before zinc recorded it) | Before KTMB Pay, tin records the pay start **in zinc** (`POST machine/paying/{id}?attemptId=`, §4.4). From then on zinc refuses every automatic revert of that attempt, so the booking cannot go back to `Pending`. Only two exits: complete (ticket proven), or the recoverer's recycle, which today already waits out the uncertain grace and needs a **definitive** "not on our KTMB account" scan of the attempted train (`tin lib/recoverer/process.go:143-184`). Admin force-revert of a pay-started attempt needs an explicit "I checked KTMB: no ticket" confirmation. |
| Stuck-Buying reverter cron (helium, 5 min)                              | Today it can revert a `Buying` booking whose Pay is still in flight at KTMB (zinc does not know about tin's Redis pay intent). With the pay fence, zinc refuses a non-force revert once pay started; before pay started no money was asked of KTMB, so reverting is safe.                                                                                                                                                                                                                                                                                                      |
| Queue redelivery of the same hold                                       | Unchanged: `SETNX buyer:hold:{holdId}` (24 h) drops duplicates before any zinc or KTMB call; and the zinc guard would refuse a second `buying` anyway.                                                                                                                                                                                                                                                                                                                                                                                                                         |
| A hold on 08:30 still open while 09:00 is processed                     | Holds are seats, not bookings. Whichever `buying` wins owns the booking; the other hold's `buying` is refused and the seat is handed to the next booking or released (§5). A failed 08:30 buy that never reached Pay releases its hold, then reverts; only then can 09:00 claim the booking.                                                                                                                                                                                                                                                                                   |
| Old tin + new zinc during rollout                                       | A multi-slot or party booking is **invisible** to `GET reserve` without `slotAware=true`, and `buying` **without** `time` is refused (409 `slot_required`) for such a booking. So old tin can never claim one, even if a party pin moves a member between its reserve and buying calls.                                                                                                                                                                                                                                                                                        |
| Same passenger, overlapping times, in two bookings or two cart lines    | Refused (`already_booked` / `duplicate_line`) when the time sets overlap, checked pairwise inside the cart and against stored bookings, in submit, PayNow orders and the legacy purchase, under the same slot locks (§4.1).                                                                                                                                                                                                                                                                                                                                                    |

## 3. Data model

**Decision: one booking with an ordered set of acceptable times (not linked bookings).** Linked bookings would be N
rows for one ticket and would need a cross-row lock to never buy two; one row gets that for free from the existing
guard, and every money rule (one charge, one refund row, one termination) stays per booking.

New nullable columns on `Bookings`:

| Column         | Type                       | Meaning                                                                                                                                       |
| -------------- | -------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------- |
| `SlotOptions`  | `time without time zone[]` | All accepted times in the customer's order (first = first choice). NULL for a normal booking. Immutable after submit.                         |
| `LastSlotTime` | `time without time zone`   | `max(SlotOptions)`, stored at submit so SQL can find the booking's eligibility deadline. NULL for a normal booking.                           |
| `PartyId`      | `uuid` → `BookingParties`  | Passengers of one submit who must travel on the same train (§7). NULL = independent.                                                          |
| `PayStartedAt` | `timestamptz`              | Set by `machine/paying` for the current buy attempt (§4.4); cleared when an attempt ends ticketless (revert / recycle). NULL = Pay not begun. |

New table `BookingParties(Id uuid PK, UserId, PinnedTime time NULL, PinnedByBookingId uuid NULL, CreatedAt)`.

Words used below:

- **Attempt time** = `Time`. The first choice at submit, then the train of the latest buy attempt, written in the same
  transaction as Pending → Buying, and the train actually bought once Completed. Everything about a ticket (complete,
  recovery scan, termination, emails, stats) keeps reading `Time` unchanged.
- **Effective options** = `{party.PinnedTime}` when the booking's party is pinned, else `SlotOptions`, else `{Time}`.
  The one predicate `Accepts(booking, t)` = `t ∈ effective options` is shared by reserve, counts, queue position and
  `buying` (one EF expression, like `BookingQueue.AheadOf`).
- **Deadline time** = `party.PinnedTime` when pinned, else `LastSlotTime`, else `Time`. Used for "ended unfulfilled"
  (refund) and recovery's departure rule.

Migration `AddMultiSlotBookings`: the four columns, the table, a GIN index on `SlotOptions`. Additive; forward-only
like `AddBookingSubmissions` (party rows anchor live bookings).

## 4. Zinc changes

### 4.1 Submit and quote (`quote-lines`, `submit-lines`; PayNow orders reuse the same line)

Each line gains optional `alternativeTimes: ["HH:mm:ss"]` (0–2 entries; total times per line ≤
`Booking:MaxSlotsPerLine`, default 3) and optional `together: bool` (default **false** in the API; argon pre-ticks it,
§8). Validation, all in the existing submit transaction:

1. Flag `Booking:MultiSlotEnabled` on (else a line with alternatives is 422 `line_problems` reason
   `multi_slot_unavailable`); `together: true` needs `Booking:PartyTogetherEnabled` (else `party_unavailable`).
2. Every time runs (timetable + schedule exclusions) and is before its cutoff at submit → else `not_running` /
   `past_cutoff`.
3. Duplicate times inside a line → `duplicate_line`.
4. **Same price rule (v1, agreed with summer for PayNow):** every time must quote the same final price for this user →
   else `slots_price_differs` (the quote returns per-time prices so argon can show them).
5. Priority on a multi-slot line → `priority_unavailable`; `POST {id}/prioritize` also refuses a multi-slot or party
   booking (`priority_unavailable`) (decision 4).
6. **One-ticket scope:** for one passport, date and direction, two active requests may not share any time. Checked
   pairwise between the cart's lines (`duplicate_line`) and against this account's active bookings' effective options
   (`already_booked`). Disjoint requests (08:30–09:30 and 18:00) stay allowed, as today. The legacy `POST purchase`
   applies the same check (its single time against stored effective options).
7. `together: true` lines must share date, direction and the same time set, else `party_mismatch`.
8. Locks: the existing sorted train-slot advisory locks are taken for **every** time of every line (one sorted list),
   user row first — the same single lock order as today. The legacy purchase and `prioritize` keep taking their slot
   lock, which now also covers multi-slot rows that include that time.

### 4.2 Machine reads

- `GET machine/counts` and `GET counts/{dir}/{date}`: ordinary rows keep today's query exactly (`SlotOptions IS NULL`
  and `PartyId IS NULL`, group by `Time`, same `Pickable`). A second query reads pending multi-slot/party rows (same
  `Pickable`) and adds 1 to each effective option. The two are **merged into one row per (direction, date, time)**
  before returning, because tin's CDC overwrites a repeated key (`tin lib/cdc/cdc.go:158-170`). Over-reserving is
  the known cost (up to 3 holds for one person); the buyer hands spare seats on or releases them (§5).
- `GET reserve/{dir}/{date}/{time}`: without `slotAware=true`, today's query **plus** `SlotOptions IS NULL AND PartyId
IS NULL` (old tin never sees the new rows). With `slotAware=true`: `Accepts(x, t)`. Ordering unchanged (priority,
  boost time, created, id) — a multi-slot booking queues in each of its times by its own age (decision 6).
- `GET {id}/queue`: adds `slots: [{time, position, total}]`, one per effective option, using `Accepts` + `AheadOf`.

### 4.3 `POST buying/{id}?time=HH:mm:ss`

- `time` missing: today's behaviour for an ordinary booking; **409 `slot_required`** for a multi-slot or party booking.
- `time` given: must satisfy `Accepts(booking, time)` (party pin included), else 409 `slot_not_acceptable`, or
  `party_pinned` when the party is pinned to another time. Nothing moves.
- Not `Pending` any more (taken on another time) → 409 `booking_not_pending` (today a generic 409).
- Lock order for every transition of a party booking: **user row → party row (`FOR UPDATE`) → booking row**. The wallet
  path does the check and the `Time = time` + Pending → Buying write in one transaction. The card path checks in
  `Open` and **re-checks in `AuthorizeAndStartBuying`** under the same locks; a lost race (booking taken, or party
  pinned elsewhere) takes the existing "booking changed" branch, which voids the authorisation
  (`Domain/Card/Buyer.cs:126-150`).
- Pin (party only, same transaction): if the party is not pinned, set `PinnedTime = time`,
  `PinnedByBookingId = id` (§7.1).

### 4.4 Pay fence: `POST machine/paying/{id}?attemptId=`

The one new safety step. Tin calls it right before KTMB Pay (after its Redis pay intent, before Pay):

- Accepts only `Buying`, no booking number, and the current attempt (card: the charge id; wallet: the `Buying` stamp).
  Sets `PayStartedAt`. Idempotent for the same attempt. Any failure → tin does not Pay and releases the seat.
- `revert` (non-force, the helium cron) is refused 409 `pay_started` when `PayStartedAt` is set.
- `revert?force=true` (admin) with `PayStartedAt` set additionally needs `ticketlessConfirmed=true`; the admin dialog
  shows the attempt time and asks the human to check KTMB first.
- `recover-revert` (recycle) and `revert` clear `PayStartedAt` (the attempt ended ticketless) and, for a party, lift
  the pin when no member is `Buying`, `Recovering`, `RequireManualIntervention` or `Completed` (§7.1).
- Applies to every booking, but only slot-aware tin calls it. Old tin never buys multi-slot or party bookings (§4.3),
  so the rule is a pure addition for ordinary rows.

### 4.5 Ending unfulfilled bookings

- `RefundList` selects `Pending` rows whose **deadline time** has passed (`coalesce(pin, LastSlotTime, Time)`).
- `Refund(id)` re-checks the deadline inside its transaction under the same user → party → booking locks, so a pin
  change cannot race it.
- Recovery's `Departure` rule uses the deadline time for a `Pending`/`Recovering` multi-slot booking; tin still scans
  KTMB for the attempted train (`Time`).
- Tin already stops watching each time at its own closing buffer, so earlier times simply drop out.

### 4.6 Flags (`Booking` options; exposed on `GET Payment/features`)

| Setting                        | Default | Staging | Prod  |
| ------------------------------ | ------- | ------- | ----- |
| `Booking:MultiSlotEnabled`     | false   | true    | false |
| `Booking:MaxSlotsPerLine`      | 3       | 3       | 3     |
| `Booking:PartyTogetherEnabled` | false   | true    | false |

`Payment/features` adds `multiSlot` (= `MultiSlotEnabled` AND the `multiTripSubmit` gate), `maxSlotsPerLine` (0 while
off) and `partyTogether` (= `PartyTogetherEnabled` AND `multiSlot`). Turning a flag off stops **new** submits only;
existing multi-slot bookings and pinned parties keep their rules until they end.

Activation guard: zinc refuses to start with `MultiSlotEnabled=true` unless `Booking:SlotAwareBuyerConfirmed=true`,
which infra sets only once the tin release with `buyer.slotAware` is deployed in that landscape. Rolling tin back
while multi-slot bookings are still waiting is a runbook step: first turn the flag off, let the waiting ones end.

## 5. Tin changes

| Where                           | Change                                                                                                                                                                                                                                    |
| ------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| config `buyer.slotAware` (bool) | Default false; staging true. Off = byte-for-byte today's calls.                                                                                                                                                                           |
| `offer.go` `GET reserve`        | Adds `slotAware=true`.                                                                                                                                                                                                                    |
| `offer.go` `POST buying`        | Adds `time=<hold's time>`. Before calling, asserts the returned booking accepts the hold's time; a mismatch is logged and the seat handed on.                                                                                             |
| buyer, before KTMB Pay          | Calls `machine/paying/{id}?attemptId=` after `beginPayIntent`; on any failure withdraws the intent, does not Pay, releases the seat and reverts as for "failed before payment".                                                           |
| `offer.go` hand-off codes       | 409 `booking_not_pending`, `slot_not_acceptable`, `party_pinned`, `slot_required` join the card codes as "offer the seat to the next booking" (exclude list + existing budget: 3 offers / 30 s / seat age 120 s). Anything else releases. |
| CDC / reserver / differ         | No change: zinc's counts already merge every effective option into one row per slot.                                                                                                                                                      |
| Recover DTO, park, complete     | No change: they carry the attempt time, which zinc wrote to `Time` at `buying`.                                                                                                                                                           |
| SDK                             | `BookingPrincipalRes` gains `slotOptions`, `partyId`; new `paying` call (hand-edit + `pls sdk:gen` when a zinc is up).                                                                                                                    |

Rollout order: zinc (flags off) → tin with `slotAware` (staging) → infra sets `SlotAwareBuyerConfirmed` and the flags
(staging) → argon. New tin on old zinc: the extra params are ignored, `paying` 404s → tin treats 404 on `paying` as
"fence not available" **only** when the booking has no `slotOptions`/`partyId` (old zinc has neither), and Pays as
today.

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
- **Held while** any member is `Buying`, `Recovering`, `RequireManualIntervention` or `Completed` (a seat may exist or
  does exist on T). `Terminated`, `Cancelled`, `Refunded` and `Duplicate` members do not hold it.
- **Lifted** (`PinnedTime = NULL`) only inside a transition that ends an attempt ticketless (`revert`,
  `recover-revert`, refund/cancel/duplicate of the pinning member) **and** leaves no member in a holding state —
  checked under the party lock. Members then match all times again.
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
- Gate: shown only when `Payment/features.multiSlot` is true (admins see it as today's flags allow).

## 9. Cancellation, termination, admin

- **Cancel** (while Pending): cancels the whole booking, all times, as today. No per-time removal in v1 (decision 7).
- **Terminate** (after bought): unchanged — the bought ticket, the normal termination fee.
- **Party:** each member cancels/terminates on its own; cancelling a member does not cancel the others (it may lift
  the pin, §7.1).
- **Admin:** booking table shows "08:30 (+2)" with a tooltip of all times and the party id; detail shows all accepted
  times, the attempt time, whether pay started, the party pin and members. Force-revert of a pay-started attempt
  asks "I checked KTMB for <attempt time>: no ticket" (`ticketlessConfirmed`). Filters: `multiSlot=true`, `partyId`.

## 10. Tests

**Zinc (unit + `ZINC_TEST_PG`):**

- submit: alternatives accepted; `slots_price_differs`; `priority_unavailable` (submit and `prioritize`);
  `duplicate_line` for overlapping cart lines (pairwise); `already_booked` against stored effective options, also
  from the legacy purchase; disjoint times allowed; flag off → `multi_slot_unavailable` / `party_unavailable`; max 3;
  `party_mismatch`; Idempotency-Key replay.
- reserve: without `slotAware` multi-slot and party rows are invisible; with it `Accepts` matches; queue order mirrors
  `QueuePosition` per time.
- counts: ordinary rows unchanged (snapshot of today's output); a multi-slot booking counts once per effective option;
  ordinary and multi-slot counts for one slot come back as **one** merged row; `Pickable` applied to both.
- **race:** two connections `buying` the same multi-slot booking on 08:30 and 09:00 at once → exactly one Buying, the
  other 409 `booking_not_pending`; card path: exactly one live charge, the loser's authorisation voided. 200 runs.
- `buying` without `time` on a multi-slot/party row → `slot_required`; unaccepted `time` → `slot_not_acceptable`.
- **pay fence:** `paying` then non-force `revert` → 409 `pay_started`, booking stays Buying; force revert without
  `ticketlessConfirmed` refused; `recover-revert` clears `PayStartedAt`; `paying` for a stale attempt refused.
- deadline: `RefundList` uses pin / `LastSlotTime`; `Refund` re-checks under lock (pin set between list and refund).
- party: pin on first buy; concurrent buys of two members on different times → one wins, other `party_pinned`
  (wallet and card paths); pin held through Recovering / RMI / Completed; lifted only when no member holds it.
- Payment/features gate matrix; activation guard refuses `MultiSlotEnabled` without `SlotAwareBuyerConfirmed`.

**Tin (`go test`):** offer loop with `slotAware` on/off (exact query params, byte-identical when off); accepted-time
guard; `paying` called after the pay intent and before Pay, Pay skipped and seat released when it fails; new
hand-off codes use the exclude list and offer budget.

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

## 12. Build plan (after review)

1. zinc PR: model + migration, submit/quote, counts, reserve, buying, pay fence, refund deadline, party pin, flags +
   activation guard, tests, docs.
2. tin PR: `buyer.slotAware`, offer loop params, accepted-time guard, `paying` call, hand-off codes, tests.
3. argon PR: features flags, time-chip sheet, party switch, trips views, admin column, i18n, tests, screenshots.
4. infra PR (staging only): `Booking:MultiSlotEnabled`, `Booking:PartyTogetherEnabled`,
   `Booking:SlotAwareBuyerConfirmed`, tin `buyer.slotAware`. Prod untouched.
