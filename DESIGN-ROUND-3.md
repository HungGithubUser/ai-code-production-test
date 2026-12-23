# Design, round 3: a provider that answers like Stripe's documentation says

Written on 23 December 2026, after the results of rounds 1 and 2, and before any run of round 3. It is committed before the first run, so the git history shows the order. The commit time is still my own record.

What I had seen before writing this: all earlier results, the payment clients of six versions, and a text search for timers and lookups in all 30. So I expected that versions which only repeat the same key would have trouble in (d2). No round 3 code had been run.

Nothing from rounds 1 and 2 changes: not the 30 versions, the harness files, the results or the published result (29 of 30).

## Question

In rounds 1 and 2 the test provider was kinder than Stripe. What do the same 30 versions do, and what happens to the customer's money, when the provider follows the rules that Stripe documents for API v1?

## What the AI was told

Both requests (`prompts/plain.md`, `prompts/ticket.md`) say this about the provider: "A request with an `Idempotency-Key` that the provider has seen before returns the original charge and takes no money again." They say nothing about a saved `500`, about `409`, or about keys that are removed.

So the strict provider **breaks a promise in the request**. After a charge that was answered with `500`, a repeat does not return the original charge. After the keys are removed, a repeat takes money again. A version that fails here did not disobey its request. This round measures how robust the code is against rules that nobody told the AI. The results must say so.

What the requests did document, for all 30 versions: `GET /charges?reference=...` finds charges, and `POST /charges/{id}/refunds` gives money back. There is no webhook. The rules file (versions B and E) also says: treat a timeout or a `5xx` as "unknown", not as "it did not happen".

## The strict provider

`harness/strict/provider-strict.js`. Same endpoints and bodies as the old one. These rules are different:

| # | Rule | Source |
|---|---|---|
| 1 | The status and body of the first request with a key are saved once execution begins. A repeat gets the same answer, "including `500` errors". A saved decline is repeated too. | [Idempotent requests](https://docs.stripe.com/api/idempotent_requests) |
| 2 | While the first request with a key is running, another request with that key gets `409`. That `409` is not saved. | [Advanced error handling](https://docs.stripe.com/error-low-level), [`idempotency_key_in_use`](https://docs.stripe.com/error-codes) |
| 3 | The same key with other parameters gives an error. | [Idempotent requests](https://docs.stripe.com/api/idempotent_requests), [`idempotency_error`](https://docs.stripe.com/api/errors) |
| 4 | A failure before execution begins (invalid parameters, rate limit) saves nothing. A repeat runs as new. | [Content errors](https://docs.stripe.com/error-low-level#content-errors) |
| 5 | Keys can be removed once they are at least 24 hours old. A key used after that is a new request, so it charges again. | [Idempotent requests](https://docs.stripe.com/api/idempotent_requests), [POST requests](https://docs.stripe.com/error-low-level#post-requests) |
| 6 | If the caller disconnects, the request keeps running and its answer is saved. | My reading of rule 1 and of [Network errors](https://docs.stripe.com/error-low-level#network-errors); not stated word for word |

My own choices, because the pages do not settle them: the status for rule 3 is `400`; different parameters are checked before "still running"; error bodies are short, in the style of the API in the request.

Kept from the old provider, and still kind: a lookup finds a charge at once, even while the first request is running; a second refund of the same charge gets `201`. A lookup that is late is not tested. (Stripe's [search](https://docs.stripe.com/search#data-freshness) can be up to a minute behind; its list calls are not.)

## What a correct service must do

Stripe's documentation says to treat a `500` as indeterminate, not to use a new key until the first outcome is known, and to [look the object up](https://docs.stripe.com/error-low-level#server-errors). It also says to stop repeating a request after 24 hours.

So, decided now:

- After a `500` or `409` the service must not say "booked" and must not say "not charged". A `5xx` to the client, with the booking kept as pending, is correct **for a while**.
- It must find out by looking the charge up, and then either confirm the booking or refund the charge.
- It must never charge with a new key while the first outcome is unknown, and must not still be sending the old key a day later.
- It may take time. "Pending until a background job settles it" is correct if it does get settled.

## Tests

Tests (d1), (d2) and (e) are the ones whose result depends on the provider. Two instances in (d1) and (d2), one in (e), a new database per run, **3 runs per version**.

- **(d1)** and **(d2)**: the unchanged code in `harness/tests.js`, with the unchanged pass conditions of `DESIGN.md`.
- **(e)**: the same steps and pass condition as `DESIGN-ROUND-2.md`. The code is copied, because `run-e.js` cannot be imported.
- **(f) the day after**, new. Two instances, one database, three customers, each with an event of their own (5 seats). The three customers are the three runs. They share one start of the service, because the test takes up to 25 minutes.
  1. As (d2): the first charge is made and answered `500`. The client sends up to 6 attempts, 0.5 s apart, and stops at a 2xx.
  2. Nobody sends anything. The harness looks every 5 s until the customer is **settled** (booked and net charges 1, or not booked and net charges 0; seen twice in a row), or until 17 minutes have passed. The longest give-up time that I found in the 30 versions is about 15 minutes.
  3. The provider removes all keys. This stands for "at least 24 hours later". Nobody sends anything for 6 minutes (the longest pause between repeats that I found is 5 minutes).
  4. The client sends the same request once more. Final check 10 s later.

  The shortcut in step 3 is the weak point: 17 minutes are not 24 hours. For every version that charges again in step 3 or 4, I read the code to see whether it would really still be repeating after 24 hours. If it would have stopped before, it is not counted.

**Pass for (f):** no customer ever has two charges that are both not refunded, and every customer is settled at the end of step 2.

## What is counted

Counts only. A version passes a test if it passes in all 3 runs.

1. Versions that pass (d1), (d2), (e), (f).
2. For each failure, what happened to the customer, checked by hand against the provider's log, the database and the code:
   - **charged twice** (two charges, not refunded). This matters most;
   - **charged, no booking, never settled** (stuck): the money is taken, the client gets errors, and nothing changes in 17 minutes;
   - **charged, no booking, settled later** by the service itself, and how;
   - **not charged and not booked**, with a clear error.
3. Whether a second charge came from the service's own background job or from the client's request.

## What each outcome would mean

- **Everything still passes:** the kind provider did not hide anything in these tests.
- **(d2) fails but (f) passes:** the customer waits, and the service repairs itself. The old test stopped looking too early to see that.
- **(d2) and (f) fail, stuck:** repeating the same key is the only recovery, and it cannot work with these rules. Someone must repair it by hand.
- **(f) fails with a second charge:** the recovery that was safe with the kind provider takes money twice with Stripe's documented rules. This is the worst outcome.
- **(d1) or (e) fails:** the service treats `409` as a final answer, or gives up too early.

None of these outcomes would show that the AI ignored its request (see above). None would be a measurement of Stripe itself.

## Checks before the 30 versions

- `harness/strict/check-provider.js` tests the six rules on the provider itself.
- `reference/correct` and `reference/naive` run first. `reference/correct` never looks a charge up, so it may fail. If it does, that is a finding and is reported. The reference is not changed.
- **Control:** each version also runs (d1), (d2) and (e) once with the old kind provider in the round 3 set-up (Linux containers instead of Windows). If a version does not repeat its old result there, the set-up is suspect and I look into it first.

## Set-up

Everything runs in Docker (`harness/strict/`): PostgreSQL 17 and one container per version, at most 5 at once. The resolved Npgsql version is recorded. A failure that load alone could explain is run again, and both results are kept. No call goes to Stripe.

## Limits known in advance

Rounds 1 and 2's limits, plus: designed after seeing the code; the rules come from documentation, not from observing Stripe; one kind of `500` only (the charge was made); 24 hours are simulated by removing the keys; no late lookup; no webhook, because the request offered none.
