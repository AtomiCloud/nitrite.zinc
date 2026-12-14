# Schedule

The KTMB train timetable for one day, as far as SnatcherSeal cares: which departures exist and whether the day is confirmed. Code: `Domain/Schedule/Model.cs`.

## Entities

| Entity              | Level     | Definition                                                                                                                    |
| ------------------- | --------- | ----------------------------------------------------------------------------------------------------------------------------- |
| `ScheduleRecord`    | Record    | The editable part of a day's schedule: `Confirmed` and the two excluded-time lists.                                           |
| `SchedulePrincipal` | Principal | A `Date` (a `DateOnly`, the identity) plus its `ScheduleRecord`.                                                              |
| `Schedule`          | Model     | The assembled view of a day's schedule. Today it holds only the Principal.                                                    |

## Terms

| Term              | Definition                                                                                         |
| ----------------- | -------------------------------------------------------------------------------------------------- |
| **Confirmed**     | KTMB has published this day's schedule, so its departure times can be trusted.                       |
| **JToW**          | Direction: JB Sentral to Woodlands (`TrainDirection.JToW`).                                         |
| **WToJ**          | Direction: Woodlands to JB Sentral (`TrainDirection.WToJ`).                                         |
| **Excluded time** | A departure time (`TimeOnly`) KTMB does not run on that day, listed per direction.                  |
| **Timeslot**      | One departure: a `Date`, a `Time` and a `Direction`. Bookings and counts are keyed by it.           |

## Anti-terms

| Do not say                  | Say instead                                    |
| --------------------------- | ---------------------------------------------- |
| "timetable", "trip", "run"  | **Schedule** for a day, **Timeslot** for one departure |
| "disabled slot", "blocked"  | **Excluded time**                              |
| "published", "locked"       | **Confirmed**                                  |
