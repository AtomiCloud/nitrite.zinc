# Payments v2: card on file, hold & capture, automated refunds, recurring & bulk buy, insurance

Status: **design only, no code yet** · Date: 2026-12-13 · Revision 2 (after adversarial review, §14)
Scope: zinc (API), tin (robot), argon (Next.js site). helium: one small change (§5.9).
All Airwallex work here is **sandbox only**: no live keys, no real money, no real KTMB purchases.

---

## 0. Summary for the owner (read this first)

**What we will build**

1. **Card on file.** A customer saves a card once (with a 3-D Secure check). The wallet keeps working exactly as today. At checkout the customer picks **Wallet** or **Card**.
2. **Hold, then charge the moment the ticket comes in.** For card bookings zinc places the hold **a few seconds before the robot buys**. When tin reports the ticket, zinc **sends the capture (charge) straight away**. If the buy fails, the hold is released. We never charge without a ticket.
3. **Why not hold at order time for weeks?** A hold for a known price lasts only about **5 days (Visa, merchant-initiated) to 7–10 days**, and the exact window is not guaranteed. Our robot may buy weeks later. "Hold, release, hold again" in a loop is the pattern card networks police, costs a gateway fee per attempt, and shows the customer several pending holds. (Sources in §3.)
4. **Automated refunds.** Wallet money already has automated card refunds (withdrawals). For card bookings: no refund is needed if we never charged (we just release the hold). After a ticket is terminated, the refund goes back to the card automatically **once KTMB confirms the cancellation**.
5. **Recurring buy** ("every Mon/Thu 07:30 JB→Woodlands until 31 Mar") and **bulk buy** (several dates/passengers in one checkout). Each ticket is its own booking and is charged on its own.
6. **Insurance:** don't sell real insurance. Offer a free **"we got it or you pay nothing"** promise now. A paid **"Flexi" (no termination fee)** option only if a lawyer confirms it is not insurance (§9).

**The honest risk:** capturing straight away is not the same as _guaranteed_ payment. A capture can still fail or be disputed after we paid KTMB. We keep this small and visible:

- the hold is placed seconds before buying, so capture failures should be rare;
- there are hard caps on how much unpaid money any user or card can run up;
- there is one safe recovery path: retry → customer pays (3DS) → cancel the ticket at KTMB before departure;
- any leftover loss is recorded, never hidden.

If you need **zero** loss, card-only buying can't promise that (§13 D13).

**Decisions you need to make:** §13 (each has a recommendation).

---

## 1. Goals, non-goals, constraints

Goals

- Add **card** as a second way to pay for a booking. **The wallet top-up flow and all wallet booking behaviour stay unchanged.**
- Charge the card **only for a secured ticket**, and send the **capture immediately** after tin completes the booking.
- Release holds on cancel, failure, refund, duplicate and expiry.
- Automate refunds for card-paid bookings.
- Recurring and bulk purchase.
- A clear answer on insurance.

Non-goals (v1)

- Splitting one booking across wallet + card.
- More than one active saved card per user.
- Topping up the wallet with the saved card (§4.4).
- Group "all-or-nothing" purchases (§8.4).
- Turning on automatic approval of wallet withdrawals (§6: needs a separate fix first).

Constraints (FORK-CONTEXT): sandbox Airwallex only; tin's buyer stays mocked/dry-run; changes are additive (existing rows default to `Wallet`).

---

## 2. Where we are today (code facts)

### 2.1 Wallet top-up

- `POST /api/v1/Payment/{walletId}` → `AirwallexGateway.Create` makes a PaymentIntent (`request_id` = `merchant_order_id` = a bare Guid) → argon `redirectToCheckout` (Hosted Payment Page). Files: `App/Modules/Payments/Data/AirwallexGateway.cs`, `argon/src/features/money/deposit-view.tsx`.
- Webhook `POST /api/v1/Payment/webhook` → `AirwallexWebhookService.ProcessEvent` (HMAC) → `transfer.*` → withdrawals; `refund.*` → withdrawal fragments; **everything else** → `ProcessPayment` → `CompleteById` on `SUCCEEDED` → wallet `Deposit` + ledger + optional `DepositFee`.

### 2.2 Booking money flow (wallet)

`Domain/Booking/Service.cs`, `App/Modules/Wallets/Data/WalletRepository.cs`:

| Step                              | Wallet move                                                                                       | Ledger row                                                                                                            |
| --------------------------------- | ------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------- |
| `Create`                          | `BookStart`: Usable → BookingReserve                                                              | `BookingRequest`; `Booking.TransactionId` points here; analytics treat its `Amount` as revenue for completed bookings |
| `Prioritize`                      | `Collect` fee from Usable                                                                         | `PriorityFee`                                                                                                         |
| `Complete`                        | `BookEnd(collect)`                                                                                | `BookingComplete`                                                                                                     |
| `Cancel` / `Refund` / `Duplicate` | `BookEnd(revert)` + priority fee back                                                             | matching rows + `PriorityFee` reversal                                                                                |
| `Terminate`                       | `Deposit(amount − fee)` **immediately**, then queue tin's terminator (fire-and-forget Redis push) | `BookingTerminated`                                                                                                   |
| `CompleteNoCollect` (admin)       | none (documented manual-ledger bypass)                                                            | none                                                                                                                  |

Transitions run in one RepeatableRead transaction with status guards. Purchase needs ≥ 3 h before departure.

### 2.3 Withdrawals and automated card refunds (exist today)

- `WithdrawalMethod.CardRefund`: wallet money goes back to the cards that funded **deposits**. `RefundPool` = captured deposit intents within 180 days minus gateway refunds (incl. dashboard ones) minus zinc fragments not yet at the gateway. `RefundPlanner` splits oldest-first; request id `"{withdrawalId}-{attempt}-{index}"`; `refund.*` webhooks; reconcile sweeps; ARN backfill; historic reconciliation.
- Settings: `CardRefundEnabled`, `PayNowMode` (`FallbackOnly`), `SweepEnabled` (**off**). tin's withdrawer also has its own local enable switch (`tin/lib/withdrawer/client.go`).

### 2.4 tin buy path

- reserver grabs a KTMB seat and pushes a `ReserveDto` (userData, bookingData, passengerData, slot — **no reserved-at time**) to a Redis list.
- The buyer **pops it destructively**, then:
  1. `GET Booking/reserve/{slot}` → next Pending booking: priority bookings first, ordered by boost time; then oldest; Id tiebreak.
  2. `POST Booking/buying/{id}`. Today a non-200 here returns a generic error to the queue loop.
  3. KTMB `BookStart` → `SetPassenger` → `Pay` (from **our** KTMB e-wallet) → `Complete` → `PrintTicket`.
  4. `POST Booking/complete/{id}`, with retries.
- Errors:
  - `RevertError` → release the seat + one force revert.
  - `ConflictError` → park as `Recovering`.
  - `PurchasedError` → park with the ticket ids.
- The recoverer force-completes through the **same** `complete` endpoint.
- helium's reverter recycles bookings stuck in `Buying` for more than 5 min. helium's refunder refunds `Pending` bookings once they are past departure.
- Demand comes from `GET Booking/counts` and CDC events. Note: `Buying` and `Revert` emit no CDC event; `RecoverRevert` does.

### 2.5 Traps in today's code the new design must fix

1. **Webhook router**: any non-transfer/non-refund event goes to `Guid.Parse(request_id)`. A non-Guid or missing id throws → non-2xx → Airwallex retries (for about 3 days).
2. **`merchant_order_id` is typed `Guid`** in `EventModels` → non-Guid values fail binding.
3. **`Payments` is the refundable pool.** Card-booking charges must **never** be stored there (double-refund risk via withdrawals).
4. **Gateway fees** are discovered from typed source tables (`GatewayFeeRepository`, `AirwallexGatewayFeeSource`); card charges/refunds need their own discovery, not just new enum values.
5. **Webhook replay**: timestamp age not checked, event ids not stored.
6. **Deposit intents must stay customer-less** (an intent with `customer_id` makes the checkout pre-tick "Save my card").
7. **Pre-existing hazards that card payments make more expensive** (fixed for card bookings here, recommended for wallet later):
   - a crash after KTMB `Pay` leaves `Buying` with no ticket ids; helium can then recycle it, and a re-buy can follow;
   - two bookings can be completed with the same KTMB ticket (no uniqueness);
   - terminator delivery is not confirmed;
   - two withdrawal approvals on one wallet can plan against the same deposit capacity (§6).

---

## 3. Airwallex and card-network facts (Singapore entity)

Every claim has a source; "unconfirmed" = Phase 0 must check it in the sandbox or with the Airwallex account manager.

