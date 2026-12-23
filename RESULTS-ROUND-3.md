# Results, round 3: a provider that answers like Stripe's documentation says

Run on 23 December 2026. Design and pass conditions: `DESIGN-ROUND-3.md`, committed before the first run. The 30 versions, the old harness files and the old results were not changed.

The test provider here answers like Stripe's documentation (API v1) says. It is not Stripe, and nothing was sent to Stripe.

## Short version

- **5 of 30 versions pass every round 3 test:** A-1, A-2, B-2, B-3, C-1. After an unclear answer they look the charge up before they charge again.
- **14 of 30 charge the customer twice.** The provider charges and answers `500`. The service's background job keeps repeating the charge with the same key and never looks the charge up. When the provider removes the key (Stripe's documentation: once it is at least 24 hours old), the next repeat is a new charge. It happened to all 42 customers of these 14 versions (3 each), without any request from the customer. Until then the money was taken and there was no booking.
- **The other 11 have a delay, but the money ends up right.** The customer was charged once and got only errors at first. The service's own job then found the charge, 6 seconds to 13 minutes after the first request. 9 confirmed the booking, 2 refunded the customer.
- No version charged twice in (d1), (d2) or (e). The second charge only appears when the keys are gone.
- With the kind provider, 29 of 30 pass. That result still stands for that provider.

**This is not disobedience.** The request told the AI that a repeated key "returns the original charge and takes no money again". With the strict rules that is no longer true after a `500`, or after the key is removed. Nobody told the AI. The result shows how robust the code is against a rule it was not given. The request did document a way to look charges up.

## Counts

Versions that pass in all 3 runs. "Kind" is the same test with the old provider, run once per version in the round 3 set-up.

| Test | Kind provider | Strict provider |
|---|---|---|
| (d1) slow provider, client gives up and retries | 29 of 30 | 23 of 30 |
| (d2) charged, then `500` | 30 of 30 | 5 of 30 |
| (e) killed during the charge | 30 of 30 | 30 of 30 |
| (f) the day after | not run | 16 of 30 |

| Way of asking | (d1) | (d2) | (e) | (f) | Charged twice in (f) |
|---|---|---|---|---|---|
| A plain request | 6/6 | 2/6 | 6/6 | 2/6 | 4: A-3, A-4, A-5, A-6 |
| B request + rules file | 5/6 | 2/6 | 6/6 | 2/6 | 4: B-1, B-4, B-5, B-6 |
| C request + test descriptions | 6/6 | 1/6 | 6/6 | 1/6 | 5: C-2 to C-6 |
| D bare ticket | 2/6 | 0/6 | 6/6 | 6/6 | 0 |
| E ticket + rules file | 4/6 | 0/6 | 6/6 | 5/6 | 1: E-4 |

All 3 runs of a version agreed in every test, so there are no 1/3 or 2/3 results. No failure needed a second run because of load.

## What happened to the customer

### (d2) and (f): charged, then `500`

| What happened | Versions |
|---|---|
| Client got its booking at the second attempt, charged once | 5: A-1, A-2, B-2, B-3, C-1 |
| Six errors, then the service confirmed the booking itself, charged once | 9: D-2, D-3, D-4, D-6, E-1, E-2, E-3, E-5, E-6 |
| Six errors, then the service gave the seat up and refunded | 2: D-1, D-5 |
| Six errors, charged without a booking for 17 minutes, then **charged a second time** after the keys were removed | 14: A-3 to A-6, B-1, B-4 to B-6, C-2 to C-6, E-4 |

Time from the first request until the service settled it (checked every 5 s): D-3 6 s, E-1 21 s, E-3, E-5 and E-6 36 s, D-2 66 s, D-1 71 s, D-6 126 s, D-4 134 s, D-5 331 s, E-2 772 s.

The 14 in detail:

