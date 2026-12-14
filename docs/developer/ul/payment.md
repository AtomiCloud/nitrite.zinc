# Payment

Money coming in through the payment gateway (Airwallex) to fund a wallet. Code: `Domain/Payment/`.

## Entities

| Entity             | Level     | Definition                                                                                                    |
| ------------------ | --------- | ------------------------------------------------------------------------------------------------------------- |
| `PaymentReference` | Principal part | Payment `Id`, the gateway's `ExternalReference` (the payment intent id) and the `Gateway` name.            |
| `PaymentRecord`    | Record    | `Amount`, `CapturedAmount`, `Currency`, `Status`, `LastUpdated` and gateway `AdditionalData`.                  |
| `PaymentPrincipal` | Principal | Reference, Record, `CreatedAt` and the `Statuses` history (status name to time).                              |
| `Payment`          | Model     | The Principal with its wallet and, once captured, the deposit transaction.                                    |
| `CapturedPayment`  | Read view | One captured intent, as evidence behind deposit totals.                                                       |
| `GatewayFeeRecord` | Record    | A fee the gateway charged, tied to a payment or a gateway account line (`GatewayFeeSourceType`).              |
| `KtmbTopupRecord`  | Record    | A top-up of the KTMB card, used for the invoice's blended FX rate.                                            |

## Terms

| Term                | Definition                                                                                     |
| ------------------- | ---------------------------------------------------------------------------------------------- |
| **Deposit**         | A captured payment that credits `Usable` in the user's wallet.                                  |
| **Payment intent**  | The gateway's handle for one attempt to collect money.                                          |
| **Captured**        | The gateway has collected the money. `CapturedAmount` can be lower than `Amount`.               |
| **Gateway fee**     | What the gateway charges us; booked as `DepositFee`/`WithdrawFee` transactions.                 |
| **KTMB top-up**     | Money moved onto the card the robot pays KTMB with.                                             |
| **Webhook**         | A signed gateway callback that moves a payment's status; verified by HMAC before use.           |

## Anti-terms

| Do not say                          | Say instead                              |
| ----------------------------------- | ---------------------------------------- |
| "charge", "top up" (for a deposit)  | **Deposit** (**KTMB top-up** is a different thing) |
| "paid" for authorised-only          | **Captured** means money collected       |
| "provider"                          | **Gateway**                              |
| "fee" without qualifier             | **Gateway fee** or **Priority fee**      |
