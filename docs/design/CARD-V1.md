# Card V1: pay by saved card, charged only when we have your seat

Status: **build plan, no code yet** · Date: 2026-12-14 · **Revision 3**: final owner decisions (§12). **No cart**: replaced by a multi-trip booking form (§2.4a, §6.3). **PayNow dropped completely.**
Parent design: [`PAYMENTS-V2.md`](./PAYMENTS-V2.md) (rev 3). This file is the **small first version** the owner asked for. Where the two disagree, **this file wins for V1**. Everything in PAYMENTS-V2 that is not listed here is **out of V1** (including PAYMENTS-V2's `PayNowMode` and PayNow fallback).

Safety (FORK-CONTEXT): Airwallex **sandbox or the fake server only**. No live keys. No real KTMB reserve or buy. No cloud.

---

## 0. The whole thing in one screen

1. **Card only for customers.** Wallet top-up, withdrawal and paying from the wallet are **hidden behind flags** (code kept, flags off).
2. **Save a card once, with 3DS.** Airwallex customer + payment consent (`next_triggered_by=merchant`, `merchant_trigger_reason=unscheduled`).
3. **Multi-trip booking form, no cart.** On one booking form the customer picks **several trips in one go** (several dates and/or times, and several passengers), **up to 10 lines**, then clicks **Book** once. The **first** booking saves the card with 3DS; later bookings are **one click** with the saved card. **Booking charges nothing.** Each line becomes **its own independent booking** in the queue (`Pending`), exactly like a single booking today. The form says: **"NOT a group buy: each ticket is secured separately; you only pay for each ticket when it is secured."** (52% of BunnyBooker booking sittings already have 2+ trips.)
4. **Per seat:**
   1. tin reserves a seat at KTMB (KTMB holds it for an unknown few minutes, §4.3);
   2. tin asks zinc for the next booking and calls `POST Booking/buying/{id}`;
   3. for a card booking, zinc **authorises** the saved card (merchant-initiated, `auto_capture:false`) **inside that call**;
   4. approved → `Buying` → tin buys the ticket (KTMB `Pay` happens only after this);
   5. ticket bought → `complete` → zinc **captures**;
   6. buy fails → zinc **voids**;
   7. capture refused after the ticket was bought (rare) → **deliver the ticket anyway**, then chase payment (D4).
5. **Declined:** the seat goes to the **next booking in the queue** for that slot. The card is marked **invalid**. The customer gets an email with an **"I have updated my card"** button (signed token + one Confirm click, no login; D3; usable **once per card**, D2) and a link to the manage-card page. **All** their waiting card bookings stay queued (keep their place) but are **skipped** until they save a new card or press the button.
6. **Refund:** a bought ticket that the customer cancels (terminates) is cancelled at KTMB by tin, and **after KTMB confirms**, zinc refunds **total − termination fee** to the card through the Airwallex refund API (D6). A still-queued card booking that is cancelled was never charged, so **nothing is refunded** (D7). Card fee to the customer: **S$0** (D5).

**Card only (D8):** PayNow is dropped completely: **no PayNow pay-in and no PayNow payouts**. Wallet top-up and withdrawal (the only places PayNow lives today) are hidden behind the WP3 flags.

**Out of V1:** a cart / basket (owner said no), PayNow, bulk buy across many dates by pattern, recurring plans, insurance/Flexi, hold at checkout, group "all seats or nothing", disputes tooling, trust tiers/strikes/circuit breakers, seat registry (`KtmbSeats`), purchase attempts/permits, the ops journal, and the webhook inbox. See §11 for what we keep as a hook.

---

## 1. States (V1)

**Booking status stays the existing `BookStatus`** (`Domain/Booking/Model.cs:9`). We add no new booking status. Card progress is a separate **charge** row.

**Card (`SavedCards.Status`):**

| Status    | Meaning                                          | Card bookings pickable? |
| --------- | ------------------------------------------------ | ----------------------- |
| `Pending` | setup started, 3DS not finished                  | –                       |
| `Active`  | verified, usable                                 | **yes**                 |
| `Invalid` | last authorisation was declined                  | **no** (skipped)        |
| `Removed` | customer removed it, or a newer card replaced it | no                      |
| `Failed`  | setup failed or 3DS failed                       | –                       |

One **current** card per user: a unique partial index on `UserId` where `Status IN (Active, Invalid)`.

**Charge (`CardCharges.State`), one row per authorisation attempt:**

```mermaid
stateDiagram-v2
  [*] --> Authorizing: buying/{id} (card booking)
  Authorizing --> Authorized: REQUIRES_CAPTURE, full amount
  Authorizing --> Declined: issuer/Airwallex said no
  Authorizing --> Unknown: timeout / 5xx / unclear
  Unknown --> Voided: reconcile worker GET → cancel if authorised
  Unknown --> Declined: reconcile worker GET → failed
  Authorized --> Capturing: complete/{id}
  Capturing --> Captured: capture OK
  Capturing --> CaptureFailed: capture refused (rare → admin alert)
  Authorized --> Voided: revert / recover-revert / duplicate / refund / cancel
  Captured --> Refunded: KTMB confirmed cancellation → refund settled
```

**Pickable rule (one predicate, used by `Reserve` and the demand `Count`):**

- wallet booking: `Pending` (unchanged);
- card booking: `Pending` **and** the user's current card is `Active` **and** the booking has no charge in `Authorizing | Unknown | Authorized`.

**What the customer sees** (derived, no extra column):

| Booking + card + charge                | Chip                                   |
| -------------------------------------- | -------------------------------------- |
| `Pending`, card `Active`               | Waiting · **not charged yet**          |
| `Pending`, card `Invalid` or `Removed` | **Paused · update your card**          |
| `Buying`                               | Seat found · buying your ticket        |
| `Completed`, charge `Captured`         | Paid S$X · card ••4242                 |
| `Cancelled` / `Refunded` / `Duplicate` | Not charged                            |
| `Terminated`, refund pending / settled | Refund pending / Refund sent to ••4242 |

---

## 2. zinc changes

All paths below are in `AtomiCloud/snatcherseal.zinc` on `main` (283f1ad).

### 2.1 Webhook router fix (do this first, it is a live trap)

Today:

- `EventModels.cs:64-65`: `merchant_order_id` is typed `Guid`. Any event whose `merchant_order_id` is not a Guid (our new `ssa_…` ids, or any dashboard object) **fails model binding** in `PaymentController.Webhook(AirwallexEvent evt)` (`PaymentController.cs:143-144`). That returns 400, so Airwallex retries for about 3 days.
- `AirwallexWebhookService.cs:39-42` sends every non-`transfer`/non-`refund` event to `ProcessPayment`, which runs `Guid.Parse(evt.Data.Object.RequestId)` (`AirwallexEventAdapter.cs:22`). A `payment_consent.*` event or an `ssa_` intent **throws**.
- `refund.*` with a non-withdrawal id is already acknowledged and ignored (`AirwallexEventAdapter.cs:60-70`). Card refunds need a branch **before** that.

Change:

1. `EventModels.cs:65`: `public string MerchantOrderId` (string, default `""`).
2. `AirwallexEventAdapter.cs:22`: `Guid.TryParse`. Return `null` id on failure; never throw.
3. Replace the ternary at `AirwallexWebhookService.cs:39-42` with a router:

| Event                      | Id test (`data.object.request_id`)    | Handler                            |
| -------------------------- | ------------------------------------- | ---------------------------------- |
| `transfer.*`               | any                                   | existing `ProcessTransfer`         |
| `refund.*`                 | starts `ssr_`                         | **new** card refund handler (§2.6) |
| `refund.*`                 | other                                 | existing `ProcessRefund`           |
| `payment_intent.*`         | bare Guid                             | existing deposit `ProcessPayment`  |
| `payment_intent.*`         | starts `ssa_`                         | **new** card charge handler (§2.5) |
| `payment_consent.*`        | consent id matches a `SavedCards` row | **new** card handler (§2.3)        |
| anything else, or no match | –                                     | log at Info, **return 200**        |

4. Every new handler is **idempotent by state guard** (e.g. "only `Authorizing → Authorized`") and **re-reads the object from Airwallex** (`GET`) before acting. It never trusts the webhook body alone.
5. Tests: legacy deposit / transfer / withdrawal-refund shapes give the same result as today; `ssa_`, `ssr_`, consent, unknown, and a non-Guid `merchant_order_id` all return 200.

### 2.2 Flags

Add to `App/StartUp/Options/PaymentOption.cs:5-10` (and `App/Config/settings.yaml:203`, `App/Config/schema.json`):

```yaml
Payment:
  Card:
    Enabled: true # card setup + card checkout
    AuthTimeoutSeconds: 10 # whole create+confirm inside buying/{id}
    ReactivationsPerCard: 1 # times the "I have updated my card" button may revive the same card after a decline
  Wallet:
    TopUpEnabled: false # POST Payment/{walletId}  (PaymentController.cs:123)
    WithdrawalEnabled: false # POST Withdrawal/{userId} (WithdrawalController.cs:222)
    PurchaseEnabled: false # paymentMethod=wallet on purchase, for non-admins
```

- When a flag is off, the endpoint returns **404** (`Feature disabled`), even for direct API calls. Admin wallet tools stay.
- New anonymous `GET /api/v1/Payment/features` → `{cardEnabled, walletTopUp, walletWithdrawal, walletPurchase}` for argon.
- Wallet code, tables and workers are untouched.
- **No PayNow flag is needed.** PayNow pay-in exists only inside wallet top-up, and PayNow payouts only inside withdrawal (`ReqModels.cs:20-22`), so `TopUpEnabled=false` and `WithdrawalEnabled=false` already switch PayNow off for customers. **The final decisions do not change WP3**; the flag set above stands as the implementer is building it. (The 10-line limit is a `Booking:*` option owned by WP12, not a `Payment:*` flag.)

### 2.3 Card on file

**Tables (one migration, all additive):**

| Table              | Columns                                                                                                                                                                                                                       |
| ------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `PaymentCustomers` | `UserId` (PK, FK Users), `AirwallexCustomerId` (unique), `CreatedAt`                                                                                                                                                          |
| `SavedCards`       | `Id`, `UserId`, `Status`, `ConsentId` (unique, nullable until verified), `PaymentMethodId`, `Brand`, `Last4`, `ExpMonth`, `ExpYear`, `ThreeDsResult`, `InvalidReason`, `InvalidAt`, `Reactivations`, `CreatedAt`, `UpdatedAt` |

**Airwallex client** (new partial `App/Modules/Payments/Airwallex/Client.Cards.cs`, next to `Client.cs`). Copy the proven calls from `alcohol.zinc/App/Modules/Payment/Airwallex/Client.cs`:

- customers list/create (`:16`, `:52`), customer client secret (`:88`);
- create intent (`:158`), confirm with consent (`:229`, request model `ReqModels.cs:32-70`, but **`auto_capture:false`** for us);
- disable consent (`:275`).

New in our client: `POST api/v1/pa/payment_intents/{id}/capture`, `POST api/v1/pa/payment_intents/{id}/cancel`, `GET api/v1/pa/payment_consents/{id}`. Refunds reuse `CreateRefund` (`Client.cs:101`).

**Endpoints** (`App/Modules/Cards/API/V1/CardController.cs`, identity from the session, owner-scoped):

| Endpoint                                     | Does                                                                                                                                                                                                                                                                                       |
| -------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `GET /api/v1/Card`                           | current card `{brand, last4, expMonth, expYear, status, invalidReason}` or 404                                                                                                                                                                                                             |
| `POST /api/v1/Card/setup`                    | get-or-create the Airwallex customer (`merchant_customer_id` = Logto `sub`), insert `SavedCards(Pending)`, return `{setupId, customerId, clientSecret, currency:"SGD"}` for the browser element. One live setup per user (older `Pending` rows → `Failed`). Max 5 setups per user per day. |
| `POST /api/v1/Card/setup/{setupId}/complete` | zinc `GET`s the consent from Airwallex. Only `VERIFIED` (with a 3DS result) activates. In one transaction: new card `Active`, old current card `Removed`, old consent disabled after commit. The `payment_consent.verified` webhook runs the same code (whichever arrives first wins).     |
| `DELETE /api/v1/Card`                        | current card → `Removed`, disable consent at Airwallex. Card bookings stay `Pending` but are skipped.                                                                                                                                                                                      |
| `POST /api/v1/Card/reactivate {token?}`      | the **"I have updated my card"** button. `Invalid → Active` if `Reactivations < ReactivationsPerCard`; else 409 "please add a new card". Works logged in, or anonymously with the signed email token (§2.7).                                                                               |

Saving a **new** card always makes it `Active` and clears the pause for all of that user's card bookings (they are bound to "the user's current card", not to one card id).

### 2.4 Card bookings (one booking row = one passenger on one train)

- `Bookings` + `PaymentMethod` (`byte`, **default 0 = Wallet**, so old rows are unchanged) and nullable `SubmissionId` (§2.4a). Add both to `App/Modules/Bookings/Data/BookingData.cs:47`.
- **Card fee: S$0** (D5). The card total is exactly the booking price (+ priority fee if chosen); no surcharge line.
- `Service.Create` (`Domain/Booking/Service.cs:69-103`): for card, **skip** `walletRepo.BookStart` (`:96`). Still write a transaction row so the `Booking.TransactionId` FK holds: new `TransactionType.CardBookingRequest = 16` (append after `PriorityFee = 15`, `Domain/Transaction/Model.cs:79`), amount = price, **no wallet balance change**.
- Priority: the priority fee is **part of the card total**, charged at seat time. No wallet `Collect` for card bookings (`Service.Prioritize`, `:1483`, the `Collect` at `:1542`).
- Analytics: `BookingAnalysisRepository.cs` counts revenue from `BookingRequest`. Add `CardBookingRequest` where the booking is `Completed` and its charge is `Captured` (small change, same PR as §2.5).
- The old single-trip `POST /api/v1/Booking/{userId}/purchase` (`BookingController.cs:728`) **stays** for admin and old clients, gated by `Wallet.PurchaseEnabled` (WP 3). argon stops calling it; customers book only through the multi-trip form (§2.4a), which also covers the 1-line case.

### 2.4a Multi-trip booking submit (no cart)

**No cart.** The owner rejected a cart. The booking form holds its lines **in the page only** (React state, never `localStorage`, because lines hold passport numbers) and sends them **all at once** when the customer clicks **Book**. There is no `CartLines` table and no `/Cart` endpoints.

**One line = one passenger on one train.** Two passengers on the same train = two lines. Several dates/times = several lines. Max **10 lines** per submit.

**Table (same migration as §2.5), only for idempotency and audit:**

| Table                | Columns                                                                                                                                            |
| -------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------- |
| `BookingSubmissions` | `Id`, `UserId`, `IdempotencyKey`, `LineCount`, `QuotedTotal`, `SavedCardId`, `Response` (jsonb), `CreatedAt`. Unique (`UserId`, `IdempotencyKey`). |

`Bookings.SubmissionId` (nullable) points at it. It is **not** a group: nothing ever acts on all bookings of a submission together.

**Endpoints** (on the existing `BookingController`, same guard as `purchase`, `BookingController.cs:728`):

| Endpoint                                     | Does                                                                                                                                                                                                                                                                                                                                         |
| -------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `POST /api/v1/Booking/{userId}/quote-lines`  | body `{lines: [{date, time, direction, passenger, priority}]}` (1-10). Returns a **fresh quote** per line (price breakdown, priority fee) + per-line problems (`past_cutoff`, `not_running`, `duplicate_line`, `already_booked`, `card_expires_before_trip`, `priority_full`) + the sum. Creates nothing. The form calls it as lines change. |
| `POST /api/v1/Booking/{userId}/submit-lines` | header `Idempotency-Key`; body `{lines: [{date, time, direction, passenger, priority, expectedCost}], expectedTotal}` (what the customer saw). Creates the N bookings (below).                                                                                                                                                               |

**Submit (`Domain/Booking/SubmitService.cs`, `Submit`), all-or-none, one transaction:**

1. Idempotency: the same key + same body → return the stored `Response`. The same key + different body → 409.
2. 1-10 lines, else 400 `too_many_lines`. `Booking:MaxLinesPerSubmit: 10` is a **Booking** option (not under `Payment:*`, so WP3 is untouched).
3. The current card must be `Active` → else 422 `card_required` (argon runs the save-card step first, §6.3).
4. Per line, with the same code as today's `Purchase` (`BookingController.cs:734-800`):
   - timing and timetable;
   - pricing with the target user's roles + `BookingPriceQuote.Validate` against `expectedCost`;
   - **the same passenger is not twice on the same train**: not twice inside this submit (`duplicate_line`), and no active booking already exists for that passport on that train (`already_booked`; new check; KTMB refuses a second ticket per passport per train anyway);
   - **the card does not expire before the trip** (travel month after the card's expiry → `card_expires_before_trip`).
5. **Any line fails → nothing is created.** Return 422 with per-line reasons (by line index) so the form highlights that line.
6. Create every line with `Service.Create` (card path) inside one outer `transaction.Start`. `TransactionManager` uses `TransactionScope(Required)` (`App/Modules/System/TransactionManager.cs:11-15`), so the inner `Start` joins the outer one and any failure rolls back all lines. Split `Create` into a core without its `cdcRepository.Add("create")` (`Service.cs:103`), so the submit fires **one** CDC event after the outer commit.
7. Priority lines: take `pg_advisory_xact_lock` per slot, then count existing priority bookings (`CountSlotPriority`, `BookingRepository.cs:552`) **plus the incoming priority lines** against the cap. Over the cap → that line fails with `priority_full` (the whole submit is refused; the customer can untick priority).
8. Write `BookingSubmissions`, set `Bookings.SubmissionId`, store the response. Commit.
9. After commit: one CDC event, and one "bookings received" email listing the trips (§7).

**After the submit, the bookings are fully independent.** Each is reserved, authorised, captured, voided, cancelled and refunded on its own (§2.5-2.6). Some may be bought and others not.

**Copy rule:** every API response and email about a submit says "**N separate bookings**", never "your booking of N seats". A decline **pauses all** of the user's waiting card bookings (§0 step 5), and the form text warns about it (§6.3).

### 2.5 Authorise in `buying`, capture in `complete`, void on failure

**Table `CardCharges`:** `Id`, `BookingId` (FK), `SavedCardId`, `UserId`, `Amount` (decimal SGD, the booking's frozen total), `IntentId` (unique), `State`, `DeclineCode`, `DeclineMessage`, `CapturedAmount`, `CreatedAt`, `UpdatedAt`, `xmin` (concurrency token).

- Unique partial index: at most one row per `BookingId` in `Authorizing | Unknown | Authorized | Capturing | Captured`.
- `request_id` = `merchant_order_id` = `ssa_{chargeId}` on the intent. Capture uses `ssk_{chargeId}`; cancel uses `ssv_{chargeId}`.
- Metadata: `{kind:"seat_auth", booking_id, user_id, charge_id}`.

**`Reserve` and demand count** use the §1 pickable rule:

- `BookingRepository.Reserve` (`App/Modules/Bookings/Data/BookingRepository.cs:506-538`): add the card predicate to the `Where`. Ordering is unchanged, so a paused booking keeps its place.
- `BookingRepository.Count` (`:792-806`): the same predicate, so paused card bookings do not make tin reserve seats.
- `QueuePosition` (`:137`) keeps counting everyone ahead, as today.

**`Service.Buying`** (`Domain/Booking/Service.cs:133-160`, endpoint `BookingController.cs:682`). Wallet path unchanged. For a card booking:

1. **txn1** (short): the guard as today (`Pending`, no `BookingNumber`) + card `Active` + no open charge → insert `CardCharges(Authorizing)`. Commit.
2. **Outside any transaction**, within `AuthTimeoutSeconds`: create intent (`customer_id`, `amount`, `SGD`, `merchant_order_id=ssa_…`), then confirm with `payment_consent_id`, `payment_method_options.card.auto_capture=false`.
3. **txn2**, depending on the result:

| Airwallex result                                                   | Charge                                       | Booking         | Card            | Reply to tin                |
| ------------------------------------------------------------------ | -------------------------------------------- | --------------- | --------------- | --------------------------- |
| `REQUIRES_CAPTURE`, amount = total, booking still `Pending`        | `Authorized`                                 | → `Buying`      | –               | **200** (as today)          |
| `REQUIRES_CAPTURE` but the booking changed meanwhile (cancelled)   | void → `Voided`                              | as is           | –               | **409** `stale`             |
| declined / `REQUIRES_CUSTOMER_ACTION` / `PENDING_REVIEW` / partial | `Declined` (void if anything was authorised) | stays `Pending` | → **`Invalid`** | **402** `card_declined`     |
| timeout / 5xx / unclear                                            | `Unknown`                                    | stays `Pending` | unchanged       | **409** `card_auth_unknown` |

4. After a commit with `Declined`: send the **card-declined email** once per decline (§2.7).
5. `Unknown` is closed by the worker (§2.8). The booking is not pickable until then, so it cannot be double-authorised.

**`Service.Complete`** (`:560-660`): for a card booking, skip `walletRepo.BookEnd` (`:603`) and write `CardCharge → Capturing` in the same transaction. After commit, call capture (`ssk_`). Success → `Captured`. Unknown → the worker retries. Refused → `CaptureFailed` + admin alert. **The ticket is still delivered** (booking stays `Completed`, completed email sent as normal) and the admin **chases payment** by hand from the `CaptureFailed` list (§2.9) (D4).

**Void** (`POST payment_intents/{id}/cancel`, `ssv_`), after commit, whenever a card booking with an `Authorized` charge leaves `Buying`/`Recovering` **without** a ticket:

- `Revert` (`:186`, used by tin's `revert` and helium's reverter);
- `RecoverRevert` (`:243`);
- `ExpireRecovery` (`:309`);
- `Duplicate` (`:960`);
- `Refund` (`:1162`, helium's departure refunder);
- `Cancel` (`:876`) on `RequireManualIntervention`.

`Recovering` **keeps** the authorisation (the recoverer may still find the ticket and call `complete`).

**Wallet side effects:** `Cancel`, `Duplicate` and `Refund` today move wallet money (`Revert` is status-only) (`BookEnd(revert)` at `:912`, `:1009`, `:1192` + priority fee back at `:1267`). For card bookings, skip those wallet moves and just set the status (+ void if authorised). Use one helper, `IsCard(b)`, in each method.

### 2.6 Refund to card after KTMB confirms

- **Rule (D6, D7):** cancelling a **bought** ticket refunds **total − termination fee** to the card. Cancelling a **still-queued** card booking refunds **nothing**, because it was never charged (`Cancel` only voids an open authorisation, if any; §2.5).
- `Service.Terminate` (`:1058-1160`), card booking: **no** `walletRepo.Deposit` (`:1116`). Set `Terminated`, record the refund due (`total − termination fee`, the same fee rule as wallet), and push to tin's terminator as today.
- KTMB confirmation already reaches zinc: tin's terminator calls `POST Booking/{id}/ktmb-refund` after KTMB refunds (`tin/lib/terminator/terminator.go:139`, `:208-213`), which lands in `Service.RecordKtmbRefund` (`Domain/Booking/Service.cs:728`). For a card booking, that call also creates the Airwallex refund.
- **Table `CardRefunds`:** `Id`, `CardChargeId`, `BookingId`, `Amount`, `RequestId` (`ssr_{id}`, unique), `AirwallexRefundId`, `Status` (`Requested | Accepted | Settled | Failed`), `Arn`, `CreatedAt`, `UpdatedAt`. One refund per booking (unique `BookingId`).
- Create it with `CreateRefund` (`Client.cs:101`) against `CardCharges.IntentId`. `refund.*` webhooks with `ssr_` update it (§2.1).
- `Failed` → admin alert. The admin retries the refund, or refunds by hand.
- If tin's terminator never reports (KTMB refused), nothing is refunded and the admin sees `Terminated` with no `KtmbRefundAmount`. That is today's `ktmb-refund/missing` list (`BookingController.cs:543`).

### 2.7 Card-declined email + "I have updated my card"

- **Template:** `App/Templates/Email/emails/card-declined.tsx` (react-email, like `booking-cancelled.tsx`). Built to `templates/card-declined.html` and loaded by `EmailRenderer` (`App/StartUp/Email/EmailRenderer.cs:20`).
- **Type:** add `CardDeclined` to `BookingEmailNotificationType` (`Domain/Booking/BookingEmailNotification.cs:5-13`). It is **always sent** (transactional, like `Completed`; `BookingEmailPolicy.cs:9-10`). Add `NotifyCardDeclined(Booking, SavedCard)` to `IBookingNotificationService` (`IBookingNotificationService.cs:10-18`).
- **Content:**
  - Subject: "Your card was declined: your SnatcherSeal booking is paused".
  - Body: "We found a seat for your {time} {from} → {to} train on {date}, but your card ••{last4} was declined, so we could not buy it. Your booking is paused and keeps its place in the queue. Nothing was charged."
  - Button 1, **"I have updated my card"**: `{SiteUrl}/card/updated?t={token}`.
  - Link 2, "Manage your card": `{SiteUrl}/payment-methods`.
- **Token:** HMAC-SHA256 over `(userId, cardId, invalidAt)` with a new secret `Payment:Card:EmailTokenKey`, valid 14 days. It works only while that card is still `Invalid` at that `invalidAt`, so it is single-use. **No login needed** (D3).
- **Once per card (D2):** after one reactivation, a second decline on the same card sends the email **without** the "I have updated my card" button (only "Add a new card" → manage-card page), and `reactivate` returns 409.
- **The link must not change anything on GET**, because email scanners pre-open links. The argon landing page shows the card and a **Confirm** button that POSTs.
- **Throttle:** at most one declined email per user per 6 h (there may be several bookings).

### 2.8 Worker

One `BackgroundService`, `CardChargeWorker`, runs every 30 s. Register it like `App/Modules/Payments/GatewayFeeSyncWorker.cs`. It is idempotent:

- **`Unknown`** older than 30 s → `GET` the intent by id. If no id was saved, list by `merchant_order_id`.
  - Authorised → cancel → `Voided`.
  - Failed → `Declined`. Do not mark the card invalid; it was our timeout.
  - Still unclear → retry next tick. Alert after 30 min.
- **`Capturing`** older than 1 min → retry the capture with the same `ssk_` id. Alert after 10 min.
- **`Authorized`** older than 30 min while the booking is not `Buying`/`Recovering` → cancel (safety net for a lost void).
- **`CardRefunds` `Requested`** older than 1 h → `GetRefund` (`Client.cs:183`) and update.

### 2.9 zinc endpoint summary

| Who      | New or changed                                                                                                                                  |
| -------- | ----------------------------------------------------------------------------------------------------------------------------------------------- |
| customer | `GET/DELETE /Card`, `POST /Card/setup`, `POST /Card/setup/{id}/complete`, `POST /Card/reactivate`, `GET /Payment/features`                      |
| customer | `POST /Booking/{userId}/quote-lines`, `POST /Booking/{userId}/submit-lines` (§2.4a); old `purchase` kept for admin only                         |
| customer | `BookingRes` + `payment {method, chargeState, amount, card {brand,last4}, refund {status, amount}}`                                             |
| tin      | `POST buying/{id}`: **402 `card_declined`**, **409 `card_auth_unknown` / `stale`** (new codes); `complete`, `revert` etc. unchanged in shape    |
| webhook  | router (§2.1)                                                                                                                                   |
| admin    | `GET /Card/charges?state=` (list `Unknown`, `CaptureFailed`, refunds `Failed`), `POST /Card/charges/{id}/void`, `POST /Card/refunds/{id}/retry` |

---

## 3. Fake Airwallex for local tests

New: `zinc/scripts/fake-airwallex/server.ts` (bun, no deps). Point `Payment:Airwallex:BaseAddress` at it in `App/Config/settings.local.yaml`.

- **Implements:**
  - `POST /api/v1/authentication/login`;
  - `pa/customers` (create, list), `pa/customers/{id}/generate_client_secret`;
  - `pa/payment_consents/{id}` (get, disable);
  - `pa/payment_intents` (create, confirm, capture, cancel, get);
  - `pa/refunds` (create, get, list).
- **Outcomes by card last4** (set when the fake card is saved):

| last4  | Behaviour                                            |
| ------ | ---------------------------------------------------- |
| `4242` | approve; capture and refund succeed                  |
| `0002` | confirm → declined (`do_not_honor`)                  |
| `9995` | confirm → declined (`insufficient_funds`)            |
| `3220` | confirm → `REQUIRES_CUSTOMER_ACTION` (soft decline)  |
| `0119` | confirm sleeps 15 s (forces our timeout → `Unknown`) |
| `0341` | capture refused                                      |

- **Test hooks:**
  - `POST /_fake/cards {customerId, last4}` creates a `VERIFIED` consent (stands in for the browser 3DS step);
  - `POST /_fake/webhook {name, objectId}` sends a correctly signed webhook (`x-timestamp`, `x-signature` HMAC with the `WebhookKey`) to zinc;
  - `GET /_fake/log` returns every call, for test assertions.
- **Used by:** the zinc `IntTest` project, the local tilt stack, and argon's dev mode (§6).
- **Unit tests** keep the in-process `StubHandler` pattern (`UnitTest/Withdrawals/AirwallexRefundListingTests.cs:18-45`).

---

## 4. tin changes

Repo `AtomiCloud/snatcherseal.tin`. Dry-run and mocks only.

### 4.1 Where the calls go

`lib/buyer/client.go` `buy()` (`:187-285`) today:

1. `GET Booking/reserve/{slot}` (`:189`);
2. 404 → release (`:196-204`);
3. `POST Booking/buying/{id}` (`:220`);
4. `c.buyer.Buy(...)` (`:248`): KTMB `BookStart` (`buyer.go:43`) → `SetPassenger` (`:69`) → **`Pay` (`:113`)** → `Complete` (`:135`) → `PrintTicket` (`:161`);
5. `complete/{id}` (`:276`).

**Authorise:** zinc does it **inside step 3**. tin makes no Airwallex call and holds no card data. `Pay` (`buyer.go:113`) is only reached after `buying` returned 200, so **we never pay KTMB before the card is authorised**.

**Capture:** zinc does it inside `complete/{id}` (step 5). No tin change.

**Void:** zinc does it inside `revert/{id}` (tin's `revert()`, `client.go:350`), `recover-revert` and `duplicate`. No tin change.

### 4.2 Hand-off to the next booking (the only real tin change)

Wrap steps 1-3 (`client.go:189-237`) in a loop:

```go
deadline := popTime.Add(cfg.CardOfferBudget) // default 30s
for offer := 0; ; offer++ {
    data, status := getReserve(slot)                 // :189
    if status == 404 { return release() }            // :196 (unchanged)
    code := postBuying(data.Id)                      // :220
    if code == 200 { break }                         // → Buy() as today
    if code == 402 || code == 409 {                  // card_declined / card_auth_unknown / stale
        metrics.CardOfferFailed(code)
        if offer+1 >= cfg.MaxCardOffersPerSeat || time.Now().After(deadline) {
            return release()                         // nobody else could use it in time
        }
        continue                                     // zinc no longer returns that booking
    }
    return release()                                 // any other non-200: release (fix, see below)
}
```

- zinc's `Reserve` skips the declined booking (card `Invalid`) and the unknown one (open charge), so the next `GET reserve` returns **the next booking in the queue** for that slot. tin needs no exclude list.
- Settings in `config/app/settings.yaml` under `buyer:`: `maxCardOffersPerSeat: 3`, `cardOfferBudgetSeconds: 30`.
- **Existing bug fixed in passing:** a non-200 from `buying` (`client.go:227-231`) returns an error **without releasing** the seat. The item was already popped, so the seat just sits until KTMB expires it. V1 releases it.
- **Wallet bookings never see 402/409**, so the wallet path is byte-for-byte the same.

### 4.3 How long KTMB holds a reserved seat: **not known**

Searched tin code and docs:

- tin never reads or sets a hold time. The reserver pushes the `ReserveDto` with **no timestamp** (`ReserveDto`, `lib/reserver/reserver.go:47-54`). The buyer starts `BookStart` whenever it pops the item.
- KTMB returns `bookingExpiryDateTime` and `bookingExpiryTimeSpan` on `BookStart`/`SetPassenger` (`lib/ktmb/res.go:77-78`, `:154-155`). tin parses but **never uses** them, and we have no recorded values.
- `docs/EPOCH-PROBER.md:394-395` lists "Hold TTL … reserve, don't buy, measure expiry" as an **open, unmeasured** item.
- Today's buy takes about 12 s of `sleepBuffer` sleeps (3 s × 4, `config/app/settings.yaml`) plus 5 KTMB calls (each up to 60 s), and BunnyBooker production works. So the hold is **longer than a normal buy**, but we do not know by how much.

**V1 handling (no measurement needed to ship to sandbox):**

1. Card work per seat is capped at **30 s and 3 offers** (§4.2). With `AuthTimeoutSeconds=10`, one declined card adds at most ~10 s before the next booking gets the seat.
2. Add `reservedAt` (RFC3339) to `ReserveDto` (`lib/reserver/reserver.go:47`) and the prober's push (`lib/prober/*`). The buyer logs the **seat age at pop**, and on `BookStart` logs `bookingExpiryDateTime`/`bookingExpiryTimeSpan`. That gives real numbers from the first real run (owner decision D1, §12).
3. If `reservedAt` is older than `buyer.maxSeatAgeForCardSeconds` (default 120 s), do **not** offer the seat to a card booking that needs an auth. Wallet behaviour is unchanged; in V1 that means release.

### 4.4 Other tin bits

- Regenerate the zinc SDK `lib/zinc/main.go` after the zinc PR merges (new response codes only).
- Recoverer and terminator: **no change**. The recoverer's `complete` triggers capture. The terminator's `ktmb-refund` triggers the refund.
- Metrics: `buyer_card_offer_total{result}`, `buyer_seat_age_seconds`, `buyer_card_offers_per_seat`.

---

## 5. helium changes

**None required.** Checked:

- `src/lib/reverter.ts:20-41` reverts `Buying` > 5 min via `POST Booking/revert/{id}` → zinc voids the card auth (§2.5).
- `src/lib/refunder.ts:20-28` refunds `Pending` bookings past departure via `POST Booking/refund/{id}` → zinc sets `Refunded`, with no wallet move for card bookings and nothing to void.

Only regenerate the SDK if a later PR needs the new fields. Re-apply the hand-added `StuckForMinutes` (`src/lib/zinc/Api.ts:121`) when doing so.

---

## 6. argon changes

Repo `AtomiCloud/snatcherseal.argon` (Next.js 16 App Router, next-intl, en/ms/zh).

**6.1 Flags + hide wallet** (read `GET /Payment/features` server-side in `navModel(viewer)`, `src/components/shell/nav-model.ts:55`, called from `src/app/layout.tsx:42`):

- Hide:
  - the Wallet link (`nav-model.ts:85`);
  - Withdrawals (`:89`);
  - the balance (`:81`, `account-menu.tsx:66-71`);
  - the header balance chip (`site-header.tsx:37-43`). It reads `nav.primary[2]` **by position**, so change it to find by id first;
  - the "Add money"/withdraw buttons (`src/features/money/ui.tsx:36-45`);
  - "Deposit now" (`checkout.tsx:437`).
- `notFound()` guards in `src/app/wallets/**/page.tsx` and `src/app/withdrawals/**/page.tsx` when the flags are off.
- Update `nav-coverage.test.ts:37-40,62-64`.

**6.2 Manage card page:** `src/app/payment-methods/page.tsx` + `src/features/cards/*`.

- Shows the current card (brand, ••last4, expiry, status). If `Invalid`: a red banner, "Your card was declined. Add a new card, or tell us you've fixed it", with a button **"I have updated my card"** → `POST /Card/reactivate`.
- **Add / replace card:**
  1. `POST /Card/setup`;
  2. mount the Airwallex card element (package `airwallex-payment-elements`, already used in `src/features/money/deposit-view.tsx:35-49`) in save-card mode with consent `next_triggered_by:"merchant"`, `merchant_trigger_reason:"unscheduled"`, 3DS forced;
  3. on success `POST /Card/setup/{id}/complete`, then poll `GET /Card` until `Active`.
- **Remove card.**
- Shows the card agreement text: "We charge this card only when our robot has a seat for one of your bookings, just before buying it. If we don't get the ticket, the charge is cancelled."
- **Airwallex env from config, not hard-coded `'demo'`** (today: `deposit-view.tsx:39,85`). Add `AIRWALLEX_ENV` to `src/lib/env.server.ts:9-19`, values `demo | prod | fake`. With `fake`, the page shows a test form (pick 4242/0002/…) that calls zinc → fake `/_fake/cards`.
- Nav: add "Payment methods" to the `account:` list (`nav-model.ts:87-92`), plus a `NavIcon` member (`:23-41`, `nav-icon.tsx:~30`).

**6.3 Multi-trip booking form** (replaces single-trip purchase for customers; **no cart page, no cart badge**):

- **Entry:** `src/features/schedules/query.ts:47` still links to `/bookings/purchase?date&direction&time`. That page (`src/app/bookings/purchase/page.tsx`, `src/features/purchase/checkout.tsx`) becomes the **booking form**, pre-filled with that trip as line 1.
- **Lines:** each line = date, direction, time, passenger, priority, its own price. **"Add another trip"** copies the last line so the customer only changes the date, time or passenger (several dates and/or times, and several passengers on the same train = one line each). "Remove" per line. At **10 lines** the add button is disabled with "Up to 10 trips per booking".
  - Lines live **in page state only** (never `localStorage`: they hold passport numbers).
  - As lines change, the form calls `POST /Booking/{userId}/quote-lines` and shows each line's price and any problem in red on that line (e.g. "Already booked for this passenger on this train", "Your card expires before this trip", "This train has closed for booking").
  - The form shows a sum only as "Up to S$X if every ticket is secured", never as one charge.
  - Remove the wallet card (`checkout.tsx:414-446`) and the `canAfford` gate (`:105`, `:146-149`; `submit.ts:93-95`) when `walletPurchase=false`.
- **Book button:**
  - **No `Active` card (first booking):** clicking **Book** opens the save-card step **inline** (same component as §6.2: `POST /Card/setup` → Airwallex element with 3DS → `POST /Card/setup/{id}/complete` → wait for `Active`), then submits. The lines are kept in memory across the 3DS pop-up; if 3DS needs a full-page redirect, the form keeps them in `sessionStorage` under the `Idempotency-Key` and wipes them right after the submit or on leaving.
  - **`Active` card (later bookings): one click.** "Card ••4242 · **Nothing is charged now.**" + **"Book N trips"** → `POST /Booking/{userId}/submit-lines` with an `Idempotency-Key` made once per form (a double click or retry is safe).
  - `Invalid` card → "Your card was declined last time: add a new card or confirm you've fixed it" (reuses §6.2).
  - 422 → per-line errors on their lines; price changed → re-quote and show what changed.
- **Success page** (rework `src/app/bookings/purchase/success/page.tsx`; drop the wallet balance at `:61`): "N bookings are in the queue. Nothing is charged yet." Each line links to its booking.
- **Notice text** (always visible above **Book**, and on the success page; en/ms/zh):
  > **NOT a group buy: each ticket is secured separately; you only pay for each ticket when it is secured.** Some trips may be secured and others not, and passengers on the same train may not sit together. If your card is declined, all your waiting bookings pause until you update it.
- Replace `submit.ts`'s purchase call (`:70-80`) and `vBookingPrioritizeCreate` (`:85`) on the customer path with `submit-lines`; priority is a per-line field now.
- No PayNow option anywhere (D8).

**6.4 Decline email landing:** `src/app/card/updated/page.tsx`.

- Public route: no login needed, but works with one.
- **GET only renders**: the card ••last4, "Have you fixed the problem with this card (e.g. funds, bank block)?", a **Confirm** button (POST `/Card/reactivate {token}`), and "Add a different card instead" → `/payment-methods`.
- Success: "Thanks: your bookings are back in the queue."

**6.5 Booking chips:** add the §1 chips in `src/features/trips/status.ts:5-51` and `trip-bits.tsx:27-33`, from `booking.payment`. The `Paused · update your card` chip links to `/payment-methods`.

**6.6 Strings** in `src/lib/i18n/locales/{en,ms,zh}.json` and `src/features/*/messages/*`. Catalog parity tests: `src/lib/i18n/catalog*.test.ts`.

**6.7 Mock zinc for Playwright:** add the card routes to `tests/mock-zinc/money.mjs` (or a new `cards.mjs`).

---

## 7. Email template list

| Template                 | New/changed | Trigger                                                                                                     |
| ------------------------ | ----------- | ----------------------------------------------------------------------------------------------------------- |
| `bookings-received.tsx`  | **new**     | submit committed: lists the N trips, "N separate bookings, nothing charged yet", the not-a-group-buy notice |
| `card-declined.tsx`      | **new**     | charge `Declined` (§2.7)                                                                                    |
| `booking-completed.tsx`  | changed     | add "Paid S$X with card ••4242" when card                                                                   |
| `booking-terminated.tsx` | changed     | card: "Refund of S$X will go to your card ••4242 once KTMB confirms the cancellation"                       |
| `card-refund-sent.tsx`   | **new**     | `CardRefunds` → `Accepted` ("Banks usually show it within 5–10 business days")                              |

---

## 8. Test plan

**zinc unit tests (`UnitTest/`):**

- Router: every row of the §2.1 table. Legacy deposit/transfer/refund fixtures behave as before. A non-Guid `merchant_order_id` → 200.
- `Buying` card matrix: approve, each decline kind, soft decline, `PENDING_REVIEW`, partial, timeout → charge/booking/card states and the HTTP code from §2.5.
- Pickable rule: `Reserve` skips `Invalid`/`Removed`-card bookings and open charges. Order is otherwise unchanged. `Count` excludes the same.
- Void is called on every exit path in §2.5. Capture on `Complete`. No wallet balance change for any card booking (property test over all transitions).
- Terminate (card) → no deposit. `RecordKtmbRefund` → one `CardRefunds` row; a repeat call creates no second refund.
- Reactivate: token valid/expired/used/wrong user, limit reached.
- Submit limits: 0 or 11 lines → 400 `too_many_lines`; 1 and 10 lines OK.
- Submit validation, one test per reason: no card / `Invalid` card → `card_required`; price changed → refused; **same passenger twice on the same train inside one submit → `duplicate_line`**; passenger already booked on that train → `already_booked`; **card expires before the trip → `card_expires_before_trip`**; past cutoff / not running → today's purchase errors; priority cap with incoming lines → `priority_full`. `quote-lines` returns the same reasons and creates nothing.
- **D2:** a second reactivation of the same card → 409; the second decline email has no "I have updated my card" button.
- **D3:** GET of the landing link changes nothing; only `POST /Card/reactivate {token}` does, without a login.
- **D4:** capture refused (`0341`) → charge `CaptureFailed`, booking still `Completed`, completed email still sent, admin alert raised.
- **D5:** card charge amount = price (+ priority fee) exactly; no surcharge.
- **D6:** terminate a bought card ticket → refund = total − termination fee (same numbers as the wallet rule).
- **D7:** cancel a queued card booking with no open charge → no Airwallex call and no refund row; with an `Authorized` charge → void only.
- **Wallet regression:** the existing test count passes unchanged.

**zinc integration tests (`IntTest/`, Postgres container + fake Airwallex):**

- Full happy path: save card → submit 1 line → `reserve` → `buying` (auth) → `complete` (capture) → terminate → `ktmb-refund` → refund → `refund.settled` webhook.
- Decline hand-off: two bookings on one slot, the first with card `0002`. `buying(A)` → 402; `reserve` → B; `buying(B)` → 200. A's card is `Invalid`, one email is queued, A stays `Pending` and keeps its `CreatedAt`. Then `reactivate` → `reserve` returns A first again.
- Timeout card `0119` → `Unknown` → worker voids → booking pickable again.
- Races: cancel during `Authorizing` → 409 `stale` + void. Double `buying` on one booking → one charge (unique index).
- Webhook before the API reply, and duplicate webhooks → same end state.
- **Submit all-or-none:** a 3-line submit where line 3 fails → **zero** bookings, zero transactions. A 10-line submit → 10 `Pending` card bookings with one `SubmissionId`, **one** CDC event, one email.
- **Submit idempotency:** the same `Idempotency-Key` twice (also concurrently) → one submission, the same response; the same key with another body → 409.
- **Independent lines:** 2 lines on 2 slots. Slot A gets a seat and the card approves → A `Completed` + captured; B stays `Pending` and uncharged. Then a decline on B's seat → card `Invalid` → every other waiting line of that user is skipped by `reserve` until reactivate.
- Two lines, same train, two passengers → two bookings, each authorised and captured on its own seat.

**tin (`lib/buyer`, fake zinc + fake KTMB, like `revert_test.go`):**

- 200 path unchanged (existing `buyer_test.go`, `revert_test.go` green).
- 402 → next booking → 200 → `Buy` called once with the second booking.
- 402 ×3 → release. Budget exceeded → release. Other non-200 → release (new).
- `reservedAt` too old → no card offer.

**argon:** vitest for the flag-driven nav, the booking form (add/copy/remove lines, 10-line cap, "NOT a group buy" notice always shown, one `Idempotency-Key` per form, lines never written to `localStorage`) and the card panel; Playwright with mock zinc for:

- save card (fake mode);
- 3 lines (2 dates, 2 passengers on one train) → **first booking** with the inline save-card step → success page shows 3 bookings and the not-a-group-buy notice;
- **second booking is one click** (card already `Active`);
- the 11th line is blocked; a per-line error (duplicate passenger, card expires before trip) shows on its line;
- double-click on "Book" sends one submit (same `Idempotency-Key`);
- no PayNow option anywhere;
- paused chip → update card; `/card/updated` confirm flow;
- wallet pages 404 when flags are off.

**Local end to end** (tilt, all fakes): fake Airwallex + tin buyer against a fake KTMB (or dry-run) with the scenarios above. **No real KTMB, no live Airwallex.**

**Sandbox run** (once, before any real money): the §10 questions, with the real Airwallex demo environment and the argon card element (real 3DS challenge pages).

---

## 9. Work packages (PR-sized, in order)

| #   | Repo  | Title                                                                     | Contents                                                                                                                                                                                                                                                   | Depends on   |
| --- | ----- | ------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------ |
| 1   | zinc  | Webhook router hardening                                                  | §2.1 (string `MerchantOrderId`, `TryParse`, router table, unknown → 200) + tests. No behaviour change for deposits/withdrawals.                                                                                                                            | –            |
| 2   | zinc  | Fake Airwallex + card client calls                                        | §3 bun server; `Client.Cards.cs` (customers, consents, intent create/confirm/capture/cancel/get) with `StubHandler` unit tests                                                                                                                             | –            |
| 3   | zinc  | Payment feature flags                                                     | §2.2 options, 404 guards on top-up/withdrawal/wallet-purchase, `GET /Payment/features`                                                                                                                                                                     | –            |
| 4   | zinc  | Card on file                                                              | §2.3 tables + migration, `CardController`, consent webhook handler, `reactivate` (once per card, D2) + signed email token, no login (D3)                                                                                                                   | 1, 2         |
| 5   | zinc  | Card bookings: pickable rule, auth in `buying`, decline                   | §2.4 (`PaymentMethod`, `SubmissionId` columns, card `Create` path, S$0 fee D5), §2.5 (txn1/auth/txn2, 402/409), `Reserve`/`Count` predicate, `CardCharges`, `card-declined` email (§2.7)                                                                   | 4            |
| 12  | zinc  | **Multi-trip booking submit** (new; was "Cart + checkout")                | §2.4a `BookingSubmissions`, `quote-lines`, `submit-lines` (1-10 lines, all-or-none in one transaction, `Idempotency-Key`, duplicate-passenger and card-expiry checks), priority lock, one CDC, `bookings-received` email. **No cart tables or endpoints.** | 5            |
| 6   | zinc  | Capture, void, worker                                                     | §2.5 `Complete` capture (refused → still deliver, D4), voids on all exit paths, wallet-move skips, `CardChargeWorker` (§2.8), analytics `CardBookingRequest`                                                                                               | 5            |
| 7   | zinc  | Refund to card after KTMB confirms                                        | §2.6 `Terminate` (card, total − fee, D6; queued cancel = no refund, D7), `RecordKtmbRefund` → refund, `CardRefunds`, `ssr_` webhooks, email changes (§7), admin list/retry endpoints                                                                       | 6            |
| 8   | tin   | Buyer hand-off loop + seat age                                            | §4.2 loop (30 s / 3 offers until D1 is measured), release-on-non-200 fix, settings; §4.3 `reservedAt` in reserver + prober, seat-age and expiry-field logging; SDK regen                                                                                   | 5 (API)      |
| 9   | argon | Hide wallet + manage card page                                            | §6.1, §6.2 (incl. `AIRWALLEX_ENV`, fake mode), nav, i18n, tests                                                                                                                                                                                            | 3, 4 (API)   |
| 10  | argon | Booking chips + decline landing                                           | §6.4, §6.5, mock-zinc routes, Playwright                                                                                                                                                                                                                   | 5, 9         |
| 13  | argon | **Multi-trip booking form** (new; was "Add to cart, cart page, checkout") | §6.3: booking form with up to 10 lines, per-line quotes/errors, "NOT a group buy" notice, inline 3DS card save on first booking, one click after, success page, en/ms/zh, mock-zinc routes, Playwright. **No cart page or badge.**                         | 9, 12 (API)  |
| 11  | zinc  | Local end-to-end + sandbox script                                         | tilt wiring for the fake; `scripts/airwallex-sandbox/*.ts` that runs the §10 checks against the demo env (keys from a gitignored file); results written to `docs/design/AIRWALLEX-SANDBOX.md`                                                              | 7, 8, 10, 13 |

- WP numbers are kept stable; **12 and 13 are now the multi-trip booking form** (zinc submit, argon form), replacing rev 2's cart. WP 5 does not cover the submit, and WP 10 does not cover the booking form.
- **WP1-3 are unchanged** by the final decisions (an implementer is already building them); PayNow needs no extra flag (§2.2).
- 1, 2 and 3 can run in parallel. 8 and 9 can start once 5's and 4's API shapes are merged (SDK regen). 12 can run alongside 6 and 7.
- **helium:** no work package.
- Each zinc PR runs `dotnet build`, unit tests and integration tests locally (CI is off), and pastes the counts.

---

## 10. Questions that need the Airwallex sandbox or the account manager

**Sandbox (WP 11):**

1. **Save card:** does a **zero-amount intent with `payment_consent`** or a **`payment_consents/create` + verify** give a `VERIFIED` consent with 3DS forced in SG, and which webhooks fire (`payment_consent.verified`?)?
2. **MIT with `auto_capture:false`** on a consent (alcohol.zinc only proved `auto_capture:true`): does confirm return `REQUIRES_CAPTURE`, and do `/capture` and `/cancel` work with our request bodies?
3. **Auth latency** p50/p95/p99 for create + confirm. Is 10 s a safe timeout?
4. **Decline shape:** where are the decline code and the merchant advice code on a failed confirm? What does a soft decline (authentication required) on an MIT look like?
5. **`request_id` idempotency** on capture/cancel/refund: does a repeat return the first result, and for how long?
6. Are webhook **redeliveries re-signed**, and does `merchant_order_id` appear on every intent event?

**Account manager:**

7. Are **declined and voided** authorisations billed (the S$0.50 per attempt)? Is the setup (zero-amount) check billed?
8. **Scheme coding:** is "unscheduled card-on-file, merchant-initiated" right for "charge when our robot gets your seat"? Any MCC limits on auth-then-capture?
9. **Refund limits:** time limit for refunding a captured intent; any fee on refunds.
10. **Retry rules:** after a hard decline and the customer pressing "I have updated my card", may we retry an MIT on the same card without a new 3DS? (Visa/Mastercard "do not retry" advice codes.)
11. SAQ type for the Airwallex card element.

---

## 11. Out of V1, with hooks left

| Item                                                                     | Hook in V1                                                                                                                                                                                                                                         |
| ------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Multi-passenger** (one booking, several passengers; **NOT group buy**) | **In V1 through the booking form**: one line per passenger on the same train. Each passenger is its own booking, authorised and captured on its own seat. `Bookings.SubmissionId` only records which submit created it; nothing acts on the group. |
| **Cart / basket**                                                        | **Rejected by the owner.** The multi-trip form covers "several trips at once" without one.                                                                                                                                                         |
| **PayNow** (pay-in and payouts)                                          | **Dropped completely.** Existing PayNow code lives only behind the wallet flags (off).                                                                                                                                                             |
| Bulk buy by pattern, recurring plans                                     | The form already turns many trips into many bookings in one submit; plans would call `submit-lines` automatically (PAYMENTS-V2 §7-8).                                                                                                              |
| Insurance / Flexi                                                        | none (PAYMENTS-V2 §9)                                                                                                                                                                                                                              |
| Hold at checkout                                                         | none (owner rejected)                                                                                                                                                                                                                              |
| Abuse caps, strikes, breaker                                             | V1 has only: 3DS at save, 5 setups/day, one reactivation per card, decline pause, 10 lines per submit. Add PAYMENTS-V2 §5.11 if spam shows up.                                                                                                     |
| Seat registry, permits, ops journal, webhook inbox                       | V1 relies on existing booking guards + the charge unique index + the worker. Upgrade path is PAYMENTS-V2 §5.0.                                                                                                                                     |
| Wallet                                                                   | Code kept, flags off. Flip `Payment:Wallet:*` to bring it back.                                                                                                                                                                                    |

---

## 12. Decisions

### 12.1 Decided by the owner (2026-12-14)

| #   | Decision                                             | Outcome                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| --- | ---------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| D1  | KTMB seat hold length (unknown in tin code and docs) | **The lead measures it from BunnyBooker logs.** Until then: 30 s / 3 card offers per seat, plus seat-age and expiry-field logging (§4.2, §4.3).                                                                                                                                                                                                                                                                                                                                                        |
| D2  | "I have updated my card" without a new card          | **Once per card.** A second decline on the same card needs a new card.                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| D3  | Email button                                         | **Token + Confirm click** on the landing page, no login; GET never changes anything.                                                                                                                                                                                                                                                                                                                                                                                                                   |
| D4  | Capture refused after the ticket was bought (rare)   | **Deliver the ticket**, alert admin, chase by hand.                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| D5  | Card fee for the customer                            | **S$0 in V1.**                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| D6  | Termination refund for card                          | **Total − termination fee**, sent after KTMB confirms.                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| D7  | Cancelling a queued card booking                     | **Refunds nothing** (nothing was charged). Card refunds only follow a bought + terminated ticket.                                                                                                                                                                                                                                                                                                                                                                                                      |
| D8  | Pay-in / payout methods                              | **Card only. PayNow dropped completely**: no PayNow pay-in, no PayNow payouts. Wallet top-up and withdrawal hidden behind flags (WP3) for customers.                                                                                                                                                                                                                                                                                                                                                   |
| D9  | Booking flow                                         | **No cart.** The booking form takes several trips in one go (several dates and/or times, several passengers), **up to 10 lines**, one **Book** click. Each line is its own independent booking in the queue. First booking saves the card with 3DS; afterwards one click with the saved card; nothing charged up front. Shown: **"NOT a group buy: each ticket is secured separately; you only pay for each ticket when it is secured."** (52% of BunnyBooker booking sittings already have 2+ trips.) |
| D10 | Declined card                                        | The seat goes to the next booking in the queue; the card is marked invalid; email with "I have updated my card" + link to the manage-card page; the booking stays queued but skipped until fixed.                                                                                                                                                                                                                                                                                                      |

### 12.2 Choices made in this plan (tell the lead to change any)

| #   | Choice                                                                                                     | Why                                                                                                              |
| --- | ---------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------- |
| C1  | Form lines live **in the page only**; nothing is stored until **Book** (no cart table).                    | Owner said no cart; lines hold passport numbers, so no browser storage beyond a short 3DS-redirect stash.        |
| C2  | The submit is **all-or-none on validation**: one bad line → nothing created, per-line reasons returned.    | Simple to reason about; the customer fixes or removes that line. The bookings themselves are still independent.  |
| C3  | A form line is **one passenger on one train**; two passengers on one train = two lines.                    | Matches the existing booking row and tin's per-ticket buying; this is the V1 "multi-passenger" (§11).            |
| C4  | The submit refuses a line when that passenger **already has an active booking on that train** (new check). | KTMB refuses a second ticket per passport per train; today such a booking would end in `Recovering`/`Duplicate`. |
| C5  | The submit refuses a line whose travel month is **after the card's expiry**.                               | Avoids queueing a booking that can never be charged.                                                             |
| C6  | A decline **pauses all** of that user's waiting card bookings (the card is invalid), and the UI says so.   | Direct result of "mark the card invalid"; the booking form text warns about it.                                  |
