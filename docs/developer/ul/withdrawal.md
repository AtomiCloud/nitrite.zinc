# Withdrawal

A user taking money out of their wallet, by PayNow transfer or by refund to the cards that funded it. Code: `Domain/Withdrawal/`.

## Entities

| Entity                     | Level     | Definition                                                                                             |
| -------------------------- | --------- | ------------------------------------------------------------------------------------------------------ |
| `WithdrawalRecord`         | Record    | `Amount`, `Method` and the `PayNowNumber` (null for card refunds).                                     |
| `WithdrawalStatus`         | Record    | The lifecycle state (`WithdrawStatus`).                                                                |
| `WithdrawalComplete`       | Record    | Who completed it (null if automated), when, the `Note` and the `Receipt` key.                          |
| `WithdrawalPayout`         | Record    | Automated-payout bookkeeping: `ConfirmationNumber`, snapshotted `Fee`, `Attempt`, `ReconcileAttempts`. |
| `WithdrawalPrincipal`      | Principal | `Id`, `CreatedAt` and the Records above.                                                               |
| `Withdrawal`               | Model     | The Principal with its wallet, user, completer and refund fragments.                                   |
| `WithdrawalRefundFragment` | Principal | One card refund against one funding payment. Also the evidence of where money went.                    |

## Lifecycle (`WithdrawStatus`)

| Status                        | Definition                                                                                                                   |
| ----------------------------- | ---------------------------------------------------------------------------------------------------------------------------- |
| **Pending**                   | Requested; the amount sits in `WithdrawReserve`.                                                                             |
| **Processing**                | Payout started at the gateway; waiting for settlement confirmation by webhook.                                               |
| **Completed**                 | Money left. End state.                                                                                                       |
| **Rejected**                  | Refused; the reserve returns to `Usable`. End state.                                                                         |
| **Cancel**                    | The user withdrew the request. End state.                                                                                    |
| **RequireManualIntervention** | Stuck in Processing past the reconcile limit; a human checks the gateway dashboard and force-completes, rejects or requeues. |

## Terms

| Term                | Definition                                                                                        |
| ------------------- | ------------------------------------------------------------------------------------------------- |
| **PayNow**          | Withdrawal method: transfer to the user's mobile number.                                          |
| **Card refund**     | Withdrawal method: refunds spread over the funding payments, oldest first.                        |
| **Refund fragment** | One refund created at the gateway for one funding payment (`RefundFragmentStatus`).               |
| **ARN**             | Acquirer Reference Number: the card network's handle for a settled refund. Null until settlement. |
| **Reconciliation**  | The sweep that asks the gateway whether a Processing payout or refund settled.                    |
| **Force-complete**  | Manual resolution when the money has already left.                                                |

## Anti-terms

| Do not say                            | Say instead                                                                   |
| ------------------------------------- | ----------------------------------------------------------------------------- |
| "cashout", "payout" (for the request) | **Withdrawal**; **payout** is only the gateway transfer in `WithdrawalPayout` |
| "chargeback"                          | **Card refund** (a chargeback is a dispute raised by the cardholder)          |
| "approved"                            | **Processing** (payout started) or **Completed** (settled)                    |
| "failed"                              | **Rejected** or **RequireManualIntervention**                                 |
