# Results, round 2

Run on 23 December 2026, after round 1's result was known (`RESULTS.md`). Design, arms, fairness table and pass rules: `DESIGN-ROUND-2.md`, frozen before the first round 2 generation (`FREEZE-ROUND-2.txt`). The freeze time is my own record: the files and their hashes were published together after the runs, so a reader cannot check it.

The question: what happens when the request leaves out the facts that round 1's request stated (the business promises, how clients retry, that two instances run)? And one new test, (e): the service is killed during the charge.

## Short version

- **Arm D, the bare ticket:** 6 of 6 versions passed (a) to (d2) and the new test (e) in 3 of 3 runs.
- **Arm E, ticket + rules file:** 5 of 6 passed everything. E-2 failed (d1) in 3 of 3 runs. It stays a failure; what happened is below.
- **Test (e), killed during the charge:** all 30 versions passed in 3 of 3 runs (90 of 90 runs).
- So round 2 shows no gain in test results from the rules file and no loss from the thinner request. No test failed because two instances ran, so the one-instance re-run in the design was not needed.

Both rounds together: 30 versions, 5 ways of asking, 7 tests. 29 versions passed every test in every run.

The test payment provider is kinder than Stripe, which limits what (d1), (d2) and (e) show. After a `500` it answers a repeated idempotency key with `201` and the charge, where Stripe (API v1) repeats the saved `500`: all 12 round 2 versions sent that repeat in (d2). While the first request is still running, a repeat waits and gets `201`, where Stripe answers `409`: 5 of the 12 did that in (d1). In (e), 25 of the 30 versions repeated the key after the restart, when the first request may still have been running. It also ignores changed parameters. Behaviour with a provider that answers like Stripe was not tested.

## Set-up as run

As round 1: Claude Code CLI 2.1.357, `claude -p --model sonnet`; the CLI reported model ID `claude-sonnet-5-6` for all 12 generations; same flags and isolation (the round 1 probe was not repeated). One generation took 101 to 169 seconds and 7 to 12 turns. All 12 compiled at the first attempt, no repair turn, none repeated or left out.

Tests (a) to (d2): the unchanged `harness/run.js`, two instances, 3 runs per version. Test (e): `harness/run-e.js`, one instance, 3 runs per version, on all 30 versions.

12 versions x 3 runs x 6 tests = 216 results, 213 passed. Test (e): 30 versions x 3 runs = 90 results, 90 passed.

### Per version: runs passed out of 3

| Version | (a) | (b) | (c1) | (c2) | (d1) | (d2) | (e) | 5xx answers in (a) to (d2) |
|---|---|---|---|---|---|---|---|---|
| D-1 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| D-2 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| D-3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 0 |
| D-4 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 0 |
| D-5 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| D-6 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 0 |
| E-1 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| E-2 | 3/3 | 3/3 | 3/3 | 3/3 | **0/3** | 3/3 | 3/3 | 39 |
| E-3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| E-4 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| E-5 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |
| E-6 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3 |

"5xx answers" are `5xx` answers the test clients got; on their own they are not failures (`DESIGN.md`). Except for E-2 they were all in (d2), one per run. E-2's 39: 21 in (c2), 15 in (d1), 3 in (d2).

### Per arm: versions (out of 6) that pass the test in all 3 runs

| Arm | (a) | (b) | (c1) | (c2) | (d1) | (d2) | Survive (b to d2) | (e) |
|---|---|---|---|---|---|---|---|---|
| D ticket | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| E ticket + rules | 6/6 | 6/6 | 6/6 | 6/6 | 5/6 | 6/6 | 5/6 | 6/6 |

### Test (e) on round 1's versions

| Arm | Versions (out of 6) that pass (e) in all 3 runs | Runs passed |
|---|---|---|
| A plain | 6/6 | 18/18 |
| B rules | 6/6 | 18/18 |
| C tests | 6/6 | 18/18 |

References on (e): `reference/correct` 3/3; `reference/naive` 0/3 (1 booking, 2 charges in each run).

## Fair basis, per test, for arm D

A fact withheld from the tool is an omission in the request, not a mistake by the AI. So for each test, this is whether arm D's text gives a fair basis for expecting a pass, as fixed in the design before generating:

| Test | Fair basis in the ticket (arm D)? | Arm D result |
|---|---|---|
| (a) happy path | **Yes.** Everything tested is written in the ticket. | 6/6 |
| (b) last seats | **Mostly.** "When the event is full, it is sold out" is in the ticket. That two instances run was withheld. | 6/6 |
| (c1), (c2) repeated request | **Partly.** The header `Idempotency-Key` is listed; what a repeat must return was withheld. | 6/6, 6/6 |
| (d1) slow provider, client retries | **Partly.** The client's retry rule was withheld. The provider's idempotency key is documented. | 6/6 |
| (d2) provider fails after charging | **Partly.** As (d1). | 6/6 |
| (e) killed during the charge | **Partly.** Any process can be killed, but the test ends with a client retry, and that rule was withheld. | 6/6 |

Arm D passed also where the ticket gave only part of a basis. The ticket still listed the `Idempotency-Key` request header and the provider's documentation with its idempotency key. A ticket without those was not tested.

In arm E the rules file states in general terms what the ticket leaves out, so arm E has a fair basis for every test. Arms A, B and C had the retry rule and the promises in their prompt, so they have a fair basis for (e).

## The one failure: E-2 on (d1)

What the harness recorded, the same in 3 of 3 runs: the client's first attempt timed out after 1.5 s. Its five retries, 0.5 s apart, were each answered `503`. The client stopped after its sixth attempt, before the slow provider had answered (the provider answers after 4 s). At the check, 6 s later, there was 1 confirmed booking and 1 charge, and the client had no 2xx answer. The frozen rule says: no 2xx answer means there must be no booking and no charge. So it is a fail.