| Topic                        | Fact                                                                                                                                                                                                                                                                                                                                                                                          | Source                                                                                                                                                                           |
| ---------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Card on file                 | `PaymentConsent` with `next_triggered_by=merchant`, `merchant_trigger_reason=unscheduled` (default). Statuses `REQUIRES_PAYMENT_METHOD`, `REQUIRES_CUSTOMER_ACTION`, `VERIFIED`, `DISABLED`.                                                                                                                                                                                                  | https://www.airwallex.com/docs/api/payments/payment_consents/create , https://www.airwallex.com/docs/api/payments/payment_consents/verify                                        |
| Saving a card in the browser | Airwallex's web flow for "save without paying" uses a **zero-amount PaymentIntent with `customer_id` + `payment_consent`**, confirmed by the Card Element / Drop-in / HPP (`recurringOptions.three_ds_action: FORCE_3DS`). The consent id is read from the intent/webhook, not the redirect.                                                                                                  | https://www.airwallex.com/docs/payments/integration-options/web-checkout/save-and-reuse-payment-details , https://www.airwallex.com/docs/js/payments/hosted-payment-page/        |
| MIT charge                   | Create intent with `customer_id`, confirm with the consent (`payment_consent_id`) or `payment_method.id` + `triggered_by:"merchant"`. alcohol.zinc runs the `payment_consent_id` form **with `auto_capture:true`**; consent-based **manual capture is not yet proven** (Phase 0).                                                                                                             | https://www.airwallex.com/docs/api/payments/payment_intents/confirm , `alcohol.zinc/App/Modules/Payment/Airwallex/ReqModels.cs`                                                  |
| Auth only                    | `payment_method_options.card.auto_capture:false` → `REQUIRES_CAPTURE`; `POST /payment_intents/{id}/capture {amount, request_id}`; partial capture allowed, never above the authorised amount; multiple captures unconfirmed. `PENDING_REVIEW` = authorised but under risk review.                                                                                                             | https://www.airwallex.com/docs/payments/payment-operations/manage-payments/place-a-hold-on-a-payment-method , https://www.airwallex.com/docs/payments/reference/payment-statuses |
| Hold life (not a guarantee)  | Airwallex: holds "most schemes … 7 days"; status guide: "typically 5 days". Visa Core Rules Table 5-11: CIT card-absent 10 days, MIT about 5 days. Mastercard final auth 7 days. `pre_auth` 30 days: Visa/MC only, extra scheme bps, Airwallex says Visa's 30 days is for cruise/lodging/vehicle rental. Issuers can expire or reverse earlier.                                               | same + https://usa.visa.com/dam/VCOM/download/about-visa/visa-rules-public.pdf , https://docs.stripe.com/payments/place-a-hold-on-a-payment-method                               |
| Known price                  | Visa §5.7.2.3: authorise the final amount when it is known; estimated auth only when unknown.                                                                                                                                                                                                                                                                                                 | Visa Core Rules                                                                                                                                                                  |
| Expiry, re-auth              | Expired auth → `CANCELLED` + `payment_intent.cancelled`. No re-auth endpoint; incremental auth does not extend validity. Whether Airwallex sends an auth reversal at expiry: unconfirmed.                                                                                                                                                                                                     | https://www.airwallex.com/docs/payments/reference/payment-statuses , https://www.airwallex.com/docs/api/payments/payment_intents/increment_authorization                         |
| Void                         | `POST /payment_intents/{id}/cancel` releases the hold; the issuer removes it "in the coming days". Visa Table 5-13: reverse unused auths within 24 h of cancellation/end of validity.                                                                                                                                                                                                         | https://www.airwallex.com/docs/payments/payment-operations/manage-payments/cancellations                                                                                         |
| Refunds                      | `POST /api/v1/pa/refunds/create`, full/partial, multiple partials; `RECEIVED → ACCEPTED → SETTLED` or `FAILED`; webhooks `refund.*`; needs refundable funds, not while disputed; posting time varies by issuer (often 1–2 business days at Airwallex's side); time limit and MDR return unconfirmed.                                                                                          | https://www.airwallex.com/docs/api/payments/refunds , https://www.airwallex.com/docs/payments/payment-operations/manage-payments/refunds                                         |
| SG fees (1 Dec 2026)         | Published standard rate: domestic **3.30% + S$0.50**, international (incl. Malaysian cards) **3.60% + S$0.50**; the S$0.50 is the per-transaction gateway fee, charged on **attempted** transactions too. Refund S$0.50; chargeback S$15. Charge in SGD (avoid 1–2% FX). Negotiated rates and GST may differ.                                                                                 | https://www.airwallex.com/en-sg/pricing , https://www.airwallex.com/en-sg/terms/fee-schedule                                                                                     |
| 3DS in SG                    | No PSD2-style merchant SCA law found; liability shift needs 3DS on that transaction (an MIT does not inherit it); MITs are out of SCA scope; MIT soft-decline handling unconfirmed.                                                                                                                                                                                                           | https://abs.org.sg/consumer-banking/consumers/payment-card-security , https://www.airwallex.com/docs/payments/optimize-your-integration/network-tokenization                     |
| COF rules                    | Visa Table 5-19: COF agreement states amount rule, currency, use, and for unscheduled COF **the triggering event**, shown separately, kept for the life of the agreement. Table 5-21: verify before storing; after a declined stored-credential MIT, notice + time to pay another way (exact applicability to our case: **ask Airwallex**). Table 7-2: some decline codes forbid re-attempts. | https://usa.visa.com/dam/VCOM/download/about-visa/visa-rules-public.pdf#page=467                                                                                                 |
| Webhooks                     | Retries for about 3 days. Disputes: `payment_dispute.*`, `fraud.merchant_notified`; pre-chargeback windows are shorter than the 15-day chargeback window.                                                                                                                                                                                                                                     | https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview , https://www.airwallex.com/docs/payments/payment-operations/disputes/dispute-flow                     |

**Phase 0 must prove in the sandbox (and ask the account manager):**

1. The zero-amount save-card flow end to end.
2. Consent-based MIT with `auto_capture:false`, then capture and cancel (exact bodies).
3. Real hold expiry per brand, and whether expiry sends a reversal.
4. `PENDING_REVIEW` and partial-approval behaviour.
5. MIT soft-decline (authentication required) behaviour.
6. Whether multiple captures are allowed.
7. Exact `merchant_order_id` lookup and pagination.
8. Whether webhook redeliveries carry a fresh signed timestamp.
9. Account manager only: scheme coding for our triggers; Visa decline-notice rules; whether surcharging is allowed in SG; network-fee pass-through.

---

## 4. Card on file

### 4.1 Model (reuse alcohol.zinc where proven)

- **Customer**: get-or-create (DB → Airwallex by `merchant_customer_id` = Logto `sub` → create), **serialised per user** (advisory lock) so two tabs can't create two customers. Table `PaymentCustomers`.
- **Saved card** = one consent + payment method. Purpose `booking` (unscheduled MIT). Keep alcohol's `Purpose` column so a scheduled purpose (e.g. plans, if Airwallex says plans need it) is a new value, not a schema change.
- Webhooks `payment_consent.*`, `payment_method.updated` (Account Updater) update the row.

### 4.2 Save-card flow

1. argon `POST /api/v1/Card/setup` (identity from the session, never a route parameter). zinc creates a **zero-amount setup intent** (`request_id = sss_{cardId}`, `customer_id`, SGD, metadata `kind=card_setup`) and returns its id + client secret. (If Phase 0 shows that the consent-verify flow works better, use it instead. The API shape stays the same.)
2. argon mounts the Airwallex Card Element and confirms with `payment_consent {next_triggered_by: merchant, merchant_trigger_reason: unscheduled}` and `FORCE_3DS` (§13 D7).
3. zinc learns the result **only** from the webhook + a `GET` of the intent: consent id, payment method id, brand, last4, expiry, fingerprint (if given), **actual 3DS outcome**. The new card becomes `VerifiedInactive`.
4. **Activation swap** in one transaction: new card → `Active`, previous card → `Superseded` (the provider disable is queued as an operation, §5.0 P4). The unique index covers `Active` only, so replacing a card never trips it.
5. The **COF agreement text** is shown on this page and stored as an immutable, versioned record (§5.3).

### 4.3 Rules

- **Existing bookings stay bound to the card generation they were accepted with.** Replacing or removing a card does **not** silently move them. Their charge state becomes `PaymentRequired`. Live holds on them are voided. The customer re-binds each booking (or "all") to the new card with an explicit confirmation showing the amounts.
- Removing a card blocks new uses immediately; past evidence is kept.
- Generic error text only (card-testing defence).

### 4.4 Warning: deposits stay customer-less

Never add `customer_id` to wallet top-up intents (§2.5 item 6). Setup intents (`sss_`) and booking intents never reach the deposit handler (router prefix rules, §5.9).

---

## 5. Card-paid bookings: hold and capture

### 5.0 Safety primitives (used everywhere below)

**P1. Purchase attempt (a fenced lease for the buyer).** Table `PurchaseAttempts`, one row per robot try.

- tin sends a caller-generated `claimId` (uuid) on `Buying`. zinc creates the attempt bound to that `claimId` and returns its `attemptId`, with a lease of `AttemptLease` (default 15 min). If the response is lost, only the holder of the `claimId` can recover the attempt (`GET Booking/attempt/by-claim/{claimId}`).
- Before KTMB `Pay`, tin calls `POST Booking/attempt/{attemptId}/pay-started` with the KTMB account id and the reservation reference from `SetPassenger`. **tin calls Pay only after this returns 200.** Only one `Funded → PayStarted` transition can win, so a stale or duplicate buyer can never pay on the same attempt.
- Every later tin call carries the `attemptId`: `complete`, `revert`, `recovering`, `no-ticket`. zinc refuses stale or unknown attempt ids (`409 stale_attempt`).
- An attempt in `PayStarted` with no outcome is **unknown**. The booking can't be recycled, refunded or cancelled until an outcome arrives:
  - tin reports `no-ticket` with evidence;
  - the recoverer finds the ticket on KTMB;
  - or an admin decides.
- If still unknown when the lease ends, the booking is parked as `RequireManualIntervention`.
- Card bookings require attempts from Phase 2. Wallet bookings keep today's flow (recommended to adopt later; §13 D14).

**P2. One collection claim per booking.** Table `CollectionOps`, unique partial index allowing **one non-terminal op per booking**. Kinds:

- `Capture(authId)`
- `MitCharge(authId)`
- `PayNow(intentId)`
- `WalletDebit`
- `AdminSettlement`

A different kind may start only after the previous op has an **authoritative non-collected outcome**: gateway says failed or cancelled, or the intent no longer exists after a confirmed lookup. A timeout is never treated as failure.

**Settlement guard**: every new claim, of any kind including the same kind again, first checks under the booking row lock that `CollectedTotal < Owed`. A wallet debit commits **in the same transaction** as the settlement posting.

Pay Now reuses one live intent across tabs. Before any other channel starts, the live Pay Now intent must be cancelled **and** confirmed `CANCELLED`.

If reconciliation ever finds two collections for one booking, it refunds the extra (an audited compensating op).

**P3. One refund balance per booking.** In `BookingCardCharges`:

- `CollectedByCard` (per capture intent) and `CollectedByWallet`;
- `RefundReserved` and `Refunded`.

Every refund reserves against `collected − reserved − refunded` under a row lock: termination, admin partials, dispute relief, and dashboard refunds found by reconciliation. Balances are kept **per original capture**. Card-collected money refunds to that capture; wallet-collected money refunds to the **wallet**. One in-flight refund op per (booking, reason); a retry reuses the same request id until the op is terminal.

**Operations rule**: no manual refunds of booking intents in the Airwallex dashboard. Restrict that permission to the owner's account; all refunds go through zinc's admin page. If the journal still imports a dashboard refund that would overdraw the balance, it raises an alert.

Wallet "relief" credit (admin) can be spent on bookings only. It is **not withdrawable on either rail** (card refund or PayNow).

**P4. Operation journal (outbox with leases).** Every gateway call is first a row in `GatewayOps`:

- create, confirm, capture, void, refund and disable are all ops;
- each row has a deterministic `request_id`, fixed parameters (amount, consent, intent), and links to the booking/attempt;
- each row has a lease (`ClaimedBy`, `LeaseUntil`, `FenceToken`) and an outcome (`Pending`, `Succeeded`, `Failed`, `Unknown`).

The inline runner and the background worker both claim with a short DB transaction, call the gateway **outside** any transaction, and commit the outcome only if their `FenceToken` still matches.

- An expired claim is **reconciled first** (`GET` by id or exact reference) before anything is re-sent.
- An inconclusive lookup leaves the op `Unknown`. `Unknown` stays open and is re-driven until terminal. No other op on the same object starts meanwhile.
- A paused worker that wakes after takeover may still send. That is safe only because the re-send uses the **same frozen parameters and `request_id`** (Phase 0 confirms Airwallex's idempotency scope and window).
- Provider responses that arrive after the fence moved are still **appended to the op's evidence log**, never discarded.

**P5. Durable webhook inbox.**

1. Verify the signature on the raw body (constant-time compare, correct account secret).
2. Insert the event into `WebhookInbox` (status `Received`) and return 200.
3. A worker processes it until it is `Processed`, retrying on failure. A duplicate event id is only skipped if the stored row is already `Processed`.
4. Handlers `GET` the object from Airwallex and apply it through **per-object transition guards**: allowed from-states, status rank, and amount/captured/refunded only increasing. An older snapshot never overwrites a newer one.
5. Before applying, the handler checks that the object's account, intent, customer, consent, amount and currency match our records. Events whose ids or bindings don't match are **quarantined** for admin review.

**P6. One "robot-pickable" predicate.** One SQL predicate, used by the robot demand count, `Reserve` and `Buying`:

- wallet booking `Pending`;
- or card booking `Pending` + charge state `Unfunded|Held` + card `Active` + payment standing OK + exposure caps OK + attempt budget left + before the **pre-buy cutoff** (the existing 3 h purchase rule) + card circuit breaker closed.

`PayDeadline` (§5.6) is a **post-purchase** collection deadline. It is never part of P6.

Every change that can flip it emits a CDC event; a periodic refresh (every 5 min) covers missed events. The **public** counts endpoint used by argon keeps its fields and meaning.

### 5.1 The key decision: when to authorise

| Option                                                        | How                                                                                                                               | Verdict                                                                                                                                                                                                                      |
| ------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A. Hold at order and keep it alive                            | auth at checkout, void + re-auth every few days                                                                                   | **No.** Known price → final auth, about 5–7 days and not guaranteed. Repeated auth/void exposes us to scheme integrity fees (exact fees unconfirmed), costs a gateway fee per attempt, and shows the customer stacked holds. |
| B. Charge at order, refund on failure                         | capture at checkout                                                                                                               | No: this is the wallet model with per-ticket refund fees.                                                                                                                                                                    |
| **C. Just-in-time (JIT) hold**                                | **no money at checkout**; zinc places an MIT final auth when tin claims the booking; tin buys; zinc captures right away, or voids | **Chosen.** The hold lives seconds to minutes. We never charge without a ticket.                                                                                                                                             |
| C+. Order-time hold for trips leaving within 4 days (Phase 4) | CIT hold with 3DS at checkout, if the date is released                                                                            | Optional, **only after Phase 0 confirms the real window for our merchant**. Still re-checked at `Buying` (§5.4).                                                                                                             |

### 5.2 States

**Charge state** (`BookingCardCharges.State`):

| State             | Meaning                                                           | Robot-pickable |
| ----------------- | ----------------------------------------------------------------- | -------------- |
| `Unfunded`        | no live hold (normal while waiting)                               | yes            |
| `Authorizing`     | an auth op is pending or unknown                                  | no             |
| `Held`            | live full-amount auth, `HoldDeadline` known                       | yes            |
| `PaymentRequired` | declined / needs the customer / card replaced or removed          | no             |
| `Capturing`       | ticket proven; a collection op is open                            | –              |
| `Paid`            | collected (card or wallet)                                        | –              |
| `PaymentFailed`   | every automatic path failed; customer notified; ticket hidden     | –              |
| `Released`        | nothing collected; any hold voided (release confirmed or expired) | –              |
| `WrittenOff`      | admin wrote the debt off (loss recorded)                          | –              |

Refunds are tracked by the refund balance (P3), not by the charge state: `Paid` + `Refunded > 0`.

**Attempt state** (`PurchaseAttempts.Status`): `Claimed → Funded → PayStarted → TicketReported | NoTicket | Unknown → (Resolved)`.

```mermaid
stateDiagram-v2
  [*] --> Unfunded: purchase(card)
  Unfunded --> Authorizing: Buying claims attempt
  Held --> Authorizing: Buying, hold too close to deadline
  Authorizing --> Held: auth approved for this attempt (Buying granted)
  Authorizing --> PaymentRequired: declined / auth required
  Authorizing --> Unfunded: auth proven absent or voided
  PaymentRequired --> Unfunded: customer fixed card (CIT) or re-bound
  Held --> Unfunded: hold reused window over (void)
  Held --> Capturing: ticket proven (Complete)
  Unfunded --> Capturing: ticket proven without live hold (late recovery)
  Capturing --> Paid: collection succeeded
  Capturing --> PaymentFailed: retries + MIT (if allowed) failed
  PaymentFailed --> Paid: customer paid (CIT) / wallet (opted in)
  PaymentFailed --> WrittenOff: admin, after supplier cancellation attempt
  Unfunded --> Released: Cancel / Refund / Duplicate
  Held --> Released: Cancel / Refund / Duplicate (void confirmed)
  PaymentRequired --> Released: Cancel / Refund at departure
```

**Invariants** (unit-tested over every transition):

- `Pending` ⇒ `Unfunded | Authorizing | Held | PaymentRequired`
- `Buying` ⇒ `Held` with a live `Funded` attempt
- `Recovering`, `RequireManualIntervention` ⇒ any pre-collection state
- `Completed` ⇒ `Capturing | Paid | PaymentFailed | WrittenOff`
- `Cancelled | Refunded | Duplicate` ⇒ `Released` (void ops may still be open; release is "pending" until confirmed)
- `Terminated` ⇒ `Capturing` (refund waits for collection) `| Paid` (refund pending supplier confirmation, reserved or settled) `| Released` (never collected) `| PaymentFailed/WrittenOff` (fee still owed or lost)
- A card booking never has a `Payments` row and never changes wallet balances, except an opted-in wallet debit (§5.6).

**Admin / recovery operations on card bookings:**

| Operation                     | Card behaviour                                                                                                                |
| ----------------------------- | ----------------------------------------------------------------------------------------------------------------------------- |
| `CompleteNoCollect`           | **Refused for card bookings.** Use `Complete` with ticket proof, or `AdminSettlement` (with a note and amount) through P2.    |
| `ManualIntervention`          | allowed from `Pending/Buying/Recovering`. Auth ops keep running; an open attempt stays open; no new auth starts while parked. |
| `Revert(force)`               | requires the attempt id or an admin-confirmed `NoTicket`; a hold stays `Held` within its reuse window                         |
| `AttachTicket`                | allowed only on the same proven ticket identity (§5.5); never changes money                                                   |
| `Duplicate`, `ExpireRecovery` | refused while an attempt is unknown; otherwise → `Released`                                                                   |

### 5.3 Purchase (checkout)

`POST /api/v1/Booking/{userId}/purchase` gains:

- `paymentMethod` (`wallet` default → old clients unchanged);
- `priority` (bool; for cards the fee must be accepted **in the same request**, §5.7);
- `walletFallback` (bool, card only, default false);
- an `Idempotency-Key` header. It is stored in `PurchaseRequests` with a payload fingerprint and the response. A replay returns the first response; a different payload with the same key → 409.

Card checks:

- `CardNewBookingsEnabled` is on and the user has an `Active` card;
- standing allows card (§5.10);
- exposure caps (§5.10);
- `Total ≥ MinCardCharge` (default S$1.00; S$0 bookings use the wallet path);
- the travel date is before the card's expiry month, or the UI warned the customer.

Domain `Create` for card:

- No wallet movement.
- Writes `BookingCardCharges`: component breakdown in **cents** (ticket, priority fee, add-ons, card fee), `Total`, `State=Unfunded`, `SavedCardId`, card generation.
- Writes a **`CardBookingOrdered` memo ledger row** (Amount = price, zero wallet effect, description "will be charged to card ••4242 only when your ticket is secured"). This keeps the `Booking.TransactionId` foreign key. Analytics stop treating it as revenue (§5.12).
- Writes an immutable **`PaymentAgreements`** row (Visa Table 5-19):
  - terms text hash and version, card generation, currency;
  - exact components and maximum total;
  - the trigger ("when our robot is about to buy your ticket");
  - the hold-reuse rule (§5.4), the cancellation terms, and the wallet-fallback election;
  - accepted-at time and IP.

### 5.4 Buying: the just-in-time hold

```mermaid
sequenceDiagram
  participant T as tin buyer
  participant Z as zinc
  participant A as Airwallex
  participant K as KTMB
  T->>Z: GET reserve/{slot}?exclude=ids (robot-pickable only)
  Z-->>T: booking B
  T->>Z: POST buying/B {claimId, seatIssuedAt}
  Z->>Z: txn1: pickable? insert attempt (Claimed) + exposure + GatewayOp auth (Pending); state=Authorizing
  Z->>A: create + confirm MIT (request ids from op), auto_capture=false
  alt REQUIRES_CAPTURE, full amount
    Z->>Z: txn2: adoption guard (same attempt, consent, amount, risk, seat age); auth=Authorized, attempt=Funded, state=Held, Pending->Buying
    Z-->>T: 200 {attemptId}
    T->>K: BookStart / SetPassenger
    T->>Z: POST attempt/{id}/pay-started {ktmbAccount, reservationRef}
    T->>K: Pay / Complete (only after pay-started 200)
    T->>Z: POST complete/B {attemptId, ticket ids, evidence} (no PDF yet)
    Z->>Z: txn: unique ticket claim; Completed; state=Capturing; GatewayOp capture
    Z->>A: capture (inline, right after commit)
    T->>K: PrintTicket
    T->>Z: POST ticket/B (AttachTicket, same identity)
  else declined / authentication required
    Z->>Z: txn2: attempt closed; state=PaymentRequired; written notice queued
    Z-->>T: 402 payment_declined
    T->>Z: GET reserve/{slot}?exclude=B
  else unknown (timeout, 5xx, PENDING_REVIEW)
    Z-->>T: 409 payment_unresolved (do not repick B)
  else zinc down
    Z-->>T: 5xx (tin releases the seat)
  end
```

Rules

- **No transaction is open during an Airwallex call** (txn1, gateway op, txn2).
- **txn2 uses its own adoption guard, not P6** (P6 excludes `Authorizing` by design). Under the booking row lock it checks:

  - this exact attempt is still the booking's open attempt in `Claimed`;
  - booking still `Pending`, uncaptured;
  - same card generation and consent;
  - same `Total`;
  - risk standing still OK;
  - circuit breaker closed;
  - the seat's `issuedAt` still within `SeatMaxAge`.

  The attempt's exposure was reserved at txn1 and is counted once.

  If anything changed (cancel, helium refund, ExpireRecovery, admin park, card removed, priority added), the fresh auth is **voided** (its own op) and tin gets `409 stale_attempt`.

- **Unknown auth results stay `Authorizing`** until the op is resolved by `GET`/exact reference (P4). A single empty lookup never proves absence while the create may still be in flight. The booking is not pickable meanwhile, so no second attempt can start.
- **Lost 200 after txn2**: tin recovers by its `claimId` (`GET attempt/by-claim/{claimId}`). Otherwise the attempt lease runs out → booking back to `Pending` if `PayStarted` was never won (no Pay can have happened), else parked (P1).
- **Hold reuse** (disclosed in the agreement): after a conclusive pre-payment failure (KTMB wallet low, seat lost before Pay), the hold may be reused by the **next** attempt for up to `HoldReuseWindow` (default 24 h). After that, the sweep voids it.
  - A reused hold must still be inside `HoldDeadline − BuyMargin`. `HoldDeadline` = earliest of: our per-brand estimate (Visa MIT 4 d, others 4 d until Phase 0 says otherwise), Airwallex's reported expiry (if any), and `HoldReuseWindow`. `BuyMargin` defaults to 6 h.
  - Otherwise a new auth is placed **first**, then the old hold is voided. The void is allowed regardless of the booking's later state: superseded auths are always released.
- **Declines** (Visa Table 7-2, `merchant_advice_code`):
  - "Do not retry" → no further off-session attempt on that card for that booking.
  - "Authentication required" → `PaymentRequired`; the customer must confirm on-session (CIT + 3DS).
  - Other declines → at most 2 more MIT attempts, at least 24 h apart.
  - A **per-card budget** across all bookings (default 5 declines / 7 days) moves the user to card-restricted (§5.10).
  - Every decline sends written notice (email + site) with ways to pay: fix card, switch to wallet, or cancel.
- **Partial approval** = decline (void it). **`PENDING_REVIEW`** = unknown (not pickable) until it resolves.
- **tin changes**:
  - the reserver stamps `issuedAt` on `ReserveDto`, and the buyer drops seats older than `SeatMaxAge` (default: the verified KTMB reservation TTL minus 3 min);
  - the buyer budgets elapsed time across loops;
  - a `402`/`409` means "call `reserve` again with `exclude=`", at most 5 times;
  - `404` or any 5xx releases the seat;
  - `pay-started` and the attempt id are added to every later call.
- `GET reserve` and the robot demand count use P6. The public counts keep their old fields.

### 5.5 Complete: proven ticket, then capture immediately

- `Complete` (tin buyer and recoverer, same endpoint) for a card booking requires:
  - the **attempt id** (the recoverer passes the parked attempt);
  - ticket ids;
  - KTMB evidence: booking number, ticket number, paid amount and currency, passenger passport, KTMB account id, and the reservation reference recorded at `pay-started`.
- zinc cannot call KTMB itself, so tin supplies the proof. zinc checks it like this:
  - the reservation reference and account must match the attempt's `pay-started` record;
  - passenger and slot must match the booking;
  - for the **recoverer** path (no live attempt in the buyer process), tin must first re-read the booking from KTMB and include its paid/active status. zinc refuses evidence that says unpaid or cancelled.
- **Capture is not delayed by printing.** tin calls `Complete` right after KTMB `Complete` returns the ids, then prints and uploads the PDF with `AttachTicket` (tin change in 2C).
- **Unique supplier ticket identity**: a unique index on (`KtmbBookingNo`, `KtmbTicketNo`) across bookings (new nullable columns kept in sync with `BookingNo/TicketNo`).
  - A second booking claiming the same ticket → `409 ticket_already_claimed`.
  - A repeat `Complete` for the same attempt + ticket returns the original 200 (idempotent).
- So `Complete` accepts a missing file for card bookings, and `AttachTicket` accepts only the same proven identity.
- The transaction writes:
  - booking `Completed`, `State=Capturing`;
  - a P2 collection op `Capture(authId, Total)`, or `MitCharge` if no live full-amount hold exists (late recovery) and the agreement allows it;
  - a `CardReceivable` memo row (not revenue yet).
- **Right after commit, in the same request**, the op runs (bounded 10 s). Target: capture sent within **5 s** of durable ticket proof; alert if any `Capturing` is older than 2 min. **`Complete` returns 200 to tin once the ticket proof is durable**, whatever the capture result.
- **Ticket delivery policy** (one principal-aware policy): for card bookings, owner-facing responses, signed ticket links, emails and exports hide booking/ticket numbers and the PDF until `Paid` (or an admin "release ticket"). Machine (tin) and admin routes still see them. The "ticket ready" email is sent once, deduplicated, on `Paid`.
  - Open check (§13 D3): does KTMB itself email the passenger or allow boarding by passport without our PDF? tin books with our account and contact number, so probably not, but verify before relying on concealment.
- Wallet bookings: unchanged.

### 5.6 When collection fails after we bought the ticket

| Step                | When                                                                               | Action                                                                                                                                                                                                                    |
| ------------------- | ---------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1. Re-drive capture | outcome `Unknown`/transient                                                        | same op, same `request_id`, until terminal (P4)                                                                                                                                                                           |
| 2. New MIT charge   | capture **authoritatively** failed or hold expired, and the decline rules allow it | new `MitCharge` op (after step 1 is terminal)                                                                                                                                                                             |
| 3. Customer pays    | step 2 not allowed or declined                                                     | `PaymentFailed`; written notice + **Pay now** (a real CIT with 3DS, one live intent reused across tabs)                                                                                                                   |
| 4. Wallet debit     | only if the customer **opted in at checkout** (`walletFallback`)                   | `WalletDebit` op: atomic `Collect` of exactly the amount, only after card collection is closed (P2)                                                                                                                       |
| 5. Recover cost     | unpaid at `PayDeadline`                                                            | first **close collection atomically** (cancel any live Pay Now intent and confirm `CANCELLED`; no new claims), then request **supplier cancellation** (§5.7); admin queue; loss recorded if KTMB refuses or it's too late |

`PayDeadline` = the earlier of `notice + NoticeWindow` (default 72 h; confirm against Visa's notice rule with Airwallex) and `departure − KtmbCancelCutoff − 1 h`. If that is already past when collection fails (very late buy), no cancellation is possible: the ticket stays hidden and the loss is capped by §5.10.

**Payment standing**: open `PaymentFailed` → **card-restricted** (no new card bookings or card saves). Wallet bookings stay allowed: they are prepaid, so the wallet keeps working as today (§13 D4).

### 5.7 Release, priority, fees, termination

**Release**: `Cancel`, `Refund` (helium at departure), `Duplicate`, `ExpireRecovery`:

- write a memo reversal; `State=Released`;
- add a void op for every live auth (each superseded auth too);
- release counts as "confirmed" on the gateway `CANCELLED`, or on verified expiry.

These are refused while an attempt is unknown (P1). At departure, helium's refunder moves such bookings to `RequireManualIntervention` instead.

**Priority fee (card)**

- At checkout: `priority:true` in the purchase request. The fee is a component of `Total` from the start. The checkout UI sends it there instead of calling `prioritize` afterwards for card bookings.
- Later `Prioritize` on a card booking:
  - allowed only in `Unfunded`;
  - it raises `Total`, updates the agreement, and needs the customer's explicit confirmation;
  - refused in `Authorizing`, `Held` (amount frozen while a hold is live), `PaymentRequired`, or with an open attempt;
  - **never** taken from the wallet.
- The slot priority cap is enforced under a per-slot advisory lock (this also fixes the existing check-then-update race).

**Card fee**: `FeeType.CardBooking` (flat + %, default **0**). One successful S$15 card charge costs about **S$1.00 domestic / S$1.04 international** at the published rate, plus S$0.50 per extra attempt (void or decline) if billed as attempted. A S$100 wallet top-up costs about S$3.80 and may fund 6+ tickets. Surcharging needs Airwallex confirmation (§13 D5).

**Termination (after ticket), card booking** (supplier first, then the customer):

1. `Terminate` (owner, before the terminator buffer) → booking `Terminated` (as today), plus a durable **`SupplierCancellations`** row (`Requested`) with the **termination request** (fee and refundable amount computed from the frozen components). Nothing is reserved or sent yet.
2. tin's terminator reports the KTMB result:

   - `confirmed` with the amount: the existing `ktmb-refund` call, extended with the attempt id;
   - `rejected` with a reason: new call.

   The terminator is idempotent: before acting it reads the KTMB booking. If it is already refunded, it just reports `confirmed`. The sweep re-queues `Requested` rows with no answer after 15 min **through the same read-first terminator**, and parks them for an admin after 3 tries.

3. The refund is reserved and sent (P3) only when **both** are true: KTMB `confirmed`, and collection confirmed. Card part goes to the original capture; wallet-debited part goes to the wallet.
   - If the booking is still `Capturing`, the refund waits for the capture to post.
   - If collection fails instead, the debt drops to the non-refundable components; nothing is refunded.
   - On `rejected` → admin decides: revert the termination, or refund anyway as merchant-funded relief (audited).

Component refundability:

| Component    | Refunded on termination?                |
| ------------ | --------------------------------------- |
| ticket       | ticket − termination fee                |
| priority     | no (kept, as today)                     |
| card fee     | no                                      |
| Flexi add-on | no; Flexi sets the termination fee to 0 |
| discounts    | already in the ticket price             |

Rounding: cents, half-to-even. The termination fee is capped at the ticket component.

Wallet bookings keep today's immediate termination refund. The same supplier-first rule is recommended later (§13 D14).

### 5.8 Refund lifecycle (card)

Refund op states are shown separately to admins and customers:

- `Requested` → `Accepted` (Airwallex: can be treated as done) → `Settled` (ARN stored);
- or `Failed` / `Returned` (money came back).

Customer copy: "Refund sent to your card ••4242 on <date>. Banks usually show it within 5–10 business days."

- Hold release and refund are different events, and the UI words them differently: "hold released" vs "refund sent".
- A failed or returned refund goes to an admin queue. Options: retry the same op, or credit the wallet. A wallet credit is mutually exclusive with any open card refund for that booking, and is marked **non-withdrawable via card refund** (it did not come from a deposit).

### 5.9 Ids, webhooks, reconciliation

**Deterministic request ids** (prefix = router key):

| Object                   | id                                              |
| ------------------------ | ----------------------------------------------- |
| setup intent             | `sss_{cardId}`                                  |
| hold/MIT intent create   | `ssa_{opId}` (also `merchant_order_id`, unique) |
| confirm / capture / void | `ssf_{opId}` / `ssk_{opId}` / `ssv_{opId}`      |
| Pay Now intent           | `sso_{opId}`                                    |
| booking refund           | `ssr_{opId}`                                    |
| consent disable          | `ssd_{opId}`                                    |

Metadata on every intent: `{kind, booking_id, attempt_id, op_id, user_id, card_generation}`.

**Router** (P5):

- `payment_intent.*` with `ssa_/sso_/sss_` → card handlers.
- A **bare Guid** → the existing deposit handler, unchanged.
- `refund.*` with `ssr_` → booking refunds; `{guid}-{n}-{n}` → existing withdrawals.
- `transfer.*` → existing, including legacy bare-Guid ids.
- `payment_consent.*` / `payment_method.*` → card on file.
- `payment_dispute.*` / `fraud.merchant_notified` → disputes.
- Unknown → stored, logged, 200.

`MerchantOrderId` becomes `string`. Setup (`sss_`) and Pay Now (`sso_`) intents set `merchant_order_id` explicitly to their `request_id` so prefix routing never falls back to the deposit handler. The 5-minute timestamp window is enforced only after Phase 0 confirms that redeliveries are freshly signed; otherwise the window is the Airwallex retry span.

**Workers** (zinc `BackgroundService`s, all idempotent):

| Job                         | Every    | Does                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| --------------------------- | -------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Op runner                   | 10 s     | claims due `GatewayOps`; reconciles expired leases before re-sending                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Inbox processor             | 5 s      | processes `WebhookInbox` until done                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| Hold sweep                  | 5 min    | voids holds past reuse window/deadline (Visa 24 h reversal); voids holds whose attempt is gone; resolves `Authorizing` by op state                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| Attempt sweep               | 1 min    | expired leases: no `pay-started` → back to `Pending`; `PayStarted` → `RequireManualIntervention` + alert                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Collection sweep            | 1 min    | `Capturing` > 2 min alert; drives §5.6 steps and `PayDeadline`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| Supplier cancellation sweep | 15 min   | §5.7 step 2                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| Provider journal            | 10 min   | pages Airwallex intents and refunds by `created_at` with a checkpoint + 1 h overlap, catching up after outages. Matches them to ops. **Unmatched objects are quarantined, never auto-voided.** Legacy deposit intents use bare Guids and must never be touched. An intent is voided automatically only with positive provenance: `ssa_` prefix + `kind=booking_hold` metadata + a known booking + a locked disposition check showing the hold is not adopted or collected. Also flags **dashboard refunds** (per captured intent, `ListRefundsByPaymentIntent`), which reserve against P3. |
| Gateway fee sync            | existing | new discovery from `GatewayOps`/refund ops by intent and refund id; dedupe by financial-transaction id; no hard-coded fee estimates mixed into actuals                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| CDC refresh                 | 5 min    | republishes robot demand (P6)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |

Alarms: any op `Unknown` > 30 min; any attempt unknown; any `Capturing` > 2 min; any `PaymentFailed`; any pending supplier cancellation within 6 h of departure.

### 5.10 Standing and exposure caps

`UserPaymentStanding` is **derived** from open reasons, never a single flag that one event can clear. Each reason is a row in `PaymentRiskReasons` (kind, ref, opened, closed, by):

- open `PaymentFailed` → card-restricted;
- open dispute or fraud notice → card-restricted (+ admin review);
- the per-card decline budget is exceeded → card-restricted;
- an admin manual reason.

Checked at purchase **and** at `Buying` (via P6), so in-flight bookings stop too. Admin overrides are audited.

**Exposure caps** (settings, enforced atomically at purchase and again at `Buying`):

| Cap                                                                            | Default |
| ------------------------------------------------------------------------------ | ------- |
| Outstanding card value per user (held + unknown + capturing + unpaid)          | S$150   |
| Per card fingerprint, across accounts                                          | S$150   |
| Live card attempts per user                                                    | 2       |
| New users (no paid card booking yet): active card bookings                     | 2       |
| Card bookings created per user per day                                         | 10      |
| Merchant-wide unpaid exposure (circuit breaker: stop new card attempts, alert) | S$1,000 |
| Card setups per user per day / failures before 24 h lock                       | 3 / 5   |

Exposure is **reserved at txn1** (a held or unknown auth counts in full until it is voided or collected), so funded-but-not-yet-paid attempts count toward the caps. When op-runner, capture or recovery health is bad (error rate, queue age, unknown ops), the circuit breaker:

- stops **new** card attempts;
- stops the txn2 adoption guard from granting Pay permission.

Existing obligations (captures, voids, refunds) keep processing.

### 5.11 Data model and migrations (all additive)

| Table                   | Main columns                                                                                                                                                                                                                                                                    | Notes                                                        |
| ----------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------ |
| `PaymentCustomers`      | `UserId` (unique), `AirwallexCustomerId` (unique)                                                                                                                                                                                                                               |                                                              |
| `SavedCards`            | `Id`, `UserId`, `Purpose`, `Generation`, `ConsentId` (unique), `PaymentMethodId`, `Status` (`Pending`, `VerifiedInactive`, `Active`, `Superseded`, `Disabled`, `Failed`), `Brand`, `Last4`, `ExpMonth`, `ExpYear`, `Fingerprint`, `IssuerCountry`, `ThreeDsOutcome`, timestamps | unique partial index: one `Active` per (`UserId`, `Purpose`) |
| `Bookings` (+cols)      | `PaymentMethod` smallint **default 0 = Wallet**, `KtmbBookingNo`/`KtmbTicketNo` (unique pair, nullable), `OrderId`, `PlanOccurrenceId`                                                                                                                                          | existing rows stay wallet                                    |
| `BookingCardCharges`    | `BookingId` (PK/FK), `SavedCardId`, `CardGeneration`, components in cents, `Total`, `State`, `CollectedByCard`, `CollectedByWallet`, `RefundReserved`, `Refunded`, `PayDeadline`, `xmin`                                                                                        | 1:1                                                          |
| `PaymentAgreements`     | `Id`, `BookingId`/`OrderId`/`PlanId`, `TermsVersion`, `TermsHash`, `CardGeneration`, components, `MaxTotal`, `Trigger`, `WalletFallback`, `AcceptedAt`, `AcceptedIp`                                                                                                            | immutable                                                    |
| `PurchaseAttempts`      | `Id`, `BookingId`, `Generation`, `Status`, `LeaseUntil`, `SeatIssuedAt`, `AuthOpId`, `PayStartedAt`, `Outcome`, `Evidence` (json)                                                                                                                                               | P1                                                           |
| `GatewayOps`            | `Id`, `Kind`, `BookingId`, `AttemptId`, `IntentId`, `RefundId`, `RequestId` (unique), `Params` (json, frozen), `Status`, `ProviderStatus`, `ClaimedBy`, `LeaseUntil`, `FenceToken`, `Attempts`, `NextAt`, `LastError`, timestamps                                               | P4                                                           |
| `CollectionOps`         | `Id`, `BookingId`, `Kind`, `GatewayOpId`, `Amount`, `Status`                                                                                                                                                                                                                    | one open per booking (P2)                                    |
| `CardRefunds`           | `Id`, `BookingId`, `GatewayOpId`, `Amount`, `Destination` (card/wallet), `Reason`, `Status`, `Arn`, timestamps                                                                                                                                                                  | P3                                                           |
| `SupplierCancellations` | `Id`, `BookingId`, `Status`, `KtmbRefundAmount`, `Currency`, `Reason`, `Tries`, timestamps                                                                                                                                                                                      | §5.7                                                         |
| `WebhookInbox`          | `EventId` (PK), `Name`, `ObjectId`, `Body`, `Status`, `Tries`, `ReceivedAt`, `ProcessedAt`, `QuarantineReason`                                                                                                                                                                  | P5; retention 180 days                                       |
| `PaymentDisputes`       | `Id`, `AirwallexDisputeId` (unique), `IntentId`, `BookingId?`, `PaymentId?`, `UserId`, `Amount`, `ReasonCode`, `Stage`, `Status`, `DueAt`, `FeeAmount`, `Outcome`                                                                                                               | deposits and bookings, kept apart by FK                      |
| `PaymentRiskReasons`    | §5.10                                                                                                                                                                                                                                                                           |                                                              |
| `PurchaseRequests`      | `UserId`, `IdempotencyKey`, `Fingerprint`, `Response`, `CreatedAt`                                                                                                                                                                                                              | unique (`UserId`, `IdempotencyKey`)                          |
| `CardPaymentSettings`   | insert-only latest: `CardEnrollmentEnabled`, `CardNewBookingsEnabled`, hold estimates, `HoldReuseWindow`, `BuyMargin`, `AttemptLease`, caps, `NoticeWindow`, `MinCardCharge`                                                                                                    | defaults in code                                             |

**New `TransactionType` values** (appended; zero wallet effect unless stated):

| Value | Type                  | Meaning                 |
| ----- | --------------------- | ----------------------- |
| 16    | `CardBookingOrdered`  | memo                    |
| 17    | `CardBookingReleased` | memo                    |
| 18    | `CardCaptured`        | money                   |
| 19    | `CardRefunded`        | money                   |
| 20    | `CardWalletDebit`     | **real wallet Collect** |
| 21    | `CardWriteOff`        | memo for analytics      |

Migrations: one owner per phase (§11), each with a `Down()` that is only run on an empty card dataset (no destructive rollback with open obligations).

### 5.12 Ledger and analytics

- **Revenue for card bookings = money collected** (`CardCaptured` + `CardWalletDebit` − `CardRefunded`), at the gateway's effective time.
- **Receivable** is computed from balance movements, not booking status:

  - `Owed` = frozen `Total` once the ticket is proven;
  - minus the termination reduction (refundable part) once the supplier confirms;
  - minus collected, minus written off.

  Write-offs are shown separately as losses.

- Every booking-revenue query that uses "`BookingRequest.Amount` of completed bookings" (summary, monthly, terminal, profit/P&L in `BookingAnalysisRepository`) must add `PaymentMethod = Wallet` or use the card tables. One shared SQL view, `booking_revenue`, is the source for all of them.
- Priority-fee P&L: card priority fees are components of `Total`, recognised on collection. Wallet rules stay as they are.
- Gateway fees: actuals from the fee sync only. Estimates are labelled as estimates.
- The user statement shows card rows with a card icon and plain words; wallet balances are untouched.

### 5.13 API

Customer endpoints take identity **from the session**. Every lookup and mutation is scoped by owner inside the same transaction, and every related id (booking, card, passenger, order, plan, intent) is checked for ownership. Admin and machine routes use their own policies (`OnlyAdmin`, `AdminOrTin`) and are audited.

Customer:

- `POST /api/v1/Card/setup`, `GET /api/v1/Card`, `DELETE /api/v1/Card` (→ bound bookings become `PaymentRequired`; holds voided)
- `POST /api/v1/Card/rebind {bookingIds|all}` (explicit confirmation of amounts)
- purchase: +`paymentMethod`, `priority`, `walletFallback`, `Idempotency-Key`
- `POST /api/v1/Booking/{id}/card/confirm` → CIT intent + client secret (used for `PaymentRequired` with authentication needed, and for Pay Now)
- booking responses gain `payment {method, state, total, components, held, collected, refunds[], card {brand,last4}, deadline}`

tin (`AdminOrTin`):

- `POST Booking/buying/{id}` → `200 {attemptId}` | `402 payment_declined` | `409 payment_unresolved|stale_attempt|not_pickable` | `404`
- `GET Booking/attempt/by-claim/{claimId}`, `POST Booking/attempt/{id}/pay-started {ktmbAccount, reservationRef}`, `POST Booking/attempt/{id}/no-ticket {evidence}`
- `buying` takes `{claimId, seatIssuedAt}`
- `complete`, `revert`, `recovering`: + `attemptId` (required for card bookings, optional for wallet)
- `POST Booking/{id}/ktmb-refund` + `attemptId`; new `POST Booking/{id}/ktmb-refund-rejected {reason}`
- `GET Booking/reserve/{slot}?exclude=`; robot demand `GET Booking/robot-counts` (old `counts` unchanged)

Admin:

- card charges list and timeline;
- `retry-op`, `void`, `refund {amount, destination, reason}`, `settle {amount, note}`, `write-off {note}`, `release-ticket`;
- risk reasons (open/close); disputes (list, evidence export: redacted, admin-only, access logged); settings; reconciliation report.

### 5.14 Site UX (argon)

- **Account → Payment methods**: save card (Card Element, 3DS), brand/last4/expiry, replace, remove. Shows the COF agreement text. Server-verified Turnstile.
- **Checkout**: method picker.
  - _Wallet_: balance and balance-after (unchanged).
  - _Card ••4242_: "Nothing is charged now. A few seconds before our robot buys, we place a hold of S$X. We charge it as soon as your ticket is secured. If we don't get your ticket, nothing is charged. If our first try fails we may keep the hold for up to 24 hours to try again."
  - Required checkbox for the card agreement.
  - Optional unticked "If my card fails after my ticket is bought, charge my wallet".
  - Priority toggle (card: included in the total).
- **Booking → Payment panel**, plain status chips:
  - _Not charged yet_
  - _Holding S$X_
  - _Charging…_
  - _Paid S$X (card ••4242)_
  - _Hold released, nothing charged_
  - _Refund sent to your card_
  - _Payment needed: update card_
  - _Payment failed: pay now by <time>_
    The ticket appears after _Paid_.
- **Wallet page**: "On your card" panel (held now, pending card bookings); card rows marked with a card icon.
- New strings in **every** argon locale (en, ms, zh).

### 5.15 Admin tooling (argon admin)

- Card charges: tabs for `Authorizing`, `Capturing`, `PaymentFailed`, `PaymentRequired`, refunds in flight, disputes, unknown attempts. Each booking has a timeline (attempts, ops, webhooks), the §5.13 actions, and Airwallex dashboard links.
- Supplier cancellations queue; quarantined webhooks; reconciliation report; exposure dashboard (current unpaid, circuit-breaker state); settings.
- Every money action needs a note and is audited.

---

## 6. Automated refunds

**Exists (wallet money)**: card-refund withdrawals with planning, gateway idempotency, webhooks, reconcile, ARN backfill, historic reconciliation (§2.3). Users create withdrawals; approval is manual unless `SweepEnabled` (and tin's local switch) are on.

**Airwallex SG**: full/partial/multiple refunds via API, `refund.*` webhooks, S$0.50 per refund, not while disputed, posting time issuer-dependent (§3).

**Card bookings:**

| Situation                                                  | Action                                                             | Automatic?         |
| ---------------------------------------------------------- | ------------------------------------------------------------------ | ------------------ |
| Never collected (cancel, failed buy, duplicate, departure) | void the hold(s)                                                   | yes                |
| Terminated after collection                                | refund ticket − fee, **after KTMB confirms cancellation**          | yes                |
| Admin decision / dispute relief                            | partial/full refund against the refund balance                     | one click, audited |
| Refund failed / returned                                   | retry same op, or wallet credit (non-withdrawable via card refund) | admin              |

**Not recommended now: auto-approving wallet withdrawals.** The existing approval locks one withdrawal, computes the pool, then persists fragments in a separate transaction. Two approvals for the **same wallet** can plan against the same deposit capacity (`Domain/Withdrawal/Service.cs` approve path, `RefundPlanner`). Fix that first: serialise allocation per wallet and include active fragments. Only then consider `SweepEnabled` with per-withdrawal and per-day caps (§13 D12). Card-booking charges stay structurally outside the pool.

---

## 7. Recurring buy ("standing order")

Example: every Mon and Thu, 07:30, JB → Woodlands, passenger Ali, until 31 Mar.

**Model**

- `BookingPlans`: `Id`, `UserId`, `PassengerId`, `Direction`, `Time`, `DaysOfWeek`, `StartDate`, `EndDate` (≤ 6 months), `PaymentMethod`, `Priority`, `MaxPricePerTicket` (the customer's consented ceiling incl. priority and card fee), `WalletFallback`, `Version`, `Status` (`Active | Paused | Ended | Cancelled`).
- `BookingPlanOccurrences`: `PlanId`, `Date`, `PlanVersion`, `BookingId?`, `Status` (`Claimed | Created | Linked | Skipped | Failed`), `Reason`, `OperationKey`. **Unique (`PlanId`, `Date`)**: one booking per plan per date (one passenger per plan; a family = one plan per passenger).
- A card plan has its own `PaymentAgreements` row: trigger = "each date in this plan, when our robot is about to buy", ceiling = `MaxPricePerTicket`. Whether plans must be coded **unscheduled** or **scheduled** MIT is a question for Airwallex (§13 D13). Keep `Purpose` so either works.

**Materialiser** (zinc `BackgroundService`, hourly, Asia/Singapore dates, ordered by plan `CreatedAt`):

1. **Claim** the occurrence row (insert `Claimed` with an operation key) in the same transaction that creates the booking. A crash never leaves a reserved wallet without a booking, or the reverse. CDC is emitted once after commit.
2. Window: dates in `[today, today + PlanHorizonDays]` (default **35**). Bookings then exist before KTMB opens sales (~30 days ahead) and wait in the pre-order queue.
3. Skip if:
   - the passport expires before the date;
   - the train is not in the timetable/schedule;
   - departure is less than 3 h away;
   - the plan is paused or its version changed (re-read under a row lock).
4. **Respect pre-orders**: if the same user already has an active booking for that passenger + slot, link it (`Linked`). The same check runs under a per-(user, passenger, slot) advisory lock that single and bulk purchase also take, so they can't race.
5. Price with the owner's persisted roles. Price over the consented ceiling → `Skipped(price)` + notify.
6. Create through the same domain `Create` (wallet: reserve now; card: `Unfunded`, JIT at buy). Priority is included at creation (card) or via the same transaction (wallet). If the priority fee can't be paid, the booking is created **without** priority and the occurrence records that. The booking is never orphaned.
7. Wallet short → `Failed(balance)`. It is retried each hour until 3 days before departure, then `Skipped`.

**Fairness**: booking `CreatedAt` = materialisation time. The plan page says plainly that a priority plan jumps the normal queue like any priority booking.

**Cancel rules**:

- Pause/resume; skip a date.
- Cancel a plan: no new occurrences. Already-created bookings stay unless the customer ticks "also cancel pending bookings from this plan". Linked bookings (made by hand) are **never** auto-cancelled.
- Editing a plan bumps `Version`. It only affects occurrences not yet created.

**Limits**: 3 active plans per user; shared active-booking cap (default 30); card plans need an `Active` card and card standing; exposure caps (§5.10) apply per booking at purchase and at `Buying`.

**Notifications** (deduplicated per occurrence): plan confirmation; weekly digest; immediate email on `Failed` and price-cap skip; "plan ends in 7 days".

**API**: `POST/GET/PATCH/DELETE /api/v1/Plan`, `POST /api/v1/Plan/{id}/pause|resume`, `POST /api/v1/Plan/{id}/skip/{date}`, `GET /api/v1/Plan/{id}/occurrences`.

---

## 8. Bulk buy

**What**: several dates and/or passengers in one checkout (e.g. 5 dates × 2 passengers).

**Model**: `Orders` (`Id`, `UserId`, `PaymentMethod`, `Total`, `LineCount`, `QuoteId`, `CreatedAt`), `Bookings.OrderId`. Each line is a normal booking.

**Flow**

1. `POST /api/v1/Cost/quote-bulk` returns a **server-signed quote** (HMAC) with an expiry (10 min). It binds owner, ordered line identities (slot, passenger), each line's components, tender and add-ons.
2. `POST /api/v1/Booking/purchase-bulk {quoteId, lines, paymentMethod, walletFallback}` + `Idempotency-Key`:
   - Re-price every line and refuse on any line change, with **per-line** reasons.
   - Validate timing, timetable, passport, duplicate passenger+slot (same advisory lock as §7), caps.
   - Then **one transaction** creates all bookings or none. Wallet: one reserve per booking; the total must fit `Usable`. Card: each booking `Unfunded`, held and captured on its own.
3. No order-time holds for bulk.

**Rules**:

- Max 10 lines.
- Shared active-booking and exposure caps (outstanding card value counts every line).
- Each booking can be cancelled alone.
- **"Cancel all remaining"** is idempotent. It returns per-line results: cancelled, can't cancel (attempt in flight / already bought), already terminal.
- One order confirmation email; per-ticket emails as tickets arrive.

**8.4 Groups**: lines are independent, so the robot may get 2 of 3 seats. "All or nothing" needs tin to buy N seats at once; that is a separate project (§13 D10).

---

## 9. Insurance

Research notes: appendix B. **Not legal advice.** A Singapore lawyer must confirm everything here.

**Findings**

- **Underwriting** insurance needs an MAS licence (Insurance Act 1966). Not an option.
- **Embedded cover via a partner**: the regulatory role is **open**. MAS Notice FAA-N02 covers introducers appointed by licensed or exempt financial advisers. The Insurance Act has its own "insurance intermediary" concept for arranging insurance. Which applies (and what we may say at checkout) depends on the product and the partner. I found **no insurer that clearly covers a short KTM shuttle ticket**.
- **Our own performance promise** ("if we don't get your ticket, you pay nothing") is a narrow commercial commitment about our own service. Covering **outside events** (illness, KTMB cancels the train, missed trip) looks more like insurance.
- **CPFTA guidance** encourages opt-in (or opt-neutral) optional extras, and expects unavoidable fees in the headline price. We will make any add-on **unticked by default as our own product rule**.
- **PDPA**: share only minimum passenger data with any partner, with consent and a data-sharing agreement.
- **KTMB's own add-on**: our code shows KTMB's API has an insurance flag (`isBuyInsurance`, `totalInsuranceAddOnAmount` in `tin/lib/ktmb`; tin always sends `false`). We don't know the insurer, cover, distribution rights or law. Treat it like option (a).

**Options**

| Option                       | What                                                                                        | Risk                                                                                    | Effort       |
| ---------------------------- | ------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------- | ------------ |
| (a) Embedded partner cover   | Cover Genius / bolttech / Igloo / Chubb Studio API                                          | regulatory role open; onboarding; no proven product                                     | High         |
| (b) Own service promise      | free: nothing charged / full refund if we fail to buy; refund destination and timing stated | lowest                                                                                  | Already true |
| (b′) **Flexi option**        | paid add-on: no termination fee if you cancel after we bought                               | needs a product-specific legal view: it waives **our** fee and pays for no outside loss | Small        |
| (c) Skip insurance           | –                                                                                           | none                                                                                    | none         |
| (d) KTMB add-on pass-through | tick `isBuyInsurance` and charge it on                                                      | like (a) + Malaysian law + unknown product                                              | Medium       |

**Recommendation**: **(b) now**: say it plainly and never call it insurance. **(b′) only after a lawyer says yes.** Revisit (a) only if customers ask for illness/cancellation cover. Avoid the words "insurance", "premium", "claim" and "policy" for (b)/(b′).

---

## 10. Security and abuse review

| Threat                                 | Mitigation                                                                                                                                                                                                                                                                                                      |
| -------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Card testing**                       | Logto login + verified email; server-verified Turnstile; per user/IP/device/fingerprint setup limits; 24 h lock after 5 failures; FORCE_3DS; generic errors; Airwallex risk rules/watchlists; alert on verification-failure spikes                                                                              |
| **Stolen cards**                       | 3DS on setup (records the actual outcome; liability shift covers that transaction only, **not** later MITs); exposure caps per user and per card fingerprint across accounts; new-user caps; passport-across-accounts flag; `fraud.merchant_notified` → risk reason + void/cancel un-bought bookings before Pay |
| **Chargebacks**                        | collect only after ticket proof; descriptor "SNATCHERSEAL KTMB"; receipt email at collection; immutable agreement records; dispute ledger (stage, due dates, debits, fees, reversals); a disputed unused ticket is cancelled at KTMB with **no** extra customer refund (the network is already returning money) |
| **Double collection**                  | P2 single collection claim; deterministic request ids; reconciliation + compensating refund                                                                                                                                                                                                                     |
| **Double refund**                      | P3 refund balance under lock; dashboard refunds reserved via reconciliation; booking captures never in the withdrawal pool                                                                                                                                                                                      |
| **Refund while ticket still valid**    | supplier-first termination (§5.7)                                                                                                                                                                                                                                                                               |
| **Lost or duplicate purchase**         | P1 fenced attempts; unknown Pay parks the booking; unique KTMB ticket identity                                                                                                                                                                                                                                  |
| **Capture vs cancel race**             | guarded transitions; ops only from committed state; txn2 re-checks the attempt; superseded auths always voided                                                                                                                                                                                                  |
| **Hold expiry**                        | earliest-deadline rule; reuse window; sweep; late collection via MIT only when allowed, else customer CIT                                                                                                                                                                                                       |
| **MIT misuse**                         | MITs only from attempts/collection ops tied to a booking + agreement; amount ≤ agreed `Total`; decline rules; audit                                                                                                                                                                                             |
| **Orphan holds**                       | op row before call; exact `merchant_order_id`; provider journal; auto-void unmatched                                                                                                                                                                                                                            |
| **Webhook spoof/replay/loss**          | raw-body HMAC, constant-time; durable inbox; state re-read from the API; quarantine unmatched                                                                                                                                                                                                                   |
| **Wallet-fallback abuse**              | explicit per-booking opt-in; only after card collection is closed; exact amount; ticket hidden until paid                                                                                                                                                                                                       |
| **IDOR**                               | session-derived identity; owner-scoped queries in the same transaction; ownership checks on every related id; cross-account tests                                                                                                                                                                               |
| **PCI scope**                          | card data only in Airwallex elements; SAQ type confirmed with Airwallex for the chosen integration; no PAN or CVC in logs                                                                                                                                                                                       |
| **Evidence exports**                   | admin-only, redacted, access-logged                                                                                                                                                                                                                                                                             |
| **Deposit chargebacks (existing gap)** | dispute rows linked to the deposit; record the deficit; risk reason on the account (no card refunds or PayNow withdrawals while open); policy for already-spent balances is §13 D15                                                                                                                             |

---

## 11. Phased build plan (with file ownership)

**Release rule:** Phases 0–3 run **sandbox-only**. Real card bookings need all of these first:

- Phase 3 complete;
- the wallet regression suite green;
- the owner's sign-off on §13.

Flags are split: `CardEnrollmentEnabled` and `CardNewBookingsEnabled` gate **new exposure**. Workers that finish existing obligations always run.

**Shared-contract owner (stream S, one person throughout)** owns:

- `App/Modules/DomainServices.cs` (DI/workers), `MainDbContext.cs` and migration ordering;
- the auth policies;
- the generated SDKs (`tin/lib/zinc/main.go`, `argon/src/lib/api/core/*`, `helium/src/lib/zinc/*`);
- email templates/notifications, the `booking_revenue` view, and feature flags.

Other streams ask S for changes in these files.

| Phase                                   | Stream                                                | Owns                                                                                                                                                                                                                                                                                                 | Depends on              |
| --------------------------------------- | ----------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------- |
| **0 Sandbox proof**                     | 0A                                                    | `zinc/scripts/airwallex-sandbox/*.ts` (bun; sandbox keys from a gitignored file), `docs/design/AIRWALLEX-SANDBOX.md` with recorded runs for: setup approve/challenge/fail/cancel, MIT manual capture, capture, void, expiry, partial capture, refunds, webhooks, redelivery signature, intent lookup | –                       |
| **1 Foundations**                       | 1A Router + inbox + ops journal                       | `App/Modules/Payments/Airwallex/{EventModels,AirwallexEventAdapter,AirwallexWebhookService}.cs`, split `Client.cs` into partial files, new `Domain/GatewayOps/*`, workers                                                                                                                            | S                       |
|                                         | 1B Card on file                                       | `Domain/Card/*`, `App/Modules/Cards/*`, `Client.Consents.cs`                                                                                                                                                                                                                                         | 1A, 0                   |
|                                         | 1C Payment methods page                               | `argon/src/app/account/payment-methods/*`, `src/features/cards/*`, messages (en/ms/zh)                                                                                                                                                                                                               | 1B                      |
| **2 Card bookings (JIT), sandbox**      | 2A Funding refactor (no behaviour change)             | `Domain/Booking/Funding/{IBookingFunding,WalletFunding}.cs`, `Domain/Booking/Service.cs` (**owned by 2A from here on; later streams add behind `IBookingFunding`**)                                                                                                                                  | –                       |
|                                         | 2E Ledger + analytics                                 | `Domain/Transaction/*`, `BookingAnalysisRepository.cs` (`booking_revenue` view via S), `GatewayFeeRepository.cs`, `AirwallexGatewayFeeSource.cs`                                                                                                                                                     | 2A                      |
|                                         | 2B Card funding, attempts, JIT, capture               | `Domain/CardCharge/*`, `Domain/PurchaseAttempt/*`, `App/Modules/CardCharges/*`, `Client.Intents.cs`, `BookingRepository.cs` (P6 predicate, ticket uniqueness), `BookingMapper.cs` + `BookingImageEnricher.cs` (delivery policy)                                                                      | 2A, 2E, 1A, 1B          |
|                                         | 2C tin                                                | `lib/reserver` (`issuedAt`), `lib/buyer/*` (attempt id, pay-started, typed outcomes, exclude list, seat age), `lib/recoverer/*` (attempt id, ticket evidence), `lib/terminator/*` (confirmed/rejected report), `lib/cdc` (robot counts)                                                              | 2B API                  |
|                                         | 2D argon checkout + booking panel + wallet panel      | `src/features/purchase/*`, `src/features/trips/booking-detail.tsx`, `src/features/money/wallet-view.tsx`                                                                                                                                                                                             | 2B API                  |
|                                         | 2F helium refunder                                    | `src/lib/refunder.ts` (unknown attempts → manual)                                                                                                                                                                                                                                                    | 2B API                  |
| **3 Safety-complete**                   | 3A Collection ladder, standing, caps, circuit breaker | `Domain/CardCharge/Collection*.cs`, `Domain/PaymentRisk/*`                                                                                                                                                                                                                                           | 2B                      |
|                                         | 3B Supplier-first termination + refunds               | `Domain/SupplierCancellation/*`, `Domain/CardCharge/Refund*.cs`                                                                                                                                                                                                                                      | 2B, 2C                  |
|                                         | 3C Disputes + fraud                                   | `Domain/Dispute/*`, `App/Modules/Disputes/*`                                                                                                                                                                                                                                                         | 1A                      |
|                                         | 3D Admin pages                                        | `argon/src/app/admin/{card-charges,disputes,payments}/*`                                                                                                                                                                                                                                             | 3A–3C                   |
|                                         | 3E Fault-injection suite                              | `IntTest/Payments/*`                                                                                                                                                                                                                                                                                 | 3A–3B                   |
| **4 Order-time hold (≤4 days)**         | 4A/4B                                                 | `Domain/CardCharge/OrderHold*.cs`; `argon/src/features/purchase/card-confirm.tsx`                                                                                                                                                                                                                    | 3, Phase 0 window proof |
| **5 Bulk**                              | 5A/5B                                                 | `Domain/Order/*`, `App/Modules/Orders/*`, `Cost` bulk quote; `argon/src/features/bulk/*`                                                                                                                                                                                                             | 3                       |
| **6 Recurring + re-bind/method switch** | 6A/6B                                                 | `Domain/Plan/*`, `App/Modules/Plans/*`, worker; `argon/src/app/plans/*`                                                                                                                                                                                                                              | 5A (shared locks/caps)  |
| **7 Flexi**                             | 7A                                                    | Terminate fee rule + add-on component                                                                                                                                                                                                                                                                | lawyer OK               |

Releases are coordinated: zinc first (new fields optional, old tin/argon keep working with card flags off), then tin, then argon. Mixed versions are tested (§12).

Model routing for implementers: money streams (1A, 2B, 3A, 3B) on Sonnet 5.5 or GPT-6.1 Sol (high), each reviewed by GPT-6.2 Sol then Opus; UI on Sonnet 5.5.

---

## 12. Test plan (sandbox only)

**Unit (zinc `UnitTest`)**

- Every booking transition × wallet/card × charge state × attempt state → expected state, ops, ledger rows; all §5.2 invariants.
- Wallet regression: all existing tests pass unchanged after 2A, with the same counts as `main`.
- Money invariants (property tests): card bookings never move wallet balances (except an opted-in debit); per auth `captured + released = authorised`; `refunded + reserved ≤ collected`; at most one open collection op.
- JIT: approve, every decline class, authentication-required, partial approval, `PENDING_REVIEW`, timeout, stale attempt (cancel / refund / park / card removed / priority change between txn1 and txn2), reuse window, deadline.
- Webhook router: legacy deposit/transfer/withdrawal shapes unchanged; new prefixes; unknown → 200; duplicates; out-of-order snapshots; quarantine.

**Integration (`IntTest`, Postgres container, fake Airwallex)**

- Migrations up/down on an empty card dataset.
- Races (parallel tasks):
  - Cancel vs Buying vs Complete;
  - two buyers on one booking;
  - two Pay Now tabs;
  - wallet debit vs capture;
  - prioritize vs Buying;
  - two refunds vs a dashboard refund;
  - withdrawal vs wallet fallback.
- **Fault injection**: kill the process after each provider success and before each local commit, during lease takeover, and around `pay-started`/Pay/Complete. Expect no double collection, no lost obligation, no orphan hold after the sweeps.
- CDC: payment-only change from not-pickable → pickable re-arms a zero-demand slot.
- Mixed versions: old tin/argon against new zinc with card flags off and on.

**Sandbox E2E** (bun scripts, sandbox keys only):

- Every Phase 0 case.
- Decline cards: insufficient funds, do-not-honour, expired, 3DS failure.
- Dispute simulation if the sandbox supports it.

**tin**: buyer/recoverer/terminator tests with a fake zinc covering every typed outcome, seat age, exclude list, and lost responses. The buyer stays mocked (no KTMB).

**argon**: unit tests (method picker, chips, money format, locales) + Playwright with a mocked API (save card, card checkout, payment needed, pay now, refunds).

**Release gate**: wallet top-up (sandbox HPP), purchase, cancel, terminate and withdrawal re-tested end to end locally before card flags turn on for anyone.

---

## 13. Open decisions for the owner

| #   | Decision                                                                      | Recommendation                                                                                                                                                                                                                                                                                                                                                      |
| --- | ----------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| D1  | Hold model                                                                    | **Just-in-time hold** seconds before buying; capture sent right after the ticket is proven.                                                                                                                                                                                                                                                                         |
| D2  | Order-time hold for trips ≤ 4 days away                                       | Later (Phase 4), only after the sandbox proves the window for our account.                                                                                                                                                                                                                                                                                          |
| D3  | Hide the ticket until paid                                                    | **Yes.** Also confirm KTMB doesn't email passengers or allow boarding without our PDF.                                                                                                                                                                                                                                                                              |
| D4  | If payment fails after the ticket is bought                                   | Retry → MIT if allowed → customer pays (3DS) → wallet **only if they opted in** → cancel at KTMB before departure. Restrict **card** use only; wallet bookings stay allowed.                                                                                                                                                                                        |
| D5  | Card fee (≈ S$1.00 on a S$15 ticket)                                          | Setting exists, **S$0 at launch**; ask Airwallex whether surcharging is allowed in SG before charging one.                                                                                                                                                                                                                                                          |
| D6  | Termination refunds of card bookings                                          | Back to the card, **after KTMB confirms**. Wallet credit only by admin.                                                                                                                                                                                                                                                                                             |
| D7  | Force 3DS when saving a card                                                  | **Yes.**                                                                                                                                                                                                                                                                                                                                                            |
| D8  | Exposure caps                                                                 | Defaults in §5.10 (S$150 per user/card, S$1,000 merchant-wide circuit breaker).                                                                                                                                                                                                                                                                                     |
| D9  | Recurring horizon                                                             | **35 days**; fair queue (created at materialisation).                                                                                                                                                                                                                                                                                                               |
| D10 | Bulk / groups                                                                 | Independent bookings; max 10 lines. "All-or-nothing" = later project.                                                                                                                                                                                                                                                                                               |
| D11 | Insurance                                                                     | **No real insurance.** Free promise (b) now; Flexi (b′) after a lawyer confirms. Lawyer questions below.                                                                                                                                                                                                                                                            |
| D12 | Auto-approve wallet withdrawals                                               | **Not yet.** Fix per-wallet allocation first (§6).                                                                                                                                                                                                                                                                                                                  |
| D13 | Accept a small, capped residual loss on card bookings?                        | **Yes, with the §5.10 caps.** If you need zero loss, card-only buying can't promise it; you'd need a prepaid wallet balance as security.                                                                                                                                                                                                                            |
| D14 | Apply attempt fencing + supplier-first termination to **wallet** bookings too | Yes, as a follow-up after cards. It fixes real existing hazards but changes internal wallet flow, so it's your call.                                                                                                                                                                                                                                                |
| D15 | Deposit chargebacks on already-spent wallet money                             | Record the deficit, block withdrawals while open, decide case by case.                                                                                                                                                                                                                                                                                              |
| D16 | Questions for the Airwallex account manager                                   | Real hold window per brand for our MCC; reversal at expiry; MIT soft-decline handling; multiple captures; `merchant_order_id` lookup; redelivery signatures; scheme coding for JIT and plans (unscheduled vs scheduled); Visa decline-notice duties; surcharging in SG; network-fee pass-through; Account Updater fee; refund time limit; MDR on refunds; SAQ type. |

**Lawyer questions (D11):**

1. Is a paid "refund if we fail" or "no termination fee" add-on outside "insurance business" (Insurance Act)?
2. Would adding cover for train cancellation or illness make it insurance?
3. For embedded cover: which role are we in (introducer under FAA/FAR, insurance intermediary, or neither), and what may the checkout say?
4. What remuneration disclosure is needed?
5. CPFTA wording and refund terms.
6. PDPA consent and a data-sharing agreement with an insurer.
7. Any Malaysian (BNM) issue for a Malaysian rail journey sold to SG residents?
8. Would ticking KTMB's own insurance add-on for customers be a regulated arranging activity?

---

## 14. Review log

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
- https://www.airwallex.com/docs/api/payments/payment_intents/increment_authorization
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/place-a-hold-on-a-payment-method
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/cancellations
- https://www.airwallex.com/docs/payments/payment-operations/manage-payments/refunds
- https://www.airwallex.com/docs/api/payments/refunds
- https://www.airwallex.com/docs/payments/reference/payment-statuses
- https://www.airwallex.com/docs/payments/reference/payments-webhooks
- https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview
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