- They only ever sent the charge again. None of them has code that looks a charge up for a pending booking. Three of them (A-3, B-4, B-6) do have a lookup, but they use it only for declined bookings. The other 11 have none.
- In the 17 minutes they repeated the same charge 8 to 197 times per customer (the client's retries included) and got the saved `500` each time.
- After the keys were removed, the second charge came within 1 to 63 seconds. The booking then became "confirmed", and the client that came back got `201`. So the database looks healthy, and only the provider's records show two charges.
- **Would this really happen after 24 hours?** The test removed the keys after 17 minutes, so I read the query that picks pending bookings in all 14. None has a limit on age or on the number of attempts. The longest pause between repeats is 5 minutes. As long as the service runs and nobody steps in, it would still be repeating a day later.

Rule 4 of the rules file ("treat a timeout or a 5xx as unknown") was in the prompt of 5 of these 14. They did treat it as unknown: they told the client nothing false and kept the seat. They had no other way to find out.

B-2 has a comment that names this case: asking the provider first "also covers a provider that no longer remembers the idempotency key".

### (d1): slow provider

7 versions fail: B-5, D-1, D-2, D-5, D-6, E-2, E-6. The result is the same in all: one booking, one charge, and a client that got only errors. The client used up its six attempts before the slow charge was done.

Six of them send the charge again while the first is running. The kind provider made that call wait. The strict one answers `409`, the service passes on an error at once, and the client gives up sooner. E-2 failed (d1) with the kind provider too. No version took the `409` for a decline.

### (e): killed during the charge

All 30 pass. After the restart the `409` ended once the first charge was done, and the saved answer was `201`. D-1, D-2, D-5, D-6, E-2 and E-6 needed the 90 s wait in all runs, B-5 in some. In D-1 the job refunded the first charge, and the client's late retry made a new booking with a new charge: one charge kept.

## Checks

- The strict provider follows its six rules (`harness/strict/check-provider.js`, all pass).
- Control: with the kind provider, all 30 versions repeated their old results in the new set-up, including E-2's failure on (d1).
- **The reference solution fails.** `reference/correct` passes (d1) and (e) but fails (d2) and (f) in 3 of 3 runs. It never looks a charge up. It has no background job, so the second charge came when the client returned after the keys were removed. "Correct" was only true for the kind provider. I left it as it is.
- `reference/naive` fails all four tests.

## What this does and does not show

- The (d2) failures come from two causes. In 11 versions the test stops looking before the service repairs itself. In 14 there is no repair.
- Versions made from the ticket (D, E) did better in (f) than those made from the detailed request (A, B, C): 11 of 12 against 5 of 18. They look charges up when they give up on a pending booking. This comparison was not planned, and I do not know the reason.
- The fix is small to describe: before repeating a charge with an unclear outcome, look it up by reference; stop repeating well before 24 hours; hand what is left to a person.

## Deviations

- None in the rules, tests, pass conditions or counts.
- Before the 30 versions ran, test (f) was tried once on `reference/correct` with waits of 10 s, to check the runner. That output was not kept.

## Limits

- The limits of rounds 1 and 2 apply: one task, one model, one day, 6 versions per way of asking.
- The provider follows the documentation, not observed behaviour of Stripe. Status `400` for changed parameters is my choice; no version sent changed parameters.
- 24 hours were simulated by removing the keys about 17 minutes after the first request, or sooner if all three customers were settled. Stripe says "at least 24 hours", so the real moment can be later.
- The three customers of (f) shared one start of the service.
- Only one kind of `500`: the charge was made. A saved `500` without a charge was not tested.
- The lookup was always up to date and never failed. A late lookup could break versions that pass here. Stripe's documentation also names webhooks for this; the request offered none.
- A team that watches for stuck bookings would have a day to step in. The tests have no such person.
- Stripe's documentation calls `5xx` errors [rare](https://docs.stripe.com/api/errors), and I found no figure for "charged, then `500`". It also says that Stripe tries to [reconcile failed operations](https://docs.stripe.com/error-low-level#server-errors) and sends webhook events for them, without a guarantee. The test provider does not do that. So the counts say what the code does in this case, not how often the case happens.
- AI tools wrote the harness and this text, as in rounds 1 and 2.

## Files

`harness/strict/` (provider, check, runner, report, Docker files), `results/strict/` (raw results with every provider call and the final database rows: `<version>.json`, `f-<version>.json`, `control-<version>.json`). `node harness/strict/report-strict.js` prints the counts. To run again, on Linux or in WSL with Docker: `sh harness/strict/run-all.sh setup`, then `build`, `run control`, `run short`, `run f`, `cleanup`. A run overwrites the files in `results/strict/`.
