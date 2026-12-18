# Payments v2: card on file, charge-at-seat, automated refunds, multi-passenger & bulk, recurring, insurance

Status: **design only, no code yet** · Date: 2026-12-13 · **Revision 3** (owner direction, §14)
Scope: zinc (API), tin (robot), argon (Next.js site). helium: one small change (§5.8).
All Airwallex work here is **sandbox only**: no live keys, no real money, no real KTMB reservations or purchases.

---

## 0. Summary for the owner (read this first)

**The model (owner's decision, revision 3)**

1. **Card on file.** A customer saves a card once (with a 3-D Secure check). **Wallet mode stays exactly as it is today.** At checkout the customer picks **Wallet** or **Card**.
2. **Card tickets wait in the queue unfunded.** No money is held at checkout. The booking shows **"Card · not charged yet"**.
3. **We charge only when the robot has a seat.** When tin has a KTMB seat reserved for that ticket, and **before we pay KTMB**, zinc authorises the saved card (a merchant-initiated charge). We **capture the moment KTMB confirms the ticket**, and **void** the authorisation if the buy fails.
4. **Declined card → the seat goes to the next ticket in the queue** (or is released if none can use it in time). The declined ticket is paused (it keeps its place in the queue) and the customer is told how to fix it.
5. **What this removes.**
   - No hold sits on the card while the ticket waits in the queue. An authorisation normally lives seconds to minutes, and every one is either captured or voided.
   - "Bought the ticket but couldn't charge" becomes **rare**, not impossible: the money is authorised before we pay KTMB. What is left is small and capped (§5.7, §5.11):
     - a capture held up by an outage;
     - a purchase whose KTMB outcome is unclear;
     - a chargeback later on.
   - A voided authorisation can still show on the customer's statement for a few days until their bank drops it. The site says so.
6. **One booking, several passengers.** A booking can hold several passengers, but **each passenger is a separate ticket**, bought and charged on its own. Some may succeed and others may not, and they may not sit together. The site says so plainly (§8).
7. **Automated refunds, recurring buy and insurance** stay as designed: refunds back to the card after KTMB confirms a cancellation; standing orders; no real insurance.

**New risks this model brings, and how we handle them** (§5.11): unfunded tickets cost the customer nothing to place, so someone could spam the queue and make the robot reserve seats that then fail. Controls:

- a verified (3DS) card is required;
- per-user, per-card and per-train caps;
- decline "strikes" that pause card use;
- only tickets that can actually pay count as robot demand;
- the same passport can't be queued twice on one train;
- merchant-wide limits that pause card charging if declines or unpaid amounts spike.

**Wallet tickets are protected:**

- the robot handles a wallet ticket exactly as today;
- a slow or declining card never holds up wallet buying, and a load test must prove this before launch.

**One thing we can't measure ourselves:** how long KTMB holds a reserved seat (we must not reserve real seats). Until it's known, the robot assumes a short 4-minute window and only charges a card when enough of that time is left (D17).

**Decisions you need to make:** §13 (each has a recommendation).

---

## 1. Goals, non-goals, constraints

Goals

- Add **card** as a second way to pay. **Wallet top-up and all wallet booking behaviour stay unchanged.**
- Card tickets queue **unfunded**. Authorise only when tin holds a KTMB seat for that ticket, before paying KTMB. Capture right after KTMB confirms. Void on any failure.
- On decline, hand the seat to the next ticket and notify the customer.
- Multi-passenger bookings (separate tickets) and bulk buy.
- Automated refunds, recurring buy, and an answer on insurance.

Non-goals (v1)

- Holding money at checkout (removed by the owner).
- Wallet fallback when a card fails (removed: wallet stays unchanged).
- Group "all seats or nothing" purchases.
- Splitting one ticket across wallet + card.
- More than one active saved card per user.
- Auto-approving wallet withdrawals (§6).

Constraints (FORK-CONTEXT): sandbox Airwallex only; never reserve or buy real KTMB tickets (tin stays mocked/dry-run); changes are additive (existing rows default to `Wallet`).

---

## 2. Where we are today (code facts)

### 2.1 Wallet top-up

- `POST /api/v1/Payment/{walletId}` → `AirwallexGateway.Create` makes a PaymentIntent (`request_id` = `merchant_order_id` = a bare Guid) → argon `redirectToCheckout`. Files: `App/Modules/Payments/Data/AirwallexGateway.cs`, `argon/src/features/money/deposit-view.tsx`.
- Webhook → `AirwallexWebhookService`: `transfer.*` → withdrawals; `refund.*` → withdrawal fragments; **everything else** → `Guid.Parse(request_id)` → deposit completion.

### 2.2 Booking money flow (wallet)

Files: `Domain/Booking/Service.cs`, `App/Modules/Wallets/Data/WalletRepository.cs`.

| Step                              | Wallet move                                                                                    | Ledger row                                                                                                            |
| --------------------------------- | ---------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `Create`                          | `BookStart`: Usable → BookingReserve                                                           | `BookingRequest`; `Booking.TransactionId` points here; analytics treat its `Amount` as revenue for completed bookings |
| `Prioritize`                      | `Collect` fee from Usable                                                                      | `PriorityFee`                                                                                                         |
| `Complete`                        | `BookEnd(collect)`                                                                             | `BookingComplete`                                                                                                     |
| `Cancel` / `Refund` / `Duplicate` | `BookEnd(revert)` + priority fee back                                                          | matching rows + `PriorityFee` reversal                                                                                |
| `Terminate`                       | `Deposit(amount − fee)` **immediately**, then a fire-and-forget Redis push to tin's terminator | `BookingTerminated`                                                                                                   |
| `CompleteNoCollect` (admin)       | none (manual-ledger bypass)                                                                    | none                                                                                                                  |

Each `Booking` row is **one passenger, one ticket**. Transitions run in one RepeatableRead transaction with status guards. Purchase needs ≥ 3 h before departure.

### 2.3 Withdrawals and automated card refunds (exist today)

- `WithdrawalMethod.CardRefund` refunds wallet money to the cards that funded **deposits**. `RefundPool` = captured deposit intents (180 days) − gateway refunds − zinc fragments not yet at the gateway. `RefundPlanner` splits oldest-first; `refund.*` webhooks; reconcile sweeps; ARN backfill.
- Settings: `CardRefundEnabled`, `PayNowMode` (`FallbackOnly`), `SweepEnabled` (**off**). tin's withdrawer has its own local switch too.

### 2.4 How tin gets and buys a seat (where the card hook goes)

1. **Seat producers.** Two parts of tin create seats, and both push the same encrypted `ReserveDto` onto the `reserver` **Redis list** (a queue, not a Redis stream):

   - the **reserver** (`lib/reserver/reserver.go`, `reserve()` → KTMB `POST /v1/shuttletrip/Reserve`);
   - the **epoch prober** (`docs/EPOCH-PROBER.md`).

   A seat is held on KTMB from this moment. `ReserveDto` = `{userData, bookingData, passengerData, direction, date, time}`. Both producers leave `passengerData` empty. It has **no timestamp**. The reserver returns without releasing the seat if the queue push fails; the prober persists some failed releases.

2. **How many seats tin reserves** comes from zinc's Pending demand (`GET Booking/counts` + CDC → `needed`). Unfunded card tickets would raise this number (§5.11).
3. **The buyer** (`lib/buyer/client.go`, `buy()`; one consumer, chart `replicaCount: 1`) **pops destructively** (`BRPop`), then:

   1. `GET Booking/reserve/{slot}` → the next Pending booking (priority by boost time, then oldest, then Id);
   2. `POST Booking/buying/{id}` (Pending → Buying);
   3. `Buyer.Buy` (`lib/buyer/buyer.go`): KTMB `BookStart` (`/v1/bookshuttle/GetBookingForUpdate`) → sleep → `SetPassenger` → sleep → `Pay` (from **our** KTMB e-wallet) → sleep → `Complete` → sleep → `PrintTicket`;
   4. `POST Booking/complete/{id}` with the PDF, retried.

   `sleepBuffer` is 3 s by default (`config/app/settings.yaml`), so a buy takes roughly 12 s of sleeps plus 5 KTMB calls. Each KTMB call can take up to 60 s (`lib/ktmb/http.go`). `BookStart` returns the tokens that `SetPassenger` uses, and every step rotates them. On a 404 the buyer calls KTMB `Cancel` but checks only for a transport error, not KTMB's `Status`, so a release is not confirmed today.

4. **KTMB's `BookStart` and `SetPassenger` responses include expiry fields** (`bookingExpiryDateTime` string, `bookingExpiryTimeSpan` map), the amount and currency, and our e-wallet balance (`lib/ktmb/res.go`). Their meaning is **unverified**: time zone, unit, which call starts the clock, and whether a call extends the hold. tin ignores them today.
5. **How long KTMB holds a reserved seat is not known from our code or public sources.** tin's own `docs/EPOCH-PROBER.md` lists "Hold TTL … measure expiry" as an open item. KTMB's public terms only say online purchases must be made ≥ 15 min before departure ([KTMB T&C, Sep 2025](https://ktmb.com.my/assets/pdf/2025/APPENDIX%201_TERMS%20AND%20CONDITIONS_%20ETS,%20INTERCITY%20&%20SHUTTLE%20TICKET%20SEP%202025.pdf)). We may not reserve real seats to measure it, so the design uses a **conservative assumed window**, cross-checked against the KTMB fields at runtime (§5.4), until the owner supplies real data (D17).
6. **Errors**:

   - `RevertError` (KTMB e-wallet too low) → release the seat, raise the wallet-low flag, force-revert to Pending;
   - `ConflictError` → park as `Recovering`;
   - `PurchasedError` → park with the ticket ids.

   The recoverer finds tickets on our KTMB account by departure, direction and passport, and force-completes through the same `complete` endpoint. helium's reverter recycles bookings stuck in `Buying` for more than 5 min; helium's refunder refunds Pending bookings past departure.

7. **Other zinc baseline facts the build must respect:**
   - wallet `Cancel` also accepts an uncaptured `RequireManualIntervention` booking;
   - `Terminate` awaits the terminator push after commit but ignores its errors (best effort);
   - a webhook GUID change touches `ReqModels`, `ResModel`, `EventModels` and the `PaymentController` webhook binding.

### 2.5 Traps in today's code the new design must fix

1. Webhook router sends unknown events to `Guid.Parse` → non-2xx → Airwallex retries for about 3 days.
2. `merchant_order_id` is typed `Guid` in `EventModels`.
3. **`Payments` is the withdrawal refund pool**: card-ticket charges must never be stored there.
4. Gateway fees are discovered from typed source tables; card charges need their own discovery.
5. Webhook timestamps are not age-checked and event ids are not stored.
6. Deposit intents must stay customer-less (with `customer_id`, the checkout pre-ticks "Save my card").
7. Existing hazards that card tickets make more expensive (fixed for card tickets; recommended for wallet later, D14):
   - a crash after KTMB `Pay` leaves `Buying` with no ticket ids, which can then be recycled and re-bought;
   - nothing stops one KTMB ticket from being claimed by two bookings;
   - terminator delivery is unconfirmed;
   - two withdrawal approvals on one wallet can plan against the same deposits.

---

## 3. Airwallex and card-network facts (Singapore entity)

"Unconfirmed" = Phase 0 must check it in the sandbox or with the Airwallex account manager.

| Topic                        | Fact                                                                                                                                                                                                                                                                                                    | Source                                                                                                                                                                           |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Card on file                 | `PaymentConsent`, `next_triggered_by=merchant`, `merchant_trigger_reason=unscheduled` (default). Statuses `REQUIRES_PAYMENT_METHOD`, `REQUIRES_CUSTOMER_ACTION`, `VERIFIED`, `DISABLED`.                                                                                                                | https://www.airwallex.com/docs/api/payments/payment_consents/create , https://www.airwallex.com/docs/api/payments/payment_consents/verify                                        |
| Saving a card in the browser | Zero-amount PaymentIntent with `customer_id` + `payment_consent`, confirmed by the Card Element / Drop-in / HPP (`three_ds_action: FORCE_3DS`). Read the consent id from the intent/webhook.                                                                                                            | https://www.airwallex.com/docs/payments/integration-options/web-checkout/save-and-reuse-payment-details , https://www.airwallex.com/docs/js/payments/hosted-payment-page/        |
| MIT charge                   | Create intent with `customer_id`; confirm with `payment_consent_id` (or `payment_method.id` + `triggered_by:"merchant"`). alcohol.zinc runs the consent form with `auto_capture:true`; consent-based **manual capture is unconfirmed**.                                                                 | https://www.airwallex.com/docs/api/payments/payment_intents/confirm , `alcohol.zinc/App/Modules/Payment/Airwallex/ReqModels.cs`                                                  |
| Authorise, then capture      | `payment_method_options.card.auto_capture:false` → `REQUIRES_CAPTURE`; `POST /payment_intents/{id}/capture {amount, request_id}`; never above the authorised amount. `PENDING_REVIEW` = authorised but under risk review.                                                                               | https://www.airwallex.com/docs/payments/payment-operations/manage-payments/place-a-hold-on-a-payment-method , https://www.airwallex.com/docs/payments/reference/payment-statuses |
| Authorisation life           | Days, not minutes: Airwallex "most schemes … 7 days" / "typically 5 days"; Visa MIT about 5 days. Not a guarantee. **In this model an auth is captured or voided within minutes**, so its life only matters for rare parked recoveries (§5.7).                                                          | same + https://usa.visa.com/dam/VCOM/download/about-visa/visa-rules-public.pdf                                                                                                   |
| Void                         | `POST /payment_intents/{id}/cancel` releases the hold; the issuer removes it "in the coming days". Visa: reverse unused auths within 24 h.                                                                                                                                                              | https://www.airwallex.com/docs/payments/payment-operations/manage-payments/cancellations                                                                                         |
| Latency                      | Airwallex publishes **no** authorisation latency figure. Its server SDK's default request timeout is **30 s**. Its rate-limit guide says to mock with latency measured from real calls. We set our own timeout (§5.4) and measure p50/p95/p99.                                                          | https://www.airwallex.com/docs/developer-tools/sdks/server-side-sdks-(beta).md , https://www.airwallex.com/docs/developer-tools/api/rate-limits                                  |
| Refunds                      | Full/partial, multiple partials; `RECEIVED → ACCEPTED → SETTLED` / `FAILED`; `refund.*` webhooks; not while disputed; posting time varies by issuer.                                                                                                                                                    | https://www.airwallex.com/docs/api/payments/refunds , https://www.airwallex.com/docs/payments/payment-operations/manage-payments/refunds                                         |
| SG fees (1 Dec 2026)         | Domestic **3.30% + S$0.50**, international (incl. Malaysian cards) **3.60% + S$0.50**. The S$0.50 is a per-transaction gateway fee, also charged on **attempted** transactions (so a declined or voided auth costs S$0.50). Refund S$0.50; chargeback S$15. Charge in SGD.                              | https://www.airwallex.com/en-sg/pricing , https://www.airwallex.com/en-sg/terms/fee-schedule                                                                                     |
| 3DS in SG                    | No PSD2-style merchant SCA law found; liability shift needs 3DS on that transaction (MITs don't inherit it); MIT soft-decline handling unconfirmed.                                                                                                                                                     | https://abs.org.sg/consumer-banking/consumers/payment-card-security , https://www.airwallex.com/docs/payments/optimize-your-integration/network-tokenization                     |
| COF rules                    | Visa Table 5-19: the agreement states the amount rule, currency, use and, for unscheduled COF, **the triggering event**; kept for the life of the agreement. Table 5-21: verify before storing; decline-notice duties (ask Airwallex how they apply). Table 7-2: some decline codes forbid re-attempts. | https://usa.visa.com/dam/VCOM/download/about-visa/visa-rules-public.pdf#page=467                                                                                                 |
| Webhooks, disputes           | Retries for about 3 days; `payment_dispute.*`, `fraud.merchant_notified`; pre-chargeback windows are short.                                                                                                                                                                                             | https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview , https://www.airwallex.com/docs/payments/payment-operations/disputes/dispute-flow                     |

**Phase 0 must prove in the sandbox:**

1. The zero-amount save-card flow.
2. Consent MIT with `auto_capture:false` → capture, and → cancel (exact request bodies).
3. Auth latency under our timeout.
4. `PENDING_REVIEW` and partial-approval behaviour.
5. Soft-decline (authentication required) on an MIT.
6. Exact `merchant_order_id` lookup.
7. Whether webhook redeliveries are re-signed.

**Ask the account manager:** our MCC's auth window, scheme coding for "charge when a seat is found" and for recurring plans, Visa decline-notice duties, surcharging in SG, refund time limit, MDR on refunds, and SAQ type.

---

## 4. Card on file

### 4.1 Model (reuse alcohol.zinc where proven)

- **Customer**: get-or-create (DB → Airwallex by `merchant_customer_id` = Logto `sub` → create), serialised per user (advisory lock). Table `PaymentCustomers`.
- **Saved card** = consent + payment method, purpose `booking` (unscheduled MIT). Keep alcohol's `Purpose` column (a scheduled purpose for plans is then just a new value).
- Webhooks `payment_consent.*` and `payment_method.updated` (Account Updater) update the row.

### 4.2 Save-card flow

1. argon `POST /api/v1/Card/setup` (identity from the session). zinc first passes server admission (§5.11 setup limits; one live setup per user, older ones invalidated), then creates a **zero-amount setup intent** (`request_id = merchant_order_id = sss_{cardId}`, `customer_id`, SGD) and returns its client secret.
2. argon's Card Element confirms with `payment_consent {next_triggered_by: merchant, merchant_trigger_reason: unscheduled}` and `FORCE_3DS`.
3. zinc trusts **only** the webhook plus a `GET` of the intent. From them it stores: consent id, payment method id, brand, last4, expiry, fingerprint (if given), and the **actual 3DS outcome**. The new card becomes `VerifiedInactive`.
4. **Activation swap** in one transaction: the new card becomes `Active`; the previous card becomes `Superseded`, and its provider disable is queued as an op. The unique index covers `Active` only.
5. The **card agreement text** (COF terms) is shown on this page and stored immutably per version (§5.3).

### 4.3 Deposits stay customer-less

Never add `customer_id` to wallet top-up intents. Setup and ticket intents are routed by prefix and never reach the deposit handler (§5.13).

---

## 5. Card-mode tickets: charge when the seat is found

Terms:

- **booking** = what the customer sees (one train trip, one or more passengers);
- **ticket** = one passenger on one train. That is the existing `Bookings` row, which tin, the recoverer and the terminator already work on. Everything in §5 is **per ticket**. §8 adds the booking (order) on top.

### 5.0 Safety primitives

**P0. Seat record (one owner per KTMB hold).**

- tin's buyer takes seats with a **reliable pop**: Redis `BLMOVE` from the `reserver` list to a per-buyer `processing` list, instead of the destructive `BRPop`. The item stays there until the seat is finished: bought, released with KTMB confirmation, or expired.
- On restart, the buyer first drains its `processing` list: it releases every seat in it with the latest tokens, or reconciles if Pay may have run.
- Card tickets also need zinc to know the seat. So before the first card offer, tin registers it with `POST Booking/Seat {slot, ktmbAccount, issuedAt, deadline}`, and zinc returns a `seatId`. The table is `KtmbSeats`:
  - zinc stores ownership and offers only;
  - the KTMB tokens stay encrypted in tin's processing item.
- **At most one open offer per seat.** A seat can be offered to another ticket only after the previous offer is **closed**: declined, stale, or **abandoned**. Abandoning (`POST attempt/{id}/abandon`) makes the old attempt permanently un-adoptable, so a late approval is voided.
- Seat states:

  | State                  | Meaning                                                           |
  | ---------------------- | ----------------------------------------------------------------- |
  | `Started`              | `BookStart` done                                                  |
  | `Offered(attemptId)`   | offered to one ticket                                             |
  | `Committed(attemptId)` | `PayStarted`                                                      |
  | `Bought`               | ticket purchased                                                  |
  | `Released`             | KTMB confirmed the release (`Status=true`)                        |
  | `ReleasePending`       | retried by tin until confirmed, or until the KTMB deadline passes |
  | `Expired`              | the KTMB deadline passed                                          |

- Both seat producers (reserver and prober) stamp `issuedAt` at the **start of the Reserve request** (conservative). They put it in a versioned `ReserveDto` (`v: 2`).

**P1. Purchase attempt (a fenced lease for the buyer).** Table `PurchaseAttempts`, one row per offer of one seat to one ticket.

- tin sends a caller-generated `claimId`, the `seatId` and the seat facts from `BookStart`. zinc creates the attempt with a lease and returns `attemptId`. A lost response is recovered by `claimId` (`GET Booking/attempt/by-claim/{claimId}`).
- **Pay permit.** After `SetPassenger`, tin calls `POST attempt/{id}/pay-started` with the **fresh** `SetPassenger` facts: final `PaymentAmount`, currency, KTMB e-wallet balance and the new expiry. zinc grants the permit atomically only if **all** of these hold:

  - the same attempt, claim and fence, and the seat is still `Offered` to it;
  - the lease is valid;
  - the seat deadline is at least `PayFinishBudget` (default 45 s) away;
  - the auth op is **capture-ready**: `REQUIRES_CAPTURE`, the full frozen amount, SGD, bound to this consent and intent;
  - the circuit breaker is closed;
  - the card is not disabled at Airwallex;
  - the KTMB amount and currency are within the expected cost band;
  - the e-wallet balance covers the fare.

  The response carries `permitUntil` (now + 30 s). Seat → `Committed`.

- **tin sends KTMB `Pay` only with a permit it received and only before `permitUntil`** (local check with a 5 s skew margin). **It never re-sends Pay.** If the `pay-started` response is lost, tin reads the attempt by `claimId`:
  - permit granted and still valid → proceed;
  - otherwise do not pay, and report `pay-not-sent`. That report comes from the only executor holding the claim, after the permit expired, so it counts as an authoritative no-ticket.
- Card removal, a breaker trip or a cancel request after the permit is granted does not stop the purchase. The customer is told "one purchase was already in progress".
- Every later call carries `attemptId`: `complete`, `no-ticket`, `pay-not-sent`, `recovering`, `revert`. Stale ids get `409 stale_attempt`.
- Every zinc endpoint that tin or helium can call (`Revert`, non-force revert, `Refund`, `Duplicate`, `ExpireRecovery`, `Cancel`, manual-intervention cancel) **refuses a card ticket that has an open attempt** unless that call carries the attempt and its outcome. The legacy helium reverter therefore can't touch card tickets.
- Card tickets only. Wallet keeps today's flow (D14).

**Attempt disposition** (the single source of truth for what happens to the auth and the seat):

| Where it stopped                                                                             | Evidence                              | Auth                                                | Seat                                                             | Ticket                                                                                                                                                                                                                                              |
| -------------------------------------------------------------------------------------------- | ------------------------------------- | --------------------------------------------------- | ---------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Before the auth op finished (timeout, unknown)                                               | op `Unknown`                          | **kept open** until the op is terminal, then voided | tin abandons the offer and may offer the seat to the next ticket | stays `Authorizing` (not pickable) until the op is closed                                                                                                                                                                                           |
| Declined / authentication required / partial / `PENDING_REVIEW`                              | provider status                       | voided if anything was authorised                   | next ticket or release                                           | per §5.5 matrix                                                                                                                                                                                                                                     |
| Approved, then a pre-Pay failure (seat lost, `SetPassenger` error, deadline, permit refused) | executor report                       | voided                                              | released (confirmed), or handed on if no passenger was set       | `Queued` (passport conflict → `Recovering`, then `Duplicate`/released; never adopts another attempt's ticket)                                                                                                                                       |
| Permit granted, `Pay` never sent (lost ack, permit expired)                                  | executor's `pay-not-sent`             | voided                                              | released (confirmed)                                             | `Queued`                                                                                                                                                                                                                                            |
| `Pay` refused by KTMB with `Status=false` (e.g. "wallet balance is insufficient")            | executor's `no-ticket {ktmbMessages}` | voided                                              | released (confirmed) with the latest tokens                      | `Queued` (not a strike)                                                                                                                                                                                                                             |
| `Pay` transport error / timeout / crash after the permit                                     | none                                  | **kept** (it is valid for days)                     | `Committed`; tin must not release                                | `Buying` → recoverer checks KTMB (§5.6). Found → `Complete`. Proven absent after the seat deadline + 30 min, by two recoverer scans of our KTMB account → `no-ticket` → void, `Queued`. Unresolved after 2 h → `RequireManualIntervention` + alert. |
| Ticket bought                                                                                | `complete` with proof                 | captured                                            | `Bought`                                                         | `Completed`                                                                                                                                                                                                                                         |

**P2. One collection claim per ticket.** Table `CollectionOps`, at most one open op per ticket. Kinds:

- `Capture(authId)`: the normal case;
- `PayNow(intentId)`: admin-requested, customer-initiated with 3DS;
- `AdminSettlement`.

Every claim checks, under the ticket row lock, that `Collected < Owed` **and that `CollectionOpen` is true** (it turns false when termination starts, §5.9). A different kind may start only after the previous op has an authoritative non-collected outcome; a timeout never counts as failure. A live Pay Now intent must be confirmed `CANCELLED` before switching or terminating. Extra money, if it ever happens, is refunded by an audited compensating op.

**P3. One refund balance per ticket.**

- The ticket keeps `Collected` per capture, `RefundReserved` and `Refunded`.
- Every refund reserves under a row lock against `collected − reserved − refunded`. That covers termination, admin partials, dispute relief, and dashboard refunds found by reconciliation.
- Card money refunds to its original capture.
- No manual dashboard refunds of ticket intents: restrict that permission.
- Admin relief credit to the wallet is booking-only and **not withdrawable on either rail**.

**P4. Operation journal (outbox with leases).** Every gateway call is first a `GatewayOps` row:

- a deterministic `request_id`, frozen parameters, a lease and a fence token;
- **one absolute deadline per op** (no retries inside the seat loop);
- the call happens outside any DB transaction; the outcome is committed only if the fence still matches;
- an expired claim is reconciled (`GET` by id or exact reference) before any resend;
- an inconclusive lookup → `Unknown`, re-driven by the worker;
- a stale worker may resend only with the same frozen params and `request_id` (Phase 0 confirms Airwallex's deduplication scope);
- late responses are kept in the op's evidence log.

**P5. Durable webhook inbox.**

1. Parse the **raw** body first (before any typed binding that could reject legacy shapes) and verify the signature.
2. Store the event in `WebhookInbox`, then return 200.
3. Process until done.
4. Apply per-object guards: allowed from-states, status rank, and amounts that only ever increase.
5. Account, intent, customer, consent, amount and currency must match our records; anything else is quarantined.

**P6. One "robot-pickable" rule.** One SQL predicate is used by robot demand, `Reserve` and the offer:

- a **wallet** ticket that is `Pending` (unchanged);
- or a **card** ticket that is `Pending`, charge state `Queued`, with **all** of:
  - card `Active` and valid through the travel month;
  - standing OK;
  - not in a decline cooldown;
  - card circuit breaker closed;
  - the robot's existing closing buffer: tin's `buffers.closing`, 120 min. (This is not the 3 h checkout rule: card fulfilment follows the same cutoff as wallet fulfilment.)

Robot demand is published as a **versioned snapshot with `generatedAt`**:

- It is refreshed on every booking or card event, at the moments time-based eligibility changes (cooldown ends, breaker closes, card expiry), and every 1 min.
- tin treats **card** demand older than 2 min as zero. **Wallet demand keeps today's path and freshness**, so missing card data never starves wallet tickets.
- The public counts endpoint and its field meanings are unchanged.
- `QueuePosition` shows two labelled numbers: "place in line" (as today, all tickets ahead) and, for card tickets, "ready to buy: yes/no (why)".

### 5.1 Why this model (owner decision)

| Option                                                                                                               | Verdict                                                                                                                                                                |
| -------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Hold at checkout, keep it alive for weeks                                                                            | Rejected (revision 1): a known-price hold lasts about 5–7 days; re-auth loops are policed and cost S$0.50 each                                                         |
| Just-in-time hold that could be reused for 24 h after a failed attempt (revision 2)                                  | Replaced: still a hold that outlives one seat                                                                                                                          |
| **Authorise only when a KTMB seat is reserved for this ticket; capture on the ticket; void on failure (revision 3)** | **Chosen by the owner.** The auth normally lives seconds to minutes, and nothing is held while the ticket waits. A decline costs a S$0.50 attempt and a seat handover. |

### 5.2 Ticket charge states (card)

| State            | Customer sees                                                         | Robot-pickable |
| ---------------- | --------------------------------------------------------------------- | -------------- |
| `Queued`         | **Card · not charged yet**                                            | yes (if P6)    |
| `Authorizing`    | Seat found · checking your card                                       | no             |
| `Authorized`     | Seat found · buying your ticket (booking `Buying`)                    | –              |
| `NeedsCard`      | **Paused · card needed** (declined, card removed/expired, or strikes) | no             |
| `Capturing`      | Ticket secured · finishing payment                                    | –              |
| `Paid`           | Paid S$X (card ••4242)                                                | –              |
| `Released`       | Not charged (cancelled, failed, departed)                             | –              |
| `PaymentProblem` | Ticket secured · payment issue (admin is handling it)                 | –              |
| `WrittenOff`     | (admin only)                                                          | –              |

Refunds are tracked by the refund balance (P3): `Paid` with `Refunded > 0`.

```mermaid
stateDiagram-v2
  [*] --> Queued: purchase(card)
  Queued --> Authorizing: tin offers a reserved seat (Buying)
  Authorizing --> Authorized: auth approved, adoption guard OK
  Authorizing --> NeedsCard: declined / authentication required (seat handed on)
  Authorizing --> Queued: temporary issuer failure (after cooldown), or unknown/stale auth closed
  Authorized --> Queued: pre-pay failure, pay-not-sent, or KTMB refused Pay (void auth, release seat)
  Authorized --> Capturing: ticket proven (Complete)
  Capturing --> Paid: capture succeeded
  Capturing --> PaymentProblem: capture authoritatively refused or auth gone (rare)
  PaymentProblem --> Paid: Pay Now (3DS) or admin settlement
  PaymentProblem --> WrittenOff: admin
  NeedsCard --> Queued: customer re-verifies card (3DS) or moves to new card
  Queued --> Released: Cancel / Refund at departure / Duplicate
  NeedsCard --> Released: Cancel / Refund at departure
```

**Invariants** (unit-tested over every transition):

- Booking `Pending` ⇒ `Queued | Authorizing | NeedsCard`.
- `Buying` ⇒ `Authorized` with a live attempt.
- `Recovering`, `RequireManualIntervention` ⇒ `Authorized` (auth kept for capture) `| Queued | NeedsCard`.
- `Completed` ⇒ `Capturing | Paid | PaymentProblem | WrittenOff`.
- `Cancelled | Refunded | Duplicate` ⇒ `Released`, with any open auth void op still running to completion.
- `Terminated` ⇒ `Paid` (customer terminate is allowed only from `Paid`; refund pending KTMB confirmation, reserved or settled) `| PaymentProblem | WrittenOff` (admin-only paths).
- **Every auth belongs to exactly one attempt and one seat offer.** A ticket in `Queued` or `NeedsCard` has no live auth, except one whose void op is still running after an unknown result (the ticket stays `Authorizing` until that op is terminal).
- A card ticket never has a `Payments` row and never changes wallet balances.

**Admin and recovery operations on card tickets:**

| Operation                     | Card behaviour                                                                                                                   |
| ----------------------------- | -------------------------------------------------------------------------------------------------------------------------------- |
| `CompleteNoCollect`           | refused; use `Complete` with ticket proof, or `AdminSettlement`                                                                  |
| `ManualIntervention`          | allowed; open auth ops keep running; a live auth tied to `PayStarted` is kept for capture                                        |
| `Revert(force)`               | needs the attempt id and a disposition from the P1 table (or admin `NoTicket` with recoverer proof); then void; back to `Queued` |
| `AttachTicket`                | same proven ticket identity only; never moves money                                                                              |
| `Duplicate`, `ExpireRecovery` | refused while an attempt is unknown; otherwise → `Released`                                                                      |

### 5.3 Checkout (card): join the queue unfunded

`POST /api/v1/Booking/{userId}/purchase` gains `paymentMethod` (`wallet` default, so old clients are unchanged), `priority`, and an `Idempotency-Key` header. The key is stored with a payload fingerprint and the response; a replay returns the first response.

Card checks at checkout:

- `CardNewBookingsEnabled` is on;
- the card is `Active` and **valid through the travel month**;
- standing and caps allow it, checked under the §5.11 atomic admission locks;
- `Total ≥ MinCardCharge` (S$1.00);
- the passport is not already in an active card ticket on that train (any account), or in a wallet ticket of the same owner on that train (§5.11).

What `Create` writes for a card ticket:

- **No wallet movement.**
- `BookingCardCharges`: components in **cents** (ticket, priority, add-ons, card fee), `Total`, `State=Queued`, `SavedCardId`, card generation.
- A `CardTicketOrdered` **memo** ledger row (zero wallet effect; keeps the `Booking.TransactionId` FK).
- An immutable **`PaymentAgreements`** row, **version 1 for this ticket**. Later changes (move to a new card, prioritize, switch to wallet) append a new version; the ticket points to its current version:
  - terms version and hash, card generation, consent, currency;
  - exact components and total, **frozen at checkout** (later price changes don't affect it);
  - trigger: "when our robot has reserved a seat for this ticket";
  - "charged only if the ticket is secured";
  - cancellation terms;
  - accepted-at time and IP.

### 5.4 The hook in tin: authorise when a seat is reserved, before paying KTMB

**Where:** `tin/lib/buyer/client.go` `buy()`, right after a reserved seat is taken from the queue and zinc names a **card** ticket for it. Both seat producers (reserver and epoch prober) feed this one place.

**Wallet path stays as today.** The buyer still asks zinc first (`GET reserve/{slot}`).

- If the head ticket is a **wallet** ticket, or there is no demand (404), the flow is exactly today's: `buying` → `Buy` (incl. `BookStart`) → `complete`, or release on 404.
- Only when the head ticket is a **card** ticket does the new path start, and only then is `BookStart` called before `buying`.

```mermaid
sequenceDiagram
  participant T as tin buyer
  participant K as KTMB
  participant Z as zinc
  participant A as Airwallex
  T->>T: BLMOVE seat to processing list (ReserveDto v2 with issuedAt)
  T->>Z: GET reserve/{slot}
  alt wallet ticket or 404
    T->>T: today's flow, unchanged
  else card ticket C
    T->>K: BookStart (once per seat, no passenger)
    K-->>T: expiry, fare, e-wallet balance (parsed and validated)
    T->>Z: POST Booking/Seat {slot, account, issuedAt, deadline} -> seatId
    loop card offers, within the per-seat card budget
      T->>Z: POST buying/C {claimId, seatId, facts}
      Z->>Z: txn1: pickable? seat Offered(attempt); auth op; Authorizing
      Z->>A: create + confirm MIT, auto_capture=false (one absolute deadline)
      alt capture-ready, full amount
        Z->>Z: txn2: adoption guard; Authorized; Pending->Buying
        Z-->>T: 200 {attemptId}
        Note over T: break loop
      else declined / not eligible
        Z-->>T: 402 (seat offer closed)
        T->>Z: GET reserve/{slot}?exclude=C (next ticket)
      else unknown / timeout
        T->>Z: POST attempt/abandon (by claimId)
        T->>Z: GET reserve/{slot}?exclude=C
      end
    end
    alt next ticket is wallet
      T->>T: wallet handoff: zinc buying as today, reuse the started seat (skip BookStart)
    else nothing pickable or card budget spent
      T->>Z: GET reserve/{slot}?walletOnly=true&exclude=...
      T->>K: Cancel reservation if still nothing (confirmed release)
    end
    T->>K: SetPassenger (fresh amount, currency, balance, expiry)
    T->>Z: POST attempt/{id}/pay-started {fresh facts} -> permitUntil
    T->>K: Pay (only with a valid permit, never re-sent), then Complete
    T->>Z: POST complete/C {attemptId, ticket ids, evidence}
    Note over Z: commit, return 200, then dispatch capture immediately (async)
    T->>T: hand Print + attach to a side worker, take next seat
  end
```

**Rules**

- **The only wallet change** is the **handoff** case: a card offer failed, and the next pickable ticket is a wallet ticket. That wallet ticket gets the seat that is already started: zinc `buying` exactly as today, then `SetPassenger`/`Pay`/`Complete` with the latest tokens, skipping the second `BookStart`. Wallet money behaviour does not change. Tests cover this handoff, plus 404, stale candidate, mixed priority, KTMB wallet low, short deadline, and flags off.
- **Deadline facts are validated.** `bookingExpiryDateTime` and `bookingExpiryTimeSpan` have **unknown semantics**: time zone, unit, which call starts the clock, and whether `BookStart` extends the hold. Until fixtures or KTMB confirm them (D17):
  - tin takes the **earliest** of: `issuedAt + SeatAssumedTtl` (default **4 min**, conservative); the parsed `bookingExpiryDateTime` (if it parses, in MYT); and `BookStart` time + `bookingExpiryTimeSpan`;
  - missing, malformed or contradictory facts → **no card offer** for this seat (wallet-only lookup, else release);
  - after `SetPassenger`, tin recomputes the deadline from the fresh fields before `pay-started`.
- **Every KTMB call and sleep is bounded by the absolute deadline.** Per-call timeout = min(60 s, time left − margin). The 3 s sleeps are skipped when time is short; they exist to pace KTMB, so skipping one near the deadline is acceptable.
- **Card budget per seat**: at most **3** card offers and at most **20 s** total auth time per seat. A card offer also needs time left ≥ `AuthDeadline` (8 s) + `PayFinishBudget` (45 s) + margin (20 s) ≈ **75 s**. Otherwise wallet-only, else release.
- **Card-only KTMB e-wallet pre-check:** if the `BookStart` balance is below the fare, no card offer is made. Wallet-only lookup is tried (today's wallet behaviour), and the wallet-low flag is raised as today.
- **Adoption guard (txn2)**, under the ticket and seat locks:

  - the exact attempt is still open, and the seat is still `Offered` to it;
  - the ticket is still `Pending`;
  - the same agreement version, card generation and consent;
  - the card is `Active` and valid through travel;
  - the same `Total`;
  - standing OK;
  - breaker closed;
  - deadline OK;
  - the auth is **capture-ready** (`REQUIRES_CAPTURE`, full amount, SGD, bound intent and consent). `PENDING_REVIEW` and partial approvals are **not** capture-ready: they are voided, and the offer closes.

  Anything else → void, `409 stale_attempt`.

- **The single consumer must not be blocked.**
  - zinc `complete` commits and returns 200 straight away, then dispatches the capture right after commit (in-process, plus the outbox as backup). The target is **dispatch within 2 s** of ticket proof.
  - tin hands `PrintTicket` + attach to a side worker before taking the next seat.
  - **Before launch: a load-test gate** with prober-shaped bursts, slow Airwallex responses (p99 tails, timeouts) and mixed wallet/card queues. It must show **no drop in wallet fulfilment and no seat expiries caused by card offers**. Card concurrency (more than one consumer) waits until seat ownership is proven.
- tin metrics per seat: queue age at pop, deadline facts, auth latency end to end, offers per seat, seats released, release confirmations. Airwallex publishes no latency figure, so Phase 0 measures one in the sandbox (protocol and baseline only). D16 asks Airwallex for a production latency estimate before launch settings are fixed.

**Latency budget per card seat** (settings; † = to be measured):

| Step                                                           | Budget                                                    |
| -------------------------------------------------------------- | --------------------------------------------------------- |
| Seat reserved → popped                                         | queue age; card offers only if the deadline gate passes   |
| `BookStart`                                                    | ≤ min(60 s, time left − margin)                           |
| zinc `buying` with auth (create + confirm + both transactions) | **`AuthDeadline` = 8 s** end to end †                     |
| Handover                                                       | ≤ 3 card offers, ≤ 20 s total auth per seat               |
| `SetPassenger` → `pay-started` → `Pay` → `Complete`            | **`PayFinishBudget` = 45 s**, every call deadline-bounded |
| zinc `complete`                                                | returns at once; capture dispatched after commit          |
| Margin                                                         | 20 s                                                      |

### 5.5 Declined card: hand the seat on, notify the customer

The decision is made per Airwallex outcome and `merchant_advice_code` (one strike at most per attempt):

| Outcome                                                        | Strike?           | Ticket                                                                | Customer must                                                                       |
| -------------------------------------------------------------- | ----------------- | --------------------------------------------------------------------- | ----------------------------------------------------------------------------------- |
| Hard decline (do not honour, insufficient funds, card blocked) | yes               | `NeedsCard`                                                           | re-verify the card with 3DS, or use another card                                    |
| "Do not retry" advice                                          | yes               | `NeedsCard`; this card is never retried off-session for this ticket   | use another card, or re-verify (Airwallex to confirm a fresh CIT clears the advice) |
| Authentication required (soft decline)                         | no                | `NeedsCard`                                                           | complete 3DS re-verification                                                        |
| Card invalid / expired / closed                                | no                | `NeedsCard`; card marked invalid                                      | add a new card                                                                      |
| Issuer temporarily unavailable / system error                  | no                | `Queued` after a 30 min cooldown (max 2 per ticket, then `NeedsCard`) | nothing                                                                             |
| Fraud / risk-declined by Airwallex                             | yes + risk reason | `NeedsCard`; admin review before resuming                             | contact support                                                                     |
| Our timeout / unknown                                          | no                | per the disposition table                                             | nothing                                                                             |

- The seat goes to the next pickable ticket (§5.4). If none is pickable, the seat is released with KTMB confirmation.
- The paused ticket **keeps its place** (`CreatedAt` unchanged) but is not pickable.
- **Message** (email + site): "We found a seat for your 07:30 JB → Woodlands train, but your card ••4242 was declined, so we couldn't hold the seat for you. Your ticket request is paused. Update or re-confirm your card to get back in line." The message never claims the seat went to someone else.
- **Resuming** clears that ticket's `NeedsCard` after a successful 3DS re-verification (zero-amount, customer-initiated) of the same or a new card. If the user is strike-paused (§5.11), it also requires the 24 h cooldown to have passed. We never retry an MIT on a declined card without the customer.

### 5.6 Complete: proven ticket, then capture immediately

**Correlation without a stable KTMB reservation id.** KTMB's tokens (`userData`/`bookingData`) rotate at every step, so they are **not** used as proof. We record them only as evidence. Proof rests on this key:

- **(our KTMB account, slot, passenger passport)**;
- KTMB itself rejects a second ticket for the same passport on the same train (tin's existing `ConflictError` on "Duplicated passport");
- zinc allows **at most one card attempt in `PayStarted` per (account, slot, passport)** (unique partial index), and at most one active card ticket per passport per slot (§5.11).

So a paid KTMB ticket for that key can belong to only one card attempt.

`Complete` for a card ticket requires:

- the `attemptId`, ticket ids, paid amount and currency, passport, KTMB account and slot. All of them must match the attempt's `pay-started` record. The amount must lie within the agreed cost band.
- On the **recoverer path**, the recoverer also re-reads the ticket from our KTMB account and reports it as paid and active. zinc additionally checks that no other booking already claims that KTMB booking or ticket number (unique index).
- If any check fails, or two candidates exist (e.g. a wallet ticket for the same passport was also bought), the ticket goes to **manual review**. It is never auto-adopted, and the auth stays open while the admin decides.

Rules:

- A repeat `Complete` for the same attempt and ticket returns the original 200.
- tin calls `complete` right after KTMB `Complete`; the PDF is attached later.
- The transaction:

  - marks the booking `Completed`;
  - sets `State=Capturing` and the seat to `Bought`;
  - opens a P2 `Capture` op;
  - writes the receivable memo.

  It commits and returns 200; then the capture is dispatched at once. Alert if any `Capturing` is older than 2 min.

**Ticket delivery** (D2):

- The PDF and numbers are shown to the customer when the capture succeeds (normally seconds), unless termination has started.
- If capture is delayed by an outage, the ticket stays hidden, and the customer sees "Ticket secured · finishing payment".
- An admin may release it early. Before release, the admin checks fresh provider status (`REQUIRES_CAPTURE`, auth not expired). The release is audited and counted against the merchant cap.
- tin and admin routes always see the identifiers.

### 5.7 When capture doesn't go through (rare)

Authorising before paying KTMB **reduces** collection risk a lot; it does not remove it. Remaining cases:

1. **Capture outcome unknown or transient** → the same op is re-driven until terminal. The auth stays valid for days, and the issuer may hold it a little longer.
2. **Parked recovery outlived the auth, or capture was authoritatively refused** → `PaymentProblem`, admin queue. The admin can send a **Pay Now** request (customer-initiated, 3DS, one live intent), settle by hand, or write off. There is no automatic new MIT and no wallet fallback.
3. **Chargebacks** still happen after capture (§10).
4. **Voids**: issuers can take days to drop a voided hold from the customer's statement. The checkout copy says so.

### 5.8 Races between cancel, charge and the robot

| Race                                               | Outcome                                                                                                                                           |
| -------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------- |
| Customer cancels while `Queued` / `NeedsCard`      | cancelled; nothing to void                                                                                                                        |
| Customer cancels while `Authorizing`               | cancel wins (ticket still `Pending`); txn2 fails → void; tin gets `409 stale_attempt` → next ticket                                               |
| Customer cancels after `Authorized` (`Buying`)     | refused: "we're buying your ticket now" (cancel stays Pending-only). The manual-intervention cancel path is refused while an attempt is open.     |
| Card removed / replaced during `Authorizing`       | adoption guard fails → void                                                                                                                       |
| Card removed after the permit                      | purchase continues; customer told                                                                                                                 |
| Priority added during an attempt                   | refused (prioritize only while `Queued` with no open attempt)                                                                                     |
| helium departure refund / reverter vs open attempt | zinc refuses card tickets with an open attempt (P1); the disposition table resolves it first                                                      |
| Two buyers offer seats to one ticket               | `claimId` + guarded `Pending → Buying`; the loser's auth is voided                                                                                |
| One seat offered twice                             | at most one open offer per seat (P0); a new offer only after abandon/close                                                                        |
| Void vs `Complete`                                 | auths are voided only per the disposition table; a `Committed` seat's auth is never voided without `no-ticket`, `pay-not-sent` or recoverer proof |
| Terminate vs capture                               | §5.9: collection admission closes first; refund only after KTMB confirms and money is collected                                                   |
| Webhook before the API reply                       | inbox applies the same guards; order doesn't matter                                                                                               |

### 5.9 Fees, priority and termination in card mode

| Item                                 | Wallet (unchanged)                           | Card                                                                                                                                                                                                                |
| ------------------------------------ | -------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Ticket price                         | reserved from wallet at checkout             | frozen per ticket in its agreement version; charged when the seat is found                                                                                                                                          |
| Priority fee at checkout             | taken from wallet; returned if not fulfilled | part of the card total; charged only with the ticket                                                                                                                                                                |
| Prioritize later                     | from wallet                                  | only while `Queued` with no open attempt; creates a **new agreement version** (customer confirms the new total)                                                                                                     |
| Deposit fee                          | on top-up                                    | n/a                                                                                                                                                                                                                 |
| Card fee (new `FeeType.CardBooking`) | n/a                                          | default **S$0** (D5)                                                                                                                                                                                                |
| Termination fee                      | kept from the wallet refund                  | kept from the card refund                                                                                                                                                                                           |
| Discounts / cost policies            | in the price                                 | in the frozen price                                                                                                                                                                                                 |
| Our gateway cost                     | per top-up                                   | per captured ticket ≈ S$1.00 domestic / S$1.04 international on S$15, plus S$0.50 per attempted auth if billed as attempted (Phase 0 / Airwallex confirm how setup, declined, voided and captured flows are billed) |

**Priority places in a slot**:

- **Every** priority writer (wallet prioritize, card checkout, card prioritize, multi-passenger, plans) takes the same per-slot advisory lock. Each one counts existing priority tickets plus **all incoming lines** against the cap.
  - For wallet this is a race fix only. Who may boost, the fee and the refund stay the same.
- A card ticket paused in `NeedsCard` keeps its priority place for **24 h**. After that its priority flag is dropped: no fee was charged, so nothing is refunded, and the customer is told. On resume it can re-prioritize if a place is free.
- Priority ordering stays as today: boost time, then created time, then Id.

**Termination (after ticket), card ticket**, supplier first, collection closed first:

1. Customer `Terminate` is allowed only when the ticket is **`Paid`**.
   - `Capturing` → `409 payment_finishing` ("try again in a minute").
   - `PaymentProblem` → admin only.
2. In one transaction:
   - booking → `Terminated`;
   - `CollectionOpen=false` (no new Pay Now or settlement can start);
   - delivery blocked for unreleased tickets;
   - a `SupplierCancellations` op with the frozen refundable amount.
3. **One leased supplier-cancel op** per ticket. tin's terminator:

   1. reads the KTMB booking first;
   2. cancels it;
   3. reports `confirmed` with the amount, or `rejected` with the reason.

   An ambiguous reply is reconciled by reading KTMB **before** any retry. Evidence of an earlier refund is kept. After 3 unresolved tries, an admin takes over.

4. **`confirmed`** → refund **reserved and sent** against the captured money. The refund = ticket − termination fee; priority, card fee and add-ons are not refunded; Flexi sets the fee to 0.
5. **`rejected`** → the termination is reverted in one audited transaction: status back, `CollectionOpen=true`, delivery restored. Or the admin books merchant-funded relief.

### 5.10 Card removed, replaced, expired or disabled while tickets wait

- **Payment method is per ticket.** The order's method is only the initial choice.
- **Agreements are versioned per ticket.** Moving a ticket to another card or to wallet creates a new version.

| Event                                 | What happens                                                                                                                                                                                                                                                                                                               |
| ------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Customer removes the card             | The confirmation lists the affected tickets. `Queued`/`NeedsCard` tickets → `NeedsCard` (keep their place). Tickets with an open attempt finish that attempt. The **provider disable op waits** until no open attempt or capture uses that card.                                                                           |
| Customer saves a new card             | Old tickets stay bound to the old card → `NeedsCard` (if the old card is now superseded). "Move to new card" works per ticket or for all eligible ones (`Queued`/`NeedsCard`, no open attempt). It re-checks caps and validity, shows the amounts, and writes a new agreement version per ticket with the new consent.     |
| Switch a ticket to wallet             | Allowed only from `Queued`/`NeedsCard` with no open attempt. In one transaction: reserve the frozen amount from `Usable` (as a wallet purchase), close the card agreement, and set the ticket's method to wallet. Priority: the wallet fee is charged at that moment only if the ticket keeps priority. Idempotent by key. |
| Card expires before the travel date   | At checkout the card must be valid through the travel month. Account Updater changes (`payment_method.updated`) apply only forward (newer expiry wins). Eligibility is re-evaluated at offer, permit and in the demand snapshot. Reminders go out 14 and 3 days before expiry; at expiry → `NeedsCard`.                    |
| Consent disabled by issuer/Airwallex  | → `NeedsCard` + email                                                                                                                                                                                                                                                                                                      |
| Ticket still `NeedsCard` at departure | normal departure path → `Released` (nothing was charged)                                                                                                                                                                                                                                                                   |

### 5.11 Unfunded queue: abuse and risk controls

Card tickets cost nothing to place, so they must not distort demand or waste seats. Robot demand drives how many KTMB seats the reserver and prober grab (`docs/EPOCH-PROBER.md` "hold budget"). Every doomed card ticket can cost a seat hold and S$0.50.

**Atomic admission.** Every path that adds card tickets takes advisory locks on the user, the card fingerprint (or card id if none) and each slot involved, in a fixed sorted order. The paths are:

- single, multi-passenger and bulk checkout;
- plan materialisation;
- move-to-new-card;
- resume.

Under those locks, it counts existing active card tickets **plus all incoming lines** against every cap. Then it creates the lines in the same transaction.

| Control                                                   | Default (setting)                                                                                                                                                                                                                                                                                                                                            |
| --------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Card mode needs                                           | verified email; an `Active` card saved with an authenticated 3DS outcome; card valid through the travel month                                                                                                                                                                                                                                                |
| Active card tickets per user                              | trust tier: **new** (no paid card ticket) 2 · **standard** 6 · **trusted** (≥ 5 paid card tickets, no strikes in 90 days) 12                                                                                                                                                                                                                                 |
| Active card tickets per card fingerprint, across accounts | same as the owner's tier. A missing fingerprint counts per card id, with new-tier limits until a card ticket is paid.                                                                                                                                                                                                                                        |
| Card tickets per user per train                           | 4                                                                                                                                                                                                                                                                                                                                                            |
| New card tickets per user per day                         | 10                                                                                                                                                                                                                                                                                                                                                           |
| **Same passport, same train**                             | DB-unique: one active **card** ticket per (canonical passport, slot), across all accounts. A same-owner wallet ticket for that passport and slot also blocks a new card ticket. The reply is privacy-preserving ("this passenger already has a ticket request for this train"), with a support path for a traveller whose passport was used by someone else. |
| **Decline strikes**                                       | per the §5.5 matrix, one per attempt at most. **2 in 30 days** → all the user's card tickets `NeedsCard`; resume needs 3DS re-verification + 24 h cooldown. **3 in 90 days** → card mode off 30 days (admin can lift). Strikes against a fingerprint shared by several accounts pause card use on all of them.                                               |
| Demand counts only pickable tickets                       | P6                                                                                                                                                                                                                                                                                                                                                           |
| Cancel churn                                              | > 10 card-ticket cancellations in 7 days → caps halved for 30 days                                                                                                                                                                                                                                                                                           |
| Cap lowered by admin                                      | existing tickets are grandfathered (stay pickable); new admissions are blocked until under the cap; affected users are notified                                                                                                                                                                                                                              |
| Card setup                                                | server admission **before** issuing a setup session: 3 per user per day, one live setup per user (older ones invalidated), 5 failures → 24 h lock, per-IP/device limits, server-verified Turnstile, merchant-wide setup budget per hour; activation only on provider `VERIFIED` + an authenticated or frictionless 3DS result                                |

**Merchant-wide limits** (circuit breaker; existing captures, voids and refunds keep running):

| Limit                                                                           | Default                                      |
| ------------------------------------------------------------------------------- | -------------------------------------------- |
| Card auth attempts per hour                                                     | 300                                          |
| Decline rate (rolling 1 h)                                                      | > 30% → pause new card offers 15 min         |
| Seats released because card offers failed                                       | > 20% per hour → pause                       |
| Authorised-but-not-captured value                                               | S$1,500                                      |
| **Supplier spend at risk** (KTMB fares of `Committed` seats with unknown `Pay`) | S$500                                        |
| Delivered-but-unpaid value (admin early release + `PaymentProblem`)             | S$300                                        |
| Per user: authorised-not-captured value                                         | S$150 (counted from txn1 until capture/void) |

Each value is reserved at the moment it starts (offer or permit) and released when it is authoritatively closed. A booked loss stays on the loss report.

**Monitoring**: decline rate by slot/user/BIN country; seats wasted; auth latency p50/p95/p99; offers per seat; strike counts; release confirmations.

### 5.12 Refund lifecycle (card)

- States: `Requested` → `Accepted` → `Settled` (ARN stored), or `Failed` / `Returned`.
- Customer copy: "Refund sent to your card ••4242 on <date>. Banks usually show it within 5–10 business days." "Authorisation released" (void) and "refund sent" are worded differently.
- Failed or returned → admin: retry the same op, or credit the wallet (booking-only, not withdrawable).

### 5.13 Ids, idempotency, webhooks, workers

**Deterministic ids** (the prefix is the router key; every intent also sets `merchant_order_id` to its `request_id`):

| Object                           | id                                         |
| -------------------------------- | ------------------------------------------ |
| setup intent                     | `sss_{cardId}`                             |
| seat-time auth intent            | `ssa_{opId}`                               |
| confirm / capture / void         | `ssf_{opId}` / `ssk_{opId}` / `ssv_{opId}` |
| Pay Now intent (admin-requested) | `sso_{opId}`                               |
| ticket refund                    | `ssr_{opId}`                               |
| consent disable                  | `ssd_{opId}`                               |

Metadata: `{kind, ticket_id, order_id, attempt_id, op_id, user_id, card_generation}`.

**Idempotency map:**

| Action                   | Key                                                                         |
| ------------------------ | --------------------------------------------------------------------------- |
| checkout / bulk checkout | `Idempotency-Key` + payload fingerprint (replay returns the first response) |
| seat offer               | `claimId` (tin) → one attempt                                               |
| gateway calls            | `request_id` per op (P4)                                                    |
| `pay-started`            | one permit per attempt, expiring; Pay never re-sent                         |
| `complete`               | attempt + KTMB ticket identity (unique)                                     |
| webhooks                 | inbox by event id (P5)                                                      |
| refunds                  | one op per (ticket, reason), reused until terminal                          |
| plan occurrences         | unique (plan, date) + operation key                                         |

**Router**:

- `payment_intent.*` with `ssa_/sso_/sss_` → card handlers;
- a **bare Guid** → the existing deposit handler, unchanged;
- `refund.*` with `ssr_` → ticket refunds; `{guid}-{n}-{n}` → existing withdrawals;
- `transfer.*` → existing (including legacy bare-Guid ids);
- `payment_consent.*` / `payment_method.*` → card on file;
- `payment_dispute.*` / `fraud.merchant_notified` → disputes;
- unknown → stored, logged, 200.

`MerchantOrderId` becomes `string`.

**Workers** (zinc `BackgroundService`s, all idempotent):

| Job                         | Every    | Does                                                                                                                                                                                                                                                                                                                                                  |
| --------------------------- | -------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Op runner                   | 10 s     | claims due `GatewayOps`; reconciles expired leases before re-sending                                                                                                                                                                                                                                                                                  |
| Inbox processor             | 5 s      | processes `WebhookInbox`                                                                                                                                                                                                                                                                                                                              |
| Attempt sweep               | 30 s     | applies the P1 disposition table: expired lease before the permit → abandon + void, ticket `Queued`; permit expired with no Pay report → ask tin by claim, else treat as `pay-not-sent`; `Committed` seat with unknown Pay → recoverer scans; unresolved after 2 h → `RequireManualIntervention` + alert; late approvals of abandoned attempts → void |
| Collection sweep            | 1 min    | `Capturing` > 2 min → alert, re-drive; admin early-release queue (§5.6)                                                                                                                                                                                                                                                                               |
| Supplier cancellation sweep | 15 min   | §5.9                                                                                                                                                                                                                                                                                                                                                  |
| Card lifecycle              | daily    | expiry reminders, `NeedsCard` on expiry                                                                                                                                                                                                                                                                                                               |
| Provider journal            | 10 min   | pages intents and refunds by `created_at` (checkpoint + 1 h overlap). Unmatched objects are **quarantined**, never auto-voided; only an `ssa_` intent with `kind=seat_auth`, a known ticket and a locked "not adopted, not captured" check may be voided automatically. Dashboard refunds reserve against P3.                                         |
| Gateway fee sync            | existing | discovery from `GatewayOps`/refund ops; dedupe by financial-transaction id                                                                                                                                                                                                                                                                            |
| CDC refresh                 | 5 min    | republishes robot demand (P6)                                                                                                                                                                                                                                                                                                                         |

Alarms: op `Unknown` > 30 min; any unknown attempt; `Capturing` > 2 min; any `PaymentProblem`; supplier cancellation pending within 6 h of departure; circuit-breaker trips.

### 5.14 Data model (all additive)

| Table                   | Main columns                                                                                                                                                                                                                                                                                              | Notes                                                                                                                     |
| ----------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| `PaymentCustomers`      | `UserId` (unique), `AirwallexCustomerId` (unique)                                                                                                                                                                                                                                                         |                                                                                                                           |
| `SavedCards`            | `Id`, `UserId`, `Purpose`, `Generation`, `ConsentId` (unique), `PaymentMethodId`, `Status` (`Pending`, `VerifiedInactive`, `Active`, `Superseded`, `Disabled`, `Failed`), `Brand`, `Last4`, `ExpMonth`, `ExpYear`, `Fingerprint`, `IssuerCountry`, `ThreeDsOutcome`, timestamps                           | one `Active` per (`UserId`, `Purpose`)                                                                                    |
| `Orders`                | `Id`, `UserId`, `Kind` (`Single`, `MultiPassenger`, `Bulk`, `Plan`), `InitialPaymentMethod`, `LineCount`, `QuotedTotal`, `QuoteId`, `IdempotencyKey`, `CreatedAt`                                                                                                                                         | the customer's "booking" (§8); the method per ticket lives on the ticket                                                  |
| `OrderOperations`       | `Id`, `OrderId`, `Kind` (`CancelRemaining`), `OperationKey` (unique), `TargetLineIds` (snapshot), `Results` (per line), `CreatedAt`                                                                                                                                                                       | replay returns the stored result (§8.3)                                                                                   |
| `Bookings` (+cols)      | `PaymentMethod` **default 0 = Wallet** (authoritative per ticket), `OrderId` (nullable for old rows), `CurrentAgreementId`, `KtmbBookingNo`/`KtmbTicketNo` (unique pair, nullable), `CanonicalPassport`                                                                                                   | each row = one ticket; unique partial index on (`CanonicalPassport`, `Date`, `Time`, `Direction`) for active card tickets |
| `BookingCardCharges`    | `BookingId` (PK/FK), `SavedCardId`, `CardGeneration`, components in cents, `Total`, `State`, `Collected`, `RefundReserved`, `Refunded`, `xmin`                                                                                                                                                            | 1:1 with card tickets                                                                                                     |
| `PaymentAgreements`     | `Id`, `BookingId`/`PlanId`, `Version`, `PreviousId`, `TermsVersion`, `TermsHash`, `CardGeneration`, `ConsentId`, components, `Total`, `Trigger`, `AcceptedAt`, `AcceptedIp`                                                                                                                               | immutable, versioned per ticket                                                                                           |
| `KtmbSeats`             | `Id`, `Slot`, `KtmbAccount`, `IssuedAt`, `Deadline`, `State` (`Started`, `Offered`, `Committed`, `Bought`, `Released`, `ReleasePending`, `Expired`), `OfferedAttemptId`, `FenceToken`                                                                                                                     | P0; KTMB tokens never stored in zinc                                                                                      |
| `PurchaseAttempts`      | `Id`, `BookingId`, `SeatId`, `ClaimId` (unique), `Status`, `LeaseUntil`, `AuthOpId`, `PermitUntil`, `PayStartedAt`, `KtmbAccount`, `KtmbAmount`, `KtmbCurrency`, `CanonicalPassport`, `Disposition`, `Evidence`                                                                                           | P1; unique partial index: one `PayStarted` per (`KtmbAccount`, slot, `CanonicalPassport`)                                 |
| `GatewayOps`            | `Id`, `Kind`, `BookingId`, `AttemptId`, `IntentId`, `RefundId`, `RequestId` (unique), `Params` (frozen), `Status`, `ProviderStatus`, `ClaimedBy`, `LeaseUntil`, `FenceToken`, `Attempts`, `NextAt`, `LastError`, `EvidenceLog`                                                                            | P4                                                                                                                        |
| `CollectionOps`         | `Id`, `BookingId`, `Kind`, `GatewayOpId`, `Amount`, `Status`                                                                                                                                                                                                                                              | one open per ticket (P2)                                                                                                  |
| `CardRefunds`           | `Id`, `BookingId`, `GatewayOpId`, `CaptureOpId`, `Amount`, `Reason`, `Status`, `Arn`, timestamps                                                                                                                                                                                                          | P3                                                                                                                        |
| `SupplierCancellations` | `Id`, `BookingId`, `Status`, `RefundableAmount`, `KtmbRefundAmount`, `Currency`, `Reason`, `Tries`                                                                                                                                                                                                        | §5.9                                                                                                                      |
| `CardStrikes`           | `Id`, `UserId`, `Fingerprint`, `BookingId`, `AttemptId` (unique), `OutcomeClass`, `DeclineCode`, `AdviceCode`, `At`                                                                                                                                                                                       | one strike per attempt at most (§5.5)                                                                                     |
| `ExposureReservations`  | `Id`, `Kind` (auth, supplier-at-risk, delivered-unpaid), `UserId`, `BookingId`, `Amount`, `OpenedAt`, `ClosedAt`                                                                                                                                                                                          | merchant and user limits (§5.11)                                                                                          |
| `PaymentRiskReasons`    | `Id`, `UserId`, `Kind` (strikes, dispute, fraud, payment problem, cancel churn, admin), `Ref`, `OpenedAt`, `ClosedAt`, `By`                                                                                                                                                                               | standing is derived from open reasons                                                                                     |
| `WebhookInbox`          | `EventId` (PK), `Name`, `ObjectId`, `Body`, `Status`, `Tries`, `ReceivedAt`, `ProcessedAt`, `QuarantineReason`                                                                                                                                                                                            | P5                                                                                                                        |
| `PaymentDisputes`       | `Id`, `AirwallexDisputeId` (unique), `IntentId`, `BookingId?`, `PaymentId?`, `UserId`, `Amount`, `ReasonCode`, `Stage`, `Status`, `DueAt`, `FeeAmount`, `Outcome`                                                                                                                                         | tickets and deposits kept apart                                                                                           |
| `PurchaseRequests`      | `UserId`, `IdempotencyKey`, `Fingerprint`, `Response`                                                                                                                                                                                                                                                     | unique (`UserId`, `IdempotencyKey`)                                                                                       |
| `CardPaymentSettings`   | insert-only latest: `CardEnrollmentEnabled`, `CardNewBookingsEnabled`, `AuthDeadline`, `PayFinishBudget`, `SeatMargin`, `SeatAssumedTtl`, `AttemptLease`, `PermitTtl`, `MaxCardOffersPerSeat`, `MaxCardAuthSecondsPerSeat`, tier caps, strike rules, breaker thresholds, merchant limits, `MinCardCharge` | defaults in code                                                                                                          |

**New `TransactionType` values** (appended): 16 `CardTicketOrdered` (memo), 17 `CardTicketReleased` (memo), 18 `CardCaptured`, 19 `CardRefunded`, 20 `CardWriteOff` (memo). None of them change wallet balances.

Migrations: one owner (stream S, §11); `Down()` only on an empty card dataset.

### 5.15 Ledger and analytics

- **Card revenue = money captured − card refunds**, at the gateway's effective time. Receivable = owed − collected − reduced − written off (from balance movements, not booking status).
- Every analysis query that uses "`BookingRequest.Amount` of completed bookings" moves to one shared `booking_revenue` view that handles both modes.
- Card priority fees are components of the ticket total, recognised on capture. Wallet rules unchanged.
- New metrics: card conversion (queued → paid), decline rate, seats wasted by declines, S$0.50 attempt costs.

### 5.16 API

Customer endpoints take identity **from the session**. Every lookup and mutation is owner-scoped in the same transaction, and every related id is ownership-checked.

Customer:

- `POST /api/v1/Card/setup`, `GET /api/v1/Card`, `DELETE /api/v1/Card` (affected tickets → `NeedsCard`)
- `POST /api/v1/Card/move-tickets {bookingIds|all}`
- `POST /api/v1/Booking/{id}/card/reverify` → setup-style intent with 3DS; on success the ticket returns to `Queued`
- `POST /api/v1/Booking/{id}/switch-to-wallet` (only `Queued`/`NeedsCard`; reserves from wallet)
- purchase: + `paymentMethod`, `priority`, `Idempotency-Key`; bulk/multi-passenger: §8
- responses gain `payment {method, state, total, components, collected, refunds[], card {brand,last4}}`

tin (`AdminOrTin`):

- `POST Booking/Seat {slot, ktmbAccount, issuedAt, deadline}` → `{seatId}`; `POST Booking/Seat/{id}/released|expired`
- `POST Booking/buying/{id} {claimId, seatId, deadline, ktmbFare, ktmbWalletBalance}` → `200 {attemptId}` | `402 payment_declined` | `409 payment_unresolved|stale_attempt|not_pickable` | `404` (wallet tickets: the same call as today; the extra fields are optional)
- `GET Booking/attempt/by-claim/{claimId}`, `POST Booking/attempt/{id}/abandon`, `POST Booking/attempt/{id}/pay-started {fresh SetPassenger facts}` → `{permitUntil}`, `POST Booking/attempt/{id}/pay-not-sent`, `POST Booking/attempt/{id}/no-ticket {ktmbMessages | recoverer proof}`
- `complete`, `revert`, `recovering`: + `attemptId` (required for card tickets)
- `POST Booking/{id}/ktmb-refund` + attempt; new `POST Booking/{id}/ktmb-refund-rejected`
- `GET Booking/reserve/{slot}?exclude=&walletOnly=`; `GET Booking/robot-counts` (versioned snapshot with `generatedAt`; old `counts` unchanged)

Admin: card charges list and timeline; retry op; void; refund; settle; write off; release ticket; Pay Now request; risk reasons and strikes (open/close); disputes (redacted evidence export); settings; reconciliation report.

### 5.17 Site UX (argon)

- **Account → Payment methods**: save card (Card Element, 3DS), brand/last4/expiry, replace, remove (lists affected tickets). Shows the card agreement text.
- **Checkout**: method picker.
  - _Wallet_: balance and balance-after (unchanged).
  - _Card ••4242_: "**Nothing is charged now.** When our robot finds a seat for your ticket, we charge your card just before buying it. If we don't get your ticket, nothing is charged; if a charge was started, it is cancelled (your bank may show it as pending for a few days). If your card is declined, we can't hold the seat for you, and your ticket request pauses until you update your card."
  - Required checkbox for the card agreement. A priority toggle that adds to the card total.
- **Booking page**: one row per passenger ticket with chips:
  - _Card · not charged yet_
  - _Seat found · checking your card_
  - _Buying your ticket_
  - _Paid S$X_
  - _Not charged_
  - _Paused · card needed_ (button: "Update card")
  - _Refund sent to your card_
- **Wallet page**: "On your card" panel (tickets waiting, paid this month); card rows marked with a card icon.
- New strings in every argon locale (en, ms, zh).

### 5.18 Admin tooling (argon admin)

- **Card tickets**: tabs for `Authorizing`, `Capturing`, `PaymentProblem`, `NeedsCard`, unknown attempts, refunds in flight, disputes. Timeline per ticket and the §5.16 actions.
- **Abuse**: strikes, caps hit, cancel churn, seats wasted per slot, circuit-breaker state.
- **Queues**: supplier cancellations; quarantined webhooks; reconciliation report; settings.
- Every money action needs a note and is audited.

---

## 6. Automated refunds

**Exists (wallet money):** card-refund withdrawals (§2.3). Users create them; approval is manual unless `SweepEnabled` and tin's local switch are both on.

**Airwallex SG:** full/partial/multiple refunds via API, `refund.*` webhooks, S$0.50 per refund, not while disputed (§3).

**Card tickets:**

| Situation                                                          | Action                                                                    | Automatic?         |
| ------------------------------------------------------------------ | ------------------------------------------------------------------------- | ------------------ |
| Never charged (cancel, declined, failed buy, duplicate, departure) | nothing to refund; any auth voided                                        | yes                |
| Terminated after capture                                           | refund ticket − fee to the card, **after KTMB confirms the cancellation** | yes                |
| Admin decision / dispute relief                                    | partial or full refund against the refund balance                         | one click, audited |
| Refund failed / returned                                           | retry the same op, or wallet credit (booking-only)                        | admin              |

**Not recommended now: auto-approving wallet withdrawals.** Two approvals on the same wallet can plan against the same deposit capacity (approve computes the pool, then persists fragments in a separate transaction). Fix per-wallet allocation first (D11). Card-ticket captures stay structurally outside the withdrawal pool.

---

## 7. Recurring buy ("standing order")

Example: every Mon and Thu, 07:30, JB → Woodlands, passengers Ali and Siti, until 31 Mar.

**Model**

- `BookingPlans`: `Id`, `UserId`, `PassengerIds` (1–4 for card, 1–6 for wallet), `Direction`, `Time`, `DaysOfWeek`, `StartDate`, `EndDate` (≤ 6 months), `PaymentMethod`, `Priority`, `MaxPricePerTicket` (the consented ceiling including priority and card fee), `Version`, `Status` (`Active | Paused | Ended | Cancelled`).
- `BookingPlanOccurrences`: `PlanId`, `Date`, `PlanVersion`, `OrderId?`, `Status` (`Claimed | Created | Partial | Waiting | Skipped`), `Reason`, `OperationKey`, `NextTryAt`, `Cutoff`. **Unique (`PlanId`, `Date`)**. The same row moves from `Waiting` to `Created`/`Partial` (fenced by `PlanVersion` + `OperationKey`). It is never re-inserted.
- `PlanOccurrenceLines`: `OccurrenceId`, `PassengerId`, `BookingId`, `Provenance` (`Created` = made by the plan; `Linked` = an existing ticket the customer made). **Linked tickets keep their own order**; they are never re-parented.
- A card plan has its own versioned `PaymentAgreements` row: trigger = "for each date in this plan, when our robot reserves a seat for a ticket"; ceiling = `MaxPricePerTicket`. Each ticket the plan creates gets its own agreement version, pointing to the plan agreement version it was created under. Whether plans must be coded as unscheduled or scheduled MIT is a question for Airwallex (D16).

**Materialiser** (zinc `BackgroundService`, hourly, Asia/Singapore dates):

1. **Earliest dates first**, across all plans. Within a date, order by plan `CreatedAt`.
2. Window: `[today, today + 35 days]`, so tickets are waiting before KTMB opens sales (~30 days ahead).
3. For each occurrence, under the plan's version lock:
   - re-read the plan;
   - stop if it is paused, cancelled, or its version changed.
4. Per passenger:
   - skip if the passport expires before the date, the train isn't in the timetable/schedule, or departure is < 3 h away;
   - **link** instead of creating if the user already has an active ticket for that passenger + slot.
5. Price with the owner's persisted roles. Above the ceiling → that passenger `Skipped(price)` + notify.
6. **Create through the same atomic admission as checkout** (§5.11 locks, caps, passport rule; §8.2 outer transaction): one order, all the plan's new tickets for that date, one CDC event after commit.
7. **Shortfalls wait, they don't vanish.** If a cap or the wallet balance doesn't allow a passenger now, the occurrence becomes `Waiting` (`Partial` if some tickets were created). It is retried hourly until its `Cutoff` (3 days before departure), then the rest is `Skipped`. Caps free up as earlier tickets finish, so later dates fill in naturally.

**Capacity note (owner):** caps limit how far ahead a card plan can run. A **standard** user (6 card tickets) with a 2-passenger, twice-weekly plan holds about 3 weeks of tickets; a **trusted** user (12) holds about 6 weeks. Wallet plans are limited by wallet balance instead. Recommendation: keep the caps; show "tickets will be added as earlier trips finish" on the plan page (D9).

**Fairness**: ticket `CreatedAt` = materialisation time. The plan page says a priority plan jumps the normal queue like any priority booking, and priority follows the same per-slot cap and lock (§5.9).

**Cancel rules**:

- Pause/resume; skip a date.
- **Cancel the plan**:

  1. close the materialiser for that plan under the version lock;
  2. if the customer ticks "also cancel waiting tickets from this plan", cancel only lines with `Provenance=Created` that are still cancellable;
  3. return per-line results (cancelled / buying now / already bought).

  Linked tickets are never touched.

- An edit bumps `Version` and only affects occurrences not yet created.

**Limits**: 3 active plans per user.

**Notifications** (deduplicated): plan confirmation; weekly digest; immediate email on `Waiting` past half its window, price skip, `NeedsCard`; "plan ends in 7 days".

**API**: `POST/GET/PATCH/DELETE /api/v1/Plan`, `POST /api/v1/Plan/{id}/pause|resume`, `POST /api/v1/Plan/{id}/skip/{date}`, `GET /api/v1/Plan/{id}/occurrences`.

---

## 8. Multi-passenger bookings and bulk buy

### 8.1 Model: booking (order) vs ticket line

- The customer's **booking** = an `Orders` row: one checkout, one confirmation.
- Each **passenger on a train** = one **ticket line** = an existing `Bookings` row with `OrderId`.
- tin, the recoverer, the terminator, the queue, cancel, terminate, refunds and (card) charging all keep working **per ticket line**.
- **It is not a group buy.** Each ticket is bought when the robot gets a seat for it. Some may succeed and others may not, and seats may not be together.
- **Card:** each ticket is charged on its own when its seat is found. The customer sees one card charge per ticket.
- **Wallet:** at checkout the whole total is reserved from the wallet, as one reserve per ticket (exactly like today's single booking). For each ticket we don't get, that ticket's amount goes back to the wallet.
- Each ticket's payment method is authoritative and can differ from the order's initial method after a switch (§5.10).

### 8.2 Checkout (all-or-none, one transaction)

- Single train, several passengers: `POST /api/v1/Booking/purchase-multi {slot, passengers[], paymentMethod, priority}` + `Idempotency-Key`.
- Bulk (several dates and/or passengers): first `POST /api/v1/Cost/quote-bulk` returns a **server-signed quote** (HMAC, 10 min expiry). It binds owner, ordered lines (slot, passenger), each line's components (incl. priority), payment method and add-ons. Then `POST /api/v1/Booking/purchase-bulk {quoteId, lines, paymentMethod}` + `Idempotency-Key`.
- **One outer DB transaction** does all of this:

  1. admission locks (§5.11; for wallet: the user's wallet row lock);
  2. quote check and re-price of every line (per-line refusal reasons);
  3. timing, timetable, passports, duplicates, caps and the priority cap (all incoming lines counted);
  4. create the order and **all** ticket lines with their wallet reserves or card agreements, plus ledger rows;
  5. store the idempotency result.

  Then **one** CDC event after commit. Domain `Create` is refactored to run inside a caller's transaction (stream 2A).

- **Replay:** the same owner + key + payload returns the stored result, even if the quote has since expired. The same key with a different payload → `409`. A new attempt after a refusal needs a new key.
- Lines are ordered by `CreatedAt`, then a **per-order sequence number**, then Id. That gives a stable line order. Lines are **not** guaranteed to be bought together or one after another.

### 8.3 Rules

- **Limits:**
  - Wallet: max **6 passengers per train** per order, **10 ticket lines** per order.
  - Card: the card caps apply (**4 per train**, and the user's tier total, §5.11; a new user can place only 2 card tickets).
  - Checkout shows the effective limit before the customer adds passengers.
- **Priority** is chosen per order and applies to every line (fee per ticket). All lines are counted against the slot's priority cap under the per-slot lock. If they don't all fit, checkout says "only K priority places left" and the customer chooses.
- **Cancel one ticket**, or **"cancel remaining tickets"**:
  - this is an `OrderOperations` row with its own operation key;
  - the **target set is snapshotted** when the request is accepted (lines that were cancellable then);
  - each line is cancelled under the normal per-ticket guards;
  - results are stored per line: cancelled; can't cancel (buying now / already bought); already finished;
  - a replay returns the stored results; it never re-computes "remaining", and **never terminates** a bought ticket;
  - card lines with an open attempt are reported as "buying now" (the manual-intervention cancel allowance is not used).
- Status summary: "2 of 3 tickets secured · 1 still waiting".

### 8.4 What the site must say (plain words, at checkout and on the booking page)

> **Each passenger gets their own ticket.** This is not a group booking. We buy each ticket separately as seats become available, so **some passengers may get tickets and others may not**, and **you may not sit together**.
>
> - **Wallet:** we reserve S$X from your wallet now. For any ticket we don't get, its amount goes back to your wallet.
> - **Card:** nothing is charged now. Each ticket we secure is a separate charge on your card. Tickets we don't get are never charged.

### 8.5 Not in scope

"All seats or nothing" groups need tin to hold N seats at once. That is a separate project (D8).

---

## 9. Insurance

Research notes: appendix B. **Not legal advice.** A Singapore lawyer must confirm everything here.

**Findings**

- **Underwriting** insurance needs an MAS licence (Insurance Act 1966). Not an option.
- **Embedded cover via a partner**: our regulatory role is **open**. MAS Notice FAA-N02 covers introducers appointed by licensed/exempt financial advisers; the Insurance Act separately covers "insurance intermediaries" arranging insurance. Which applies depends on the product and the partner. No insurer was found that clearly covers a short KTM shuttle ticket.
- **Our own performance promise** ("if we don't get your ticket, you pay nothing") is a narrow commercial commitment. Covering **outside events** (illness, KTMB cancels, missed trip) looks more like insurance.
- **CPFTA guidance** encourages opt-in or opt-neutral optional extras; any add-on will be **unticked by default** as our product rule.
- **PDPA**: minimum data to any partner, with consent and a data-sharing agreement.
- **KTMB's own add-on** (`isBuyInsurance` in `tin/lib/ktmb`; tin always sends `false`): unknown insurer, cover and distribution rights. Treat like (a).

**Options**

| Option                       | What                                                          | Risk                                    | Effort                                                        |
| ---------------------------- | ------------------------------------------------------------- | --------------------------------------- | ------------------------------------------------------------- |
| (a) Embedded partner cover   | Cover Genius / bolttech / Igloo / Chubb Studio API            | regulatory role open; no proven product | High                                                          |
| (b) Own service promise      | free: nothing charged / full refund if we fail to buy         | lowest                                  | Already true (card mode makes it literal: nothing is charged) |
| (b′) **Flexi option**        | paid add-on: no termination fee if you cancel after we bought | needs a product-specific legal view     | Small                                                         |
| (c) Skip                     | –                                                             | none                                    | none                                                          |
| (d) KTMB add-on pass-through | tick `isBuyInsurance` and charge it on                        | like (a) + Malaysian law                | Medium                                                        |

**Recommendation**: (b) now, never called insurance; (b′) only after a lawyer says yes; (a) only if customers ask for illness/cancellation cover. Avoid "insurance", "premium", "claim" and "policy" for (b)/(b′).

---

## 10. Security and abuse review (whole design)

| Threat                                      | Mitigation                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| ------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Card testing at save-card**               | Logto login + verified email; server admission before any setup session (per user/IP/device limits, one live setup, merchant setup budget); server-verified Turnstile; 24 h lock after 5 failures; FORCE_3DS; activation only on `VERIFIED` + 3DS result; generic errors; Airwallex risk rules; alert on failure spikes; ask Airwallex about provider-side confirmation limits (D16)                                                                                |
| **Stolen cards**                            | 3DS at save (actual outcome stored; liability shift covers that transaction only); per-fingerprint caps across accounts; new-user caps; passport dedupe; `fraud.merchant_notified` → risk reason, card tickets paused                                                                                                                                                                                                                                               |
| **Unfunded-queue spam / demand distortion** | §5.11: verified card, caps, strikes, only pickable tickets count as demand, cancel-churn limits, circuit breaker                                                                                                                                                                                                                                                                                                                                                    |
| **Chargebacks**                             | charge only for a secured ticket; descriptor "SNATCHERSEAL KTMB"; receipt at capture; versioned immutable agreements; dispute ledger with stages (`pre-arbitration`, `dispute`, `won`/`lost`), evidence deadlines and an open risk reason per dispute; a lost dispute books a loss against the ticket's refund balance (no second refund); a disputed **unused** ticket is cancelled at KTMB through the same supplier-cancel op only after reading its KTMB status |
| **Double charge**                           | one auth per attempt; P2 single collection claim; deterministic `request_id`s; compensation refund                                                                                                                                                                                                                                                                                                                                                                  |
| **Double refund**                           | P3 balance; no dashboard refunds; ticket captures never in the withdrawal pool                                                                                                                                                                                                                                                                                                                                                                                      |
| **Charge without ticket**                   | capture only on proof matching the attempt's (account, slot, passport) key, unique KTMB ticket identity and a fresh KTMB re-read on recovery; ambiguity → manual review; every other auth voided per the disposition table                                                                                                                                                                                                                                          |
| **Lost or duplicate purchase**              | P0 seat owner + reliable pop; P1 attempts with an expiring Pay permit; Pay never re-sent; ambiguous Pay → recoverer → manual review                                                                                                                                                                                                                                                                                                                                 |
| **Cancel vs charge**                        | §5.8                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| **MIT misuse**                              | MITs only from a seat offer tied to a ticket and its agreement; amount = frozen total; no MIT retries without the customer; audit                                                                                                                                                                                                                                                                                                                                   |
| **Orphan auths**                            | op row before the call; abandon closes an offer for good; attempt sweep; provider journal; voids only with positive provenance; merchant cap on authorised-not-captured value                                                                                                                                                                                                                                                                                       |
| **Webhook spoof/replay/loss**               | raw-body HMAC; durable inbox; state re-read from the API; quarantine                                                                                                                                                                                                                                                                                                                                                                                                |
| **IDOR**                                    | session identity; owner-scoped queries; ownership checks on every related id; cross-account tests                                                                                                                                                                                                                                                                                                                                                                   |
| **PCI scope**                               | card data only in Airwallex elements; SAQ type confirmed with Airwallex; no PAN/CVC in logs                                                                                                                                                                                                                                                                                                                                                                         |
| **Deposit chargebacks (existing gap)**      | dispute rows on the deposit; record the deficit; withdrawals blocked while open (D15)                                                                                                                                                                                                                                                                                                                                                                               |

---

## 11. Phased build plan (with file ownership)

**Release rule:** Phases 0–3 are **sandbox-only**. Real card tickets need all of these first:

- Phase 3 done;
- the wallet regression suite green;
- Phase 0B KTMB seat facts confirmed (D17);
- the 3F load-test gate passed;
- the owner's sign-off on §13.

`CardEnrollmentEnabled` / `CardNewBookingsEnabled` gate new exposure; workers that finish existing obligations always run.

**Shared-contract owner (stream S, one person throughout)** owns:

- `App/Modules/DomainServices.cs`, `MainDbContext.cs` and migration order, auth policies;
- the generated SDKs (`tin/lib/zinc/main.go`, `argon/src/lib/api/core/*`, `helium/src/lib/zinc/*`);
- email templates, the `booking_revenue` view and feature flags.

| Phase                        | Stream | Owns                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      | Depends on                                                      |
| ---------------------------- | ------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------- |
| **0 Sandbox proof**          | 0A     | `zinc/scripts/airwallex-sandbox/*.ts` (bun, sandbox keys from a gitignored file), `docs/design/AIRWALLEX-SANDBOX.md`: save card (approve/challenge/fail), MIT auth → capture, MIT auth → void, decline cards and advice codes, `PENDING_REVIEW`, partial approval, refunds, webhooks, redelivery signatures, **auth latency p50/p95/p99 end to end** (baseline only)                                                                                                                                                                                                                                      | –                                                               |
|                              | 0B     | **KTMB seat facts from existing records only** (no new reservations, no KTMB login): owner-supplied BunnyBooker logs / recorded responses → `tin/lib/ktmb/testdata/*`, `tin/docs/KTMB-SEAT-FACTS.md`: expiry field meaning, token rotation per step, release `Status`, recoverer lookup fields. **Gates card buying outside the sandbox** (D17)                                                                                                                                                                                                                                                           | owner data                                                      |
| **1 Foundations**            | 1A     | router, inbox, ops journal: `App/Modules/Payments/Airwallex/{EventModels,AirwallexEventAdapter,AirwallexWebhookService}.cs`, split `Client.cs` into partials, `Domain/GatewayOps/*`, workers                                                                                                                                                                                                                                                                                                                                                                                                              | S                                                               |
|                              | 1B     | card on file: `Domain/Card/*`, `App/Modules/Cards/*`, `Client.Consents.cs`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                | 1A, 0                                                           |
|                              | 1C     | payment methods page: `argon/src/app/account/payment-methods/*`, `src/features/cards/*`, messages (en/ms/zh)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              | 1B                                                              |
| **2 Card tickets, sandbox**  | 2A     | funding refactor (no behaviour change): `Domain/Booking/Funding/*`, `Domain/Booking/Service.cs` (owned by 2A from here on)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                | –                                                               |
|                              | 2E     | ledger + analytics: `Domain/Transaction/*`, `BookingAnalysisRepository.cs`, `GatewayFeeRepository.cs`, `AirwallexGatewayFeeSource.cs`                                                                                                                                                                                                                                                                                                                                                                                                                                                                     | 2A                                                              |
|                              | 2B     | card charge + seats + attempts + permit + capture: `Domain/CardCharge/*`, `Domain/Seat/*`, `Domain/PurchaseAttempt/*` (disposition table), `Domain/Exposure/*`, `App/Modules/CardCharges/*`, `Client.Intents.cs`, `BookingRepository.cs` (P6, robot-counts snapshot, ticket uniqueness, passport index), guards on legacy endpoints, `BookingMapper.cs` + `BookingImageEnricher.cs` (delivery rule)                                                                                                                                                                                                       | 2A, 2E, 1A, 1B                                                  |
|                              | 2C     | tin: `lib/otelredis` (`BLMOVE` reliable pop + processing list); `lib/reserver/reserver.go` + `lib/prober/*` (`ReserveDto` v2 with `issuedAt`); `lib/buyer/{buyer,client}.go` (wallet path unchanged; card path: `StartSeat`, seat registration, deadline rules, offer loop with budgets and `exclude`, wallet handoff, permit, Pay never re-sent, confirmed release, Complete before Print, Print/attach side worker, restart drain, metrics); `lib/recoverer/*` (attempt id, KTMB re-read, no-ticket proof); `lib/terminator/*` (leased, read-first, confirmed/rejected); `lib/cdc` (snapshot freshness) | 2B API, 0B                                                      |
|                              | 2D     | argon checkout + booking ticket rows + wallet panel: `src/features/purchase/*`, `src/features/trips/*`, `src/features/money/wallet-view.tsx`                                                                                                                                                                                                                                                                                                                                                                                                                                                              | 2B API                                                          |
|                              | 2F     | helium: `src/lib/refunder.ts`, `src/lib/reverter.ts` (skip card tickets with an open attempt; zinc refuses them anyway)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   | 2B API                                                          |
| **3 Safety-complete**        | 3A     | abuse controls: caps, strikes, passport dedupe, cancel churn, breaker, risk reasons (`Domain/PaymentRisk/*`, `Domain/CardCharge/Caps*.cs`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                | 2B                                                              |
|                              | 3B     | card lifecycle: removed/replaced/expired/disabled, move-tickets, re-verify, switch-to-wallet (`Domain/Card/Lifecycle*.cs`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                | 1B, 2B                                                          |
|                              | 3C     | supplier-first termination + refunds (`Domain/SupplierCancellation/*`, `Domain/CardCharge/Refund*.cs`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    | 2B, 2C                                                          |
|                              | 3D     | disputes + fraud (`Domain/Dispute/*`, `App/Modules/Disputes/*`)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           | 1A                                                              |
|                              | 3E     | admin pages: `argon/src/app/admin/{card-tickets,abuse,disputes,payments}/*`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               | 3A–3D                                                           |
|                              | 3F     | fault-injection suite (`IntTest/Payments/*`) + **load-test gate** (tin + fake KTMB + slow fake Airwallex, prober-shaped bursts, mixed wallet/card queues): no drop in wallet fulfilment, no seat expiries caused by card offers                                                                                                                                                                                                                                                                                                                                                                           | 3A–3C, 2C                                                       |
| **4 Multi-passenger + bulk** | 4A/4B  | `Domain/Order/*` (outer transaction, `OrderOperations`), `App/Modules/Orders/*`, `Cost` bulk quote; argon multi-passenger checkout + bulk page + booking page (ticket rows, plain-words notice)                                                                                                                                                                                                                                                                                                                                                                                                           | 3 for card lines; wallet-only multi-passenger may ship after 2A |
| **5 Recurring plans**        | 5A/5B  | `Domain/Plan/*`, `App/Modules/Plans/*`, worker; `argon/src/app/plans/*`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   | 4A                                                              |
| **6 Flexi**                  | 6A     | termination fee rule + add-on component                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   | lawyer OK                                                       |

Releases are coordinated: zinc first (new fields optional, card flags off), then tin, then argon. Mixed versions are tested. Model routing for implementers: money streams (1A, 2B, 2C, 3A, 3C) on Sonnet 5.5 or GPT-6.1 Sol (high), reviewed by GPT-6.2 Sol then Opus; UI on Sonnet 5.5.

---

## 12. Test plan (sandbox only; never real KTMB)

**Unit (zinc)**

- Every transition × wallet/card × charge state × attempt state → expected state, ops and ledger rows; all §5.2 invariants.
- Wallet regression: existing tests pass unchanged, with the same counts as `main`.
- Money invariants (property tests):
  - card tickets never move wallet balances;
  - every auth ends captured or voided;
  - `refunded + reserved ≤ collected`;
  - at most one open collection op.
- Seat-time auth:
  - approve, each decline class, authentication-required, partial approval, `PENDING_REVIEW`, timeout;
  - stale attempt (cancel / card removed / priority / departure refund / admin park between txn1 and txn2);
  - late approval after abandonment → void.
- Abuse rules: each cap and tier, strike matrix (one strike per attempt, cooldowns), passport uniqueness, demand counting, breaker and merchant limits, cap-lowering grandfathering.
- Card lifecycle: remove/replace/expire/disable while queued and mid-attempt; agreement versions on move/prioritize/switch; provider disable waits for open attempts.
- Attempt disposition: every row of the §5.0 table, incl. permit expiry, lost `pay-started` ack, `pay-not-sent`, KTMB `Status=false` on Pay, ambiguous Pay → recoverer → 2 h escalation.
- Seats: one open offer per seat; abandon before re-offer; late approval of an abandoned attempt → void.
- Router: legacy deposit/transfer/withdrawal shapes unchanged; new prefixes; duplicates; out-of-order; quarantine.

**Integration (Postgres container, fake Airwallex)**

- Races:
  - cancel vs offer vs complete;
  - two buyers on one ticket;
  - prioritize vs offer;
  - refunds vs a dashboard refund;
  - multi-passenger "cancel remaining" vs offers.
- Fault injection: kill the process after each provider success and before each local commit, during lease takeover, and around `pay-started`/Pay/Complete. Expect no double charge, no lost obligation, no orphan auth.
- CDC: a ticket becoming pickable re-arms a zero-demand slot; a struck ticket stops counting; card snapshot older than 2 min → card demand 0, wallet demand unaffected.
- Atomic admission: concurrent single + bulk + plan checkouts hitting the same user/fingerprint/slot caps and the same passport.
- Orders: all-or-none rollback; replay after quote expiry; key reuse with another payload → 409; "cancel remaining" replay returns stored results.
- Plans: `Waiting` → `Created` on the same occurrence row; linked tickets never cancelled or re-parented.
- Mixed versions: old tin/argon against new zinc, flags off and on.

**tin** (fake KTMB + fake zinc; no real KTMB):

- wallet path byte-for-byte unchanged (404, wallet head, KTMB wallet low, flags off);
- `StartSeat` deadline rules: missing / malformed / contradictory expiry → no card offer; recompute after `SetPassenger`;
- reliable pop: crash between pop and release → seat released on restart drain;
- seat gate and offer loop: 402/409/404/5xx, exclude list, max offers;
- confirmed release (`Status=true`) on every pre-pay exit; unconfirmed → retried;
- permit: Pay only with a valid permit; Pay never re-sent; lost ack → read by claim;
- wallet handoff after a failed card offer;
- KTMB-wallet pre-check;
- Complete before Print; attach after;
- recoverer and terminator new reports;
- existing buyer tests green.

**Sandbox E2E**: every Phase 0 case; decline cards; dispute simulation if supported.

**argon**: unit tests + Playwright with a mocked API: save card, card checkout, multi-passenger notice, paused ticket + update card, refunds.

**Release gate**: wallet top-up, purchase, cancel, terminate and withdrawal re-tested end to end locally before card flags turn on for anyone.

---

## 13. Open decisions for the owner

| #   | Decision                                                                                            | Recommendation                                                                                                                                                                                                                                                                                                                                                                                                  |
| --- | --------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| D1  | Charge model                                                                                        | **Decided by owner:** unfunded queue; authorise when a KTMB seat is reserved, before paying KTMB; capture on ticket; void on failure.                                                                                                                                                                                                                                                                           |
| D2  | When the customer sees the ticket                                                                   | After the capture succeeds (normally seconds). If capture is delayed, the ticket stays hidden ("finishing payment"); an admin may release it early after checking the auth is still live (audited, counted against the merchant cap). No automatic time-based release.                                                                                                                                          |
| D3  | Declined ticket                                                                                     | **Paused, keeps its place.** What the customer must do depends on the decline type (§5.5 matrix): usually a 3DS re-check of the card; temporary bank errors retry by themselves. Released at departure if never fixed (nothing charged).                                                                                                                                                                        |
| D4  | Abuse caps                                                                                          | §5.11 defaults: trust tiers 2 / 6 / 12 active card tickets (new / standard / trusted), same per card across accounts, 4 per train, 10 new per day; strikes 2 in 30 days → pause + 3DS + 24 h; 3 in 90 days → card off 30 days. Merchant limits: S$1,500 authorised, S$500 KTMB spend at risk, S$300 delivered-unpaid.                                                                                           |
| D5  | Card fee (≈ S$1.00 on a S$15 ticket, + S$0.50 per attempt if Airwallex bills declined/voided auths) | **S$0 at launch**; confirm billing of attempts and whether surcharging is allowed in SG.                                                                                                                                                                                                                                                                                                                        |
| D6  | Termination refunds of card tickets                                                                 | Back to the card, **after KTMB confirms**. Customer termination only once the ticket is paid.                                                                                                                                                                                                                                                                                                                   |
| D7  | Force 3DS when saving a card and when resuming after a decline                                      | **Yes.**                                                                                                                                                                                                                                                                                                                                                                                                        |
| D8  | Multi-passenger / bulk limits                                                                       | Separate tickets (not a group buy). Wallet: 6 passengers per train, 10 tickets per order. Card: 4 per train and the user's tier total. Priority all-or-none per order. Group "all-or-nothing" = later project.                                                                                                                                                                                                  |
| D9  | Recurring horizon and caps                                                                          | **35 days**, with shortfalls waiting until 3 days before departure. Card plans are limited by the caps (a standard user's 2-passenger twice-weekly plan holds about 3 weeks of tickets).                                                                                                                                                                                                                        |
| D10 | Insurance                                                                                           | No real insurance. Free promise (b) now; Flexi (b′) after a lawyer confirms. Lawyer questions below.                                                                                                                                                                                                                                                                                                            |
| D11 | Auto-approve wallet withdrawals                                                                     | **Not yet**; fix per-wallet allocation first.                                                                                                                                                                                                                                                                                                                                                                   |
| D12 | One passport per train for card tickets                                                             | **Yes**: one active card ticket per passport per train across all accounts, and no card ticket if the same owner already has a wallet ticket for that passport and train. Support path for a traveller whose passport was used by someone else.                                                                                                                                                                 |
| D13 | KTMB e-wallet pre-check before charging a card                                                      | **Yes for card tickets** (avoids pointless auth + void). Wallet tickets keep today's behaviour.                                                                                                                                                                                                                                                                                                                 |
| D14 | Apply attempt fencing + supplier-first termination to wallet tickets too                            | Follow-up after cards (fixes existing hazards; changes internal wallet flow).                                                                                                                                                                                                                                                                                                                                   |
| D15 | Deposit chargebacks on already-spent wallet money                                                   | Record the deficit, block withdrawals while open, decide case by case.                                                                                                                                                                                                                                                                                                                                          |
| D16 | Questions for the Airwallex account manager                                                         | Our MCC's auth window; **MIT auth latency estimate for production**; soft-decline and merchant-advice handling (does a fresh 3DS clear "do not retry"?); billing of setup / declined / voided attempts; scheme coding for "charge when a seat is found" and for plans; Visa decline-notice duties; surcharging in SG; refund time limit; MDR on refunds; SAQ type; provider-side limits on setup confirmations. |
| D17 | **How long does KTMB hold a reserved seat, and what do its expiry fields mean?**                    | We can't measure it (no real reservations allowed). Please supply BunnyBooker buyer logs or recorded KTMB responses (Reserve → BookStart → SetPassenger → Pay, plus a release). Until then the robot assumes **4 minutes** and only charges a card with ≥ 75 s left, so a short hold is safe but limits handovers. **Card buying stays in the sandbox until these facts are confirmed** (Phase 0B).             |
| D18 | Card fulfilment cutoff                                                                              | Same as wallet: the robot's existing closing buffer (120 min before departure). The 3 h rule stays a checkout rule only.                                                                                                                                                                                                                                                                                        |
| D19 | Paused card ticket with priority                                                                    | Keeps its priority place for **24 h**, then drops priority (nothing was charged, so nothing to refund).                                                                                                                                                                                                                                                                                                         |
| D20 | Prioritize all priority writers under one per-slot lock (also for wallet)                           | **Yes**: a race fix only; wallet fees, eligibility and refunds unchanged.                                                                                                                                                                                                                                                                                                                                       |

**Lawyer questions (D10):**

1. Is a paid "refund if we fail" or "no termination fee" add-on outside "insurance business"?
2. Would adding cover for train cancellation or illness make it insurance?
3. For embedded cover: introducer, intermediary, or neither, and what may checkout say?
4. Remuneration disclosure.
5. CPFTA wording and refund terms.
6. PDPA consent and data-sharing with an insurer.
7. Any Malaysian (BNM) issue for a Malaysian rail journey sold to SG residents?
8. Would ticking KTMB's own insurance add-on for customers be regulated arranging?

---

## 14. Review log

### Revision 3 (owner direction, 2026-12-13)

The owner replaced the hold model and added multi-passenger bookings:

- **Unfunded queue; authorise only when tin has a seat reserved for the ticket, before paying KTMB; capture on ticket; void on failure; decline hands the seat on** (§5.1, §5.4, §5.5).
- **Removed:**

  - order-time hold (old Phase 4);
  - the 24 h hold-reuse window;
  - the wallet-fallback debit;
  - automatic re-charge after a failed capture.

  Failed capture is now a rare admin case (§5.7).

- **Added:**
  - the exact tin hook (`buy()`: `BookStart` once per seat, then the offer loop);
  - KTMB seat expiry read at runtime;
  - the latency budget;
  - unfunded-queue abuse controls;
  - card lifecycle while queued;
  - fee table for card mode;
  - cancel/charge race table;
  - idempotency map;
  - booking (order) vs ticket-line model for multi-passenger and bulk.

The revision 1 and 2 findings below still apply. Where a fix mentions a removed feature (hold reuse, order hold, wallet fallback, MIT re-charge), that feature no longer exists, and the safety primitive it introduced (P1–P6) still does.

**Revision 3 adversarial review** (GPT-6.2 Sol, fresh session, read-only against tin, zinc, helium and argon): **20 findings, 5 blockers**. All folded in:

| #   | Sev     | Finding                                                                | Fix (section)                                                                                                                                                                                                                                                      |
| --- | ------- | ---------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 1   | BLOCKER | No stable KTMB reservation id to tie a paid ticket to the card attempt | Proof key = (our KTMB account, slot, passport); one `PayStarted` per key (unique index) + one active card ticket per passport/slot; recoverer re-reads KTMB; ambiguity → manual review, never auto-adopt; Phase 0B KTMB fixtures gate card buying (§5.6, §11, D17) |
| 2   | BLOCKER | `pay-started` had no final, expiring check                             | Pay permit: atomic guard (seat owner, lease, deadline, capture-ready auth, breaker, card, KTMB amount/balance), `permitUntil` 30 s, Pay never re-sent, lost ack → read by claim, else `pay-not-sent` (§5.0 P1)                                                     |
| 3   | BLOCKER | No-ticket after `PayStarted` both required and forbade a void          | Attempt disposition table: definitive KTMB refusal or `pay-not-sent` → void; ambiguous Pay → keep auth, recoverer, 2 h escalation; unknown auth keeps the ticket `Authorizing`; legacy endpoints refuse card tickets with open attempts (§5.0)                     |
| 4   | BLOCKER | Termination could race Pay Now / settlement / delivery                 | Customer terminate only from `Paid`; `CollectionOpen=false` + delivery block in the same transaction; leased read-first supplier op; rejected → audited restore (§5.0 P2, §5.9)                                                                                    |
| 5   | BLOCKER | The seat, not the offer, needs one owner                               | P0 seat record: reliable pop (`BLMOVE` + processing list, drained on restart), zinc `KtmbSeats` with one open offer, abandon before re-offer, confirmed release (§5.0 P0, §5.4)                                                                                    |
| 6   | HIGH    | Expiry fields' meaning unknown; budget too loose                       | Earliest of assumed 4 min TTL / parsed fields; malformed → no card offer; recompute after `SetPassenger`; every call deadline-bounded (§5.4)                                                                                                                       |
| 7   | HIGH    | One consumer: slow card offers hurt wallet                             | ≤ 3 offers and ≤ 20 s auth per seat; capture and printing off the seat loop; load-test gate before launch (§5.4, §11 3F)                                                                                                                                           |
| 8   | HIGH    | `BookStart`-first changed wallet behaviour                             | Wallet-first and 404 paths unchanged; `BookStart` early only for a card head; defined wallet handoff and wallet-only lookup (§5.4)                                                                                                                                 |
| 9   | HIGH    | A fast confirm isn't proof of a capture-ready auth                     | One absolute deadline; capture-ready check (`REQUIRES_CAPTURE`, full amount, SGD, bound consent); `PENDING_REVIEW`/partial → void; production latency asked of Airwallex (§5.4, D16)                                                                               |
| 10  | HIGH    | Per-user cap doesn't cap merchant loss; summary overstated             | Merchant-wide limits incl. KTMB spend at risk and delivered-unpaid; summary reworded; no automatic early ticket release (§0, §5.7, §5.11, D2)                                                                                                                      |
| 11  | HIGH    | Stale demand snapshots; queue position misleading; 3 h rule            | Versioned snapshot with `generatedAt`, card demand stale → 0, wallet path unchanged; refresh on time boundaries; two labelled queue numbers; cutoff = robot closing buffer (§5.0 P6, D18)                                                                          |
| 12  | HIGH    | Caps and passport rule not atomic                                      | Sorted advisory locks over user/fingerprint/slots on every admission path; DB-unique passport+slot for card; grandfathering on cap cuts (§5.11)                                                                                                                    |
| 13  | HIGH    | Re-verification didn't resolve every decline type                      | Outcome/advice matrix; one strike per attempt; cooldowns; message no longer claims the seat went to someone else (§5.5)                                                                                                                                            |
| 14  | HIGH    | Setup and dispute controls not enforceable                             | Server admission before a setup session, one live setup, merchant setup budget, activation only on `VERIFIED` + 3DS result; missing fingerprint → per-card new-tier limits (§4.2, §5.11)                                                                           |
| 15  | HIGH    | Card lifecycle vs frozen agreements                                    | Agreements versioned per ticket; method authoritative per ticket; provider disable waits for open attempts/captures; updater changes monotonic (§5.3, §5.10)                                                                                                       |
| 16  | HIGH    | Paused priority blocks scarce places; lock gaps                        | One per-slot lock for every priority writer; paused priority kept 24 h; boost = new agreement version; card limits aligned in §8 (§5.9, §8.3, D19, D20)                                                                                                            |
| 17  | HIGH    | All-or-none needs a real outer transaction                             | One outer transaction incl. idempotency result, one CDC; replay wins after quote expiry; wallet copy says what is reserved (§8.2, §8.4)                                                                                                                            |
| 18  | HIGH    | "Cancel remaining" replay could hit in-flight lines                    | `OrderOperations` with a target snapshot and stored per-line results; never terminates (§8.3)                                                                                                                                                                      |
| 19  | HIGH    | Plans: caps, retries and linking unworkable                            | Earliest dates first; `Waiting` until cutoff instead of skipping; occurrence lines with provenance (linked tickets never re-parented); same atomic admission (§7)                                                                                                  |
| 20  | MEDIUM  | Baseline facts                                                         | Redis list (not stream), empty `passengerData`, unconfirmed release, manual-intervention cancel, best-effort terminator push, webhook binding files (§2.4)                                                                                                         |

### Revisions 1 and 2

An independent adversarial reviewer (GPT-6.2 Sol, read-only, checked claims against zinc/tin/helium/alcohol.zinc code and primary sources) raised **40 findings (6 blockers)** on revision 1. All were addressed in this revision:

| #   | Sev     | Finding                                                                            | Fix (where)                                                                                                 |
| --- | ------- | ---------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------- |
| 1   | Blocker | A booking could be collected twice (timed-out capture vs MIT/Pay Now/wallet/admin) | P2 single collection claim; timeouts never count as failure; compensation (§5.0, §5.6)                      |
| 2   | Blocker | Crash around KTMB Pay could lose or duplicate a purchase                           | P1 fenced attempts, `pay-started`, unknown → park (§5.0, §5.4)                                              |
| 3   | Blocker | Completion request alone was enough to charge                                      | attempt id + passenger/slot checks + unique KTMB ticket identity; idempotent Complete (§5.5)                |
| 4   | Blocker | Customer refunded while the KTMB ticket stays valid                                | supplier-first termination with `SupplierCancellations` (§5.7)                                              |
| 5   | Blocker | No shared refund balance or destination                                            | P3 refund balance; destination per collected source (§5.0, §5.8)                                            |
| 6   | Blocker | JIT auth could outlive the booking/buyer                                           | txn2 re-checks attempt/card/amount; unknown stays open; void of late auths (§5.4)                           |
| 7   | High    | Wrong-hold voids, reuse not disclosed                                              | superseded auths always voided; 24 h disclosed reuse window (§5.4)                                          |
| 8   | High    | Admin/recovery combinations undefined                                              | admin operations table; `CompleteNoCollect` refused for cards (§5.2)                                        |
| 9   | High    | Outbox row locks don't fence in-flight calls                                       | P4 leases + fence tokens + reconcile-before-resend (§5.0)                                                   |
| 10  | High    | Webhook inbox could lose events / stale snapshots                                  | P5 durable inbox, monotonic apply, quarantine (§5.0, §5.9)                                                  |
| 11  | High    | 3-day reconciliation too short; dashboard refunds                                  | provider journal with checkpoint; refunds per captured intent (§5.9)                                        |
| 12  | High    | Re-reserve loop had no seat deadline                                               | `issuedAt`, seat age, typed outcomes, exclude list (§5.4)                                                   |
| 13  | High    | Eligibility/demand mismatch, missing CDC                                           | P6 shared predicate + CDC + refresh (§5.0)                                                                  |
| 14  | Medium  | Public counts / queue position / departure refunds                                 | separate robot counts; public counts unchanged; refunder rule (§5.4, §5.7)                                  |
| 15  | High    | Ticket concealment leaky                                                           | principal-aware delivery policy; KTMB check (§5.5, D3)                                                      |
| 16  | High    | Wallet behaviour would change                                                      | wallet fallback opt-in; card-only restrictions; no wallet priority for cards; D12 deferred (§5.6, §5.7, §6) |
| 17  | High    | Uncollected money recorded as revenue                                              | memo rows + revenue on collection + receivables (§5.11, §5.12)                                              |
| 18  | High    | Fee/report sources                                                                 | `booking_revenue` view; fee discovery from ops (§5.12)                                                      |
| 19  | High    | Enrollment contract unproven                                                       | zero-amount setup intent; Phase 0 gate (§4.2, §11)                                                          |
| 20  | High    | Acceptance evidence mutable                                                        | immutable `PaymentAgreements` per booking/order/plan (§5.3)                                                 |
| 21  | High    | Visa decline/soft-decline rules                                                    | advice-code handling, notices, per-card budget, CIT for auth-required (§5.4, §5.6)                          |
| 22  | High    | Hold window treated as guarantee                                                   | earliest-deadline rule; claims softened (§3, §5.1, §5.4)                                                    |
| 23  | Medium  | Fee double-counted                                                                 | corrected cost model (§3, §5.7)                                                                             |
| 24  | High    | Refund settlement ≠ customer receipt                                               | refund lifecycle states + copy (§5.8)                                                                       |
| 25  | High    | Card replacement contradictory                                                     | `VerifiedInactive` + atomic swap; bookings stay bound; explicit re-bind (§4.2, §4.3)                        |
| 26  | High    | Priority could change amount under a hold                                          | priority at checkout; frozen while held; slot lock (§5.7)                                                   |
| 27  | High    | Fraud/dispute consequences                                                         | dispute ledger; derived standing; checks at Buying (§5.10, §10)                                             |
| 28  | High    | Ownership binding                                                                  | session identity + owner-scoped mutations (§5.13)                                                           |
| 29  | Medium  | 3DS/throttle limits                                                                | server-side controls, fingerprint caps, 3DS outcome, PCI confirm (§10)                                      |
| 30  | High    | Duplicate purchases                                                                | idempotency keys, signed bulk quote, shared advisory lock (§5.3, §8)                                        |
| 31  | High    | Recurring underspecified                                                           | occurrence claim, cardinality, plan version, SG time (§7)                                                   |
| 32  | High    | Bulk/plans multiply exposure                                                       | exposure caps at purchase and Buying; per-line results (§5.10, §8)                                          |
| 33  | High    | Add-ons/method switch invariants                                                   | component table + refundability; switch only when `Unfunded` (§5.7, Phase 6)                                |
| 34  | Medium  | Insurance overstated                                                               | role left open; CPFTA wording fixed (§9)                                                                    |
| 35  | High    | Phase 2 could spend money without closing machinery                                | sandbox-only until Phase 3; split flags (§11)                                                               |
| 36  | High    | Ownership/dependencies gaps                                                        | shared-contract owner S; 2B depends on 2E; en/ms/zh (§11)                                                   |
| 37  | Medium  | Current-state inaccuracies                                                         | §2 corrected                                                                                                |
| 38  | High    | Withdrawal auto-approve unsafe                                                     | D12 changed to "not yet" (§6)                                                                               |
| 39  | High    | Immediate capture ≠ guaranteed collection                                          | honest risk + caps + circuit breaker + D13 (§0, §5.10)                                                      |
| 40  | Medium  | Deposit disputes                                                                   | separate handling + D15 (§10)                                                                               |

**Second pass** (same reviewer model, fresh session, on revision 2):

- Verdicts on the 11 findings it re-checked: 2 CLOSED (17, 26), 9 PARTLY, 0 OPEN.
- 5 new issues, 1 of them a blocker.

All were folded into this revision:

| Item                                                                                                  | Fix                                                                                                                                            |
| ----------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------- |
| NEW blocker: txn2 required P6, which excludes `Authorizing`, so approved holds could never be adopted | dedicated adoption guard (§5.4)                                                                                                                |
| NEW: P6 used the post-purchase `PayDeadline`                                                          | P6 uses the pre-buy cutoff; `PayDeadline` is post-purchase only (§5.0)                                                                         |
| NEW: Terminate during `Capturing` could not reserve                                                   | termination request stored; refund reserved only after supplier confirmation **and** confirmed collection; invariant updated (§5.2, §5.7)      |
| NEW: orphan auto-void could hit legacy deposits                                                       | quarantine unmatched; void only with positive provenance + locked check (§5.9)                                                                 |
| NEW: receivable formula wrong                                                                         | receivable from balance movements (§5.12)                                                                                                      |
| 1 PARTLY: same-kind second claim                                                                      | settlement guard on every claim; wallet debit in the settlement transaction; Pay Now confirmed cancelled before switching (§5.0 P2)            |
| 2 PARTLY: no KTMB reference before Pay                                                                | `pay-started` records KTMB account + reservation reference; Pay only after winning it (§5.0 P1)                                                |
| 3 PARTLY: proof and print order                                                                       | reservation-reference match; recoverer must re-read KTMB status; Complete before Print (§5.5)                                                  |
| 4 PARTLY: re-queue without checking KTMB; overdue collection still open                               | read-first idempotent terminator; close collection atomically before supplier cancellation (§5.6, §5.7)                                        |
| 5 PARTLY: dashboard refunds and relief credit                                                         | no dashboard refunds on booking intents (ops rule + permission); per-capture balances; relief credit not withdrawable on either rail (§5.0 P3) |
| 6 PARTLY: lost response recovery                                                                      | caller-generated `claimId` (§5.0 P1, §5.4)                                                                                                     |
| 9 PARTLY: paused worker after takeover                                                                | same frozen params + `request_id`; inconclusive → `Unknown`; late evidence kept (§5.0 P4)                                                      |
| 10 PARTLY: same-status changes, bindings, missing merchant order ids                                  | per-object guards with monotonic amounts; binding checks; explicit `merchant_order_id` on setup/Pay Now (§5.0 P5, §5.9)                        |
| 39 PARTLY: funded attempts not counted                                                                | exposure reserved at txn1; breaker also blocks Pay permission (§5.10)                                                                          |

Residual risks the owner should know about:

- zinc cannot verify a KTMB ticket by itself; it trusts tin's evidence, checked against the attempt record.
- A provider call made by a paused worker after takeover is only safe because Airwallex de-duplicates `request_id` (Phase 0 must confirm the scope and window).
- Capped card losses remain possible (D13).

---

## Appendix A: Airwallex and network sources

- https://www.airwallex.com/docs/api/payments/payment_consents/create
- https://www.airwallex.com/docs/api/payments/payment_consents/verify
- https://www.airwallex.com/docs/api/payments/payment_consents/disable
- https://www.airwallex.com/docs/payments/integration-options/web-checkout/save-and-reuse-payment-details
- https://www.airwallex.com/docs/payments/integration-options/web-checkout/native-api/registered-user-checkout
- https://www.airwallex.com/docs/payments/about-airwallex-payments/cof-payments
- https://www.airwallex.com/docs/api/payments/payment_intents
- https://www.airwallex.com/docs/api/payments/payment_intents/confirm
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/place-a-hold-on-a-payment-method
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/cancellations
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/refunds
- https://www.airwallex.com/docs/api/payments/refunds
- https://www.airwallex.com/docs/payments/reference/payment-statuses
- https://www.airwallex.com/docs/payments/reference/payments-webhooks
- https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview
- https://www.airwallex.com/docs/developer-tools/sdks/server-side-sdks-(beta).md
- https://www.airwallex.com/docs/developer-tools/api/rate-limits
- https://www.airwallex.com/docs/js/payments/hosted-payment-page/
- https://www.airwallex.com/docs/payments/optimize-your-integration/card-account-updater
- https://www.airwallex.com/docs/payments/optimize-your-integration/network-tokenization
- https://www.airwallex.com/docs/payments/payment-operations/fraud-prevention-overview
- https://www.airwallex.com/docs/payments/payment-operations/disputes/dispute-flow
- https://www.airwallex.com/docs/payments/payment-operations/disputes/handle-disputes-using-our-apis
- https://www.airwallex.com/docs/payments/how-airwallex-payments-work
- https://www.airwallex.com/en-sg/pricing
- https://www.airwallex.com/en-sg/terms/fee-schedule
- https://help.airwallex.com/hc/en-gb/articles/900006304903-I-have-questions-about-refunding-my-customers-with-Online-Payments
- Visa Core Rules (Oct 2026): https://usa.visa.com/dam/VCOM/download/about-visa/visa-rules-public.pdf
- KTMB ticket T&C (Sep 2025): https://ktmb.com.my/assets/pdf/2025/APPENDIX%201_TERMS%20AND%20CONDITIONS_%20ETS,%20INTERCITY%20&%20SHUTTLE%20TICKET%20SEP%202025.pdf
- Secondary: https://docs.stripe.com/payments/place-a-hold-on-a-payment-method , https://docs.adyen.com/online-payments/adjust-authorisation/
- SG 3DS context: https://abs.org.sg/consumer-banking/consumers/payment-card-security

## Appendix B: Insurance sources (not legal advice)

- MAS Insurance Act: https://www.mas.gov.sg/regulation/acts/insurance-act ; statute https://sso.agc.gov.sg/Act/IA1966
- MAS Notice FAA-N02: https://www.mas.gov.sg/regulation/notices/notice-faa-n02 ; FAA https://sso.agc.gov.sg/Act/FAA2001 ; FAR reg 31 https://sso.agc.gov.sg/SL/FAA2001-RG2?ProvIds=pr31-
- MAS FAA FAQs: https://www.mas.gov.sg/regulation/faqs/faqs-on-financial-advisers-act-financial-advisers-regulations-notices-and-guidelines
- Insurance contract definition (secondary): https://cms.law/en/int/expert-guides/cms-expert-guide-to-insurance/singapore
- Warranties vs insurance (persuasive, non-SG): https://gov.uk/hmrc-internal-manuals/insurance-premium-tax/ipt03760
- CCCS price transparency guidelines: https://www.cccs.gov.sg/legislation/consumer-protection-fair-trading-act/price-transparency-guidelines
- Embedded providers: https://covergenius.com/industries/travel/ , https://bolttech.io/embedded-travel-insurance/ , https://iglooinsure.com/biz-solution/travel/ , https://studio.chubb.com/connect/products/apac/travelInsurance
- Gaps: statute texts were read via summaries; no insurer confirmed cover for a KTM shuttle ticket.
