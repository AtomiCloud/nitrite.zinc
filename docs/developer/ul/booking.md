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

## Anti-terms

| Do not say               | Say instead                                                         |
| ------------------------ | ------------------------------------------------------------------- |
| "order", "reservation"   | **Booking** (a "reservation" is a Reserve of wallet money)          |
| "VIP", "express"         | **Priority**                                                        |
| "failed" (as a status)   | **Refunded** or **RequireManualIntervention**                       |
| "stuck"                  | **Recovering** (automatic) or **RequireManualIntervention** (human) |
| "ticket" for the request | **Booking**; a **Ticket** is the KTMB artefact in `BookingComplete` |
