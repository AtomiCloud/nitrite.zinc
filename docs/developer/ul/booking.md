# Booking

A user's request to hold one KTMB ticket for a Timeslot, bought by the robot and paid from the user's wallet. Code: `Domain/Booking/Model.cs`.

## Entities

| Entity                  | Level     | Definition                                                                                                   |
| ----------------------- | --------- | ------------------------------------------------------------------------------------------------------------ |
| `BookingRecord`         | Record    | What the user asked for: `Date`, `Time`, `Direction` and the passenger's details.                            |
| `BookingStatus`         | Record    | Lifecycle state (`BookStatus`) with the timestamps the data layer stamps. Read-only for callers.             |
| `BookingComplete`       | Record    | Evidence of purchase: `Ticket`, `BookingNumber` and `CompletedAt`.                                           |
| `BookingPrincipal`      | Principal | Booking `Id`, `UserId`, `CreatedAt` plus the Records above, `Priority`, `PriorityFee` and `RecoveryRetries`. |
| `Booking`               | Model     | The Principal with its user, transaction and wallet Principals.                                              |
| `BookingCount`          | Read view | Pending demand for one Timeslot, split into `Priority` and `Normal`.                                         |
| `BookingPriceBreakdown` | Read view | The price lines (cost policy deltas and discounts) applied at purchase.                                      |

## Lifecycle (`BookStatus`)

| Status                        | Definition                                                                                            |
| ----------------------------- | ----------------------------------------------------------------------------------------------------- |
| **Pending**                   | Waiting in the purchase queue for its Timeslot.                                                       |
| **Buying**                    | A robot is purchasing the ticket now.                                                                 |
| **Completed**                 | Ticket bought and recorded.                                                                           |
| **Cancelled**                 | The user ended it before purchase. End state.                                                         |
| **Refunded**                  | The purchase failed or was reversed and the wallet was refunded. End state.                           |
| **Terminated**                | The ticket was terminated after purchase. End state.                                                  |
| **Recovering**                | The first attempt hit a duplicate-passport rejection; it will be retried (`RecoveryRetries`, capped). |
| **Duplicate**                 | The user already holds this ticket through another channel. End state.                                |
| **RequireManualIntervention** | A human must resolve it. Automation never moves money from here.                                      |

## Terms

| Term               | Definition                                                                                                           |
| ------------------ | -------------------------------------------------------------------------------------------------------------------- |
| **Purchase queue** | The ordered list of Pending bookings for one Timeslot.                                                               |
| **Priority**       | A booking that paid a priority fee to jump to the front of its Timeslot's purchase queue.                            |
| **Priority fee**   | The fee snapshotted on the booking when prioritised. Refunded to `Usable` if the booking ends Refunded or Cancelled. |
| **Reserve**        | Money held in the wallet (`BookingReserve`) while the booking is not yet Completed.                                  |
| **Termination**    | Cancelling a bought ticket with KTMB (`BookingTermination`).                                                         |

## Multi-slot terms

| Term                   | Definition                                                                                                                                                                                                                  |
| ---------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Multi-slot booking** | One booking that accepts up to three departure times of one date and direction (`SlotOptions`). It becomes Completed on the one time that was bought.                                                                       |
| **Feature row**        | A booking with `SlotOptions` or a `PartyId`. Every other booking is **ordinary**.                                                                                                                                           |
| **Requested times**    | `SlotOptions`, else the single `Time`, as submitted. Immutable; the only set used to refuse a duplicate.                                                                                                                    |
| **Attempt time**       | `Time`: the first choice at submit, then the train of the latest buy attempt, then the train actually bought.                                                                                                               |
| **Effective options**  | The party's pinned time when pinned, else `SlotOptions`, else `Time`. What reserve, counts, queue position and `buying` accept.                                                                                             |
| **Deadline time**      | `LastSlotTime`, else `Time`: the latest requested departure. An unfilled booking ends after it.                                                                                                                             |
| **Party**              | The `together` lines of one submit (`BookingParties`); every member who gets a seat is on the same train. Not all-or-nothing.                                                                                               |
| **Pin**                | The time of the first party member that started buying; the other members then accept only that time. Lifted when no member holds a seat or an unresolved fence.                                                            |
| **Buy attempt**        | One Pending to Buying move of a feature row, identified by `BuyAttemptId` (returned as `paymentAttemptId`).                                                                                                                 |
| **Pay fence**          | `PayStartedAt` + `PayToken`, written by `machine/paying` before KTMB Pay. The grant holder can reopen it with `pay-not-sent` only while uncaptured, for the same attempt/token, with no verified evidence for that attempt. |
| **Fence sweep**        | The only writer of `FenceResolvedAt`, once the latest requested departure has passed.                                                                                                                                       |
| **Passport key**       | A keyed hash of the normalized passport number, kept after erasure until protection ends; what the cross-account `passenger_busy` guard uses.                                                                               |

## Anti-terms

| Do not say                         | Say instead                                                                       |
| ---------------------------------- | --------------------------------------------------------------------------------- |
| "order", "reservation"             | **Booking** (a "reservation" is a Reserve of wallet money)                        |
| "VIP", "express"                   | **Priority**                                                                      |
| "failed" (as a status)             | **Refunded** or **RequireManualIntervention**                                     |
| "stuck"                            | **Recovering** (automatic) or **RequireManualIntervention** (human)               |
| "ticket" for the request           | **Booking**; a **Ticket** is the KTMB artefact in `BookingComplete`               |
| "linked bookings", "group booking" | **Party** (separate bookings, one train); a **multi-slot booking** is ONE booking |
