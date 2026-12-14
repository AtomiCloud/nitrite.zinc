# Ubiquitous Language

Domain vocabulary for zinc, one document per bounded context. Terms match the names used in `Domain/`. Use the listed terms in code, docs, tickets and reviews; avoid the anti-terms.

| Bounded context                  | Module in code        |
| -------------------------------- | --------------------- |
| [Schedule](./schedule.md)        | `Domain/Schedule`     |
| [Booking](./booking.md)          | `Domain/Booking`      |
| [Payment](./payment.md)          | `Domain/Payment`      |
| [Withdrawal](./withdrawal.md)    | `Domain/Withdrawal`   |

## Record / Principal / Model

Every entity uses the same three levels:

| Level         | Meaning                                                                      |
| ------------- | ---------------------------------------------------------------------------- |
| **Record**    | The data a caller supplies or may change. No identity.                        |
| **Principal** | Identity plus its own Records and status. One table, no joins.                |
| **Model**     | The assembled view: a Principal plus its related Principals (user, wallet...). |

See the shared standard `domain-driven-design` for the full rules. Related contexts that are not documented yet (User, Wallet, Transaction, Cost, Discount, Invoice, Milestone) keep their names in `Domain/<Context>/Model.cs`.