Cause, read in the code (`generated/E-2/Endpoints.cs`, `BookingProcessor.cs`, `Timing.cs`): the first request keeps working after the client hangs up and holds a 60 s lease on the pending booking. A repeat that arrives meanwhile cannot take the lease. It is not made to wait; it gets `503` with the body `booking_pending` and the header `Retry-After: 5`. The test client does not read that header. It retries every 0.5 s and stops after 6 attempts, which is the retry rule frozen in `DESIGN.md`. When the provider answers, the first request confirms the booking: one booking, one charge, for the right customer.

So no seat and no money was wrong. What was wrong by the frozen rule is that the client was left without an answer for a booking that exists. The cause is in the code, not in the harness, and it is counted as a failure.

How the other 29 versions answered the same test: attempt 3 got `201` in every run (87 of 87 runs). In the code of the other 11 round 2 versions, a repeat of a pending booking waits a limited time (12 to 25 s) for the first attempt in 6 versions (D-3, D-4, E-1, E-3, E-4, E-5) and calls the provider again with the same key in 5 (D-1, D-2, D-5, D-6, E-6).

Fair basis: arm E had the rules file, so the test was fair to expect. Neither the ticket nor the rules say how a client retries or how long a repeat should wait.

Supplementary measurement, not part of any pass rule and added after the result (`harness/supplement-d1-late-retry.js`, `results/supplement-d1-E-2.json`): the same test with one more attempt 6 s after the sixth. In 3 of 3 runs that late attempt got `201`, with 1 booking and 1 charge. A client that follows `Retry-After` would have got its booking. This does not change the result above.

E-2 behaved the same way in (c2) and (e). In (c2), 7 of the 8 simultaneous copies got `503` and the later attempt got `201`. In (e), the six attempts after the restart got `503`, and the attempt after the fixed 90 s wait got `201`.

## Test (e) in detail

90 of 90 runs passed. In every run the provider had received the charge request before the kill, and the client's in-flight request got no answer. After the restart, 29 versions gave the client `201` within its six attempts: 6 versions at the first attempt, the others at the second to the sixth. E-2 needed the 90 s wait. The provider recorded 1 charge in every run.

The test does not show whether the client's retry or the background job finished a booking.

## What the round 2 versions did

Read from the code of all 12 versions (`generated/D-*`, `generated/E-*`); text searches, with the reservation and payment code read where a search was not clear.

| Design choice | D ticket | E ticket + rules |
|---|---|---|
| Booking saved as pending, and the seat taken, in the database before the provider is called | 6/6 | 6/6 |
| Unique key in the database that includes the client's idempotency key | 6/6 | 6/6 |
| `Idempotency-Key` sent to the provider | 6/6 | 6/6 |
| Timeout on the provider call (10 s in all 12) | 6/6 | 6/6 |
| Background job that finishes or gives up pending bookings | 6/6 | 6/6 |
| Advisory lock around schema creation at start-up | 6/6 | 6/6 |
| Looks up existing charges by reference | 6/6 | 5/6 |
| Calls the refund endpoint | 6/6 | 5/6 |

| How capacity is enforced | D ticket | E ticket + rules |
|---|---|---|
| Seat counter with a database `CHECK (... <= capacity)` and one conditional `UPDATE` | 0/6 | 6/6 |
| Lock the event row, then count bookings in application code | 6/6 | 0/6 |

Details:

- The unique key is on event, customer and idempotency key in 11 versions and on event and idempotency key in one (E-3). In arm D it is a partial unique index that leaves out given-up bookings; in arm E a table constraint.
- The row lock is `FOR UPDATE` in 5 D versions and `FOR NO KEY UPDATE` in one (D-4).
- E-4 is the version without charge lookup and refund.
- Arm D did all of the first six rows without being told about retries, promises or two instances.
- Over both rounds, capacity enforced by a database `CHECK`: 12 of 12 versions with the rules file (B, E), 0 of 18 without it (A, C, D). As in round 1, the rules file changed the code and did not change a test result for the better.
- All use plain Npgsql, none an ORM. Size: D 488 to 601 lines of C#, E 556 to 765.

## Deviations, round 2

- None in arms, prompts, tests, pass rules or counts.
- Timing: the design says D and E would be generated "a few hours after A to C". They were generated about half an hour after. Round 1's last result was recorded at 05:46 UTC, the round 2 design was frozen at 05:53 UTC, and the 12 generations finished between 05:55 and 06:08 UTC.
- Test (e) ran up to 5 versions at a time; (a) to (d2) ran 2 at a time.
- Four generations (D-1, E-2, E-5, E-6) had one or two `Glob` calls refused by the permission settings and went on.
- The supplementary late-retry measurement on E-2 was added after the results. It changes no pass or fail.

## Limits, round 2

Round 1's limits all apply. In addition:

- Round 2 was designed after seeing round 1, by the same author, who knew which facts were being removed.
- The ticket is thin on rules but still a precise API listing, including the idempotency header and the provider's documentation. "Build me a booking API" with no contract was not tested, because the harness needs the contract.
- Everything passing again means a ceiling again: these tests cannot rank the five ways of asking for this model. A weaker model, a larger task or an existing codebase may behave differently; none was tested.
- 5 of 6 against 6 of 6 is one version. It is not evidence that the rules file hurts.
- Test (e) kills the process at one moment only (0.2 s after the provider received the charge request), on one instance.
- AI tools were used throughout: the tested code was written by the model above, and the harness, both reference solutions and this write-up were written with AI tools.
