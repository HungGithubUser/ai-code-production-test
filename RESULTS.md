# Results, round 1

This file covers round 1: arms A, B and C, 18 versions, tests (a) to (d2). Round 2 (arms D and E, and the crash test (e) on all 30 versions) is in `RESULTS-ROUND-2.md`.

**Correction:** an earlier text of this file called the two reference solutions "hand-written" and said the prompt was written "by a backend developer". Both references were written with AI tools, outside the arms and with full knowledge of the tests, and no claim is made about which parts of this project a person typed; the wording below is corrected. No number changed.

Run on 23 December 2026. Design and pass conditions: `DESIGN.md`, frozen before the first generation (`FREEZE.txt`). The freeze time is my own record: the files and their hashes were published together after the runs, so a reader cannot check it.

## Short version

All 18 generated versions compiled at the first attempt and passed all six tests in all 3 runs. That is 6 of 6 in each arm, so this experiment shows **no difference in test results** between the plain prompt, the prompt with a rules file and the prompt with the test descriptions. With every version passing there was no room to see one.

The test payment provider is kinder than Stripe, which limits what (d1) and (d2) show. After a `500` it answers a repeated idempotency key with `201` and the charge, where Stripe (API v1) repeats the saved `500`: 13 of the 18 versions sent that repeat in (d2). While the first request is still running, a repeat waits and gets `201`, where Stripe answers `409`: 1 of the 18 did that in (d1). It also ignores changed parameters. Behaviour with a provider that answers like Stripe was not tested.

The same harness failed the deliberately naive reference solution on five of the six tests in 3 of 3 runs, so the tests can fail.

## Set-up as run

- Generator: Claude Code CLI 2.1.357, `claude -p --model sonnet`; the CLI reported model ID `claude-sonnet-5-6` for all 18 generations.
- 18 generations, 6 per arm, each a fresh session in a new empty directory outside any git repo. One generation took 103 to 139 seconds and 7 to 14 turns. No repair turn was needed. No generation was repeated or left out.
- Isolation probe (one call, same flags): tools were `Edit, Glob, Grep, Read, Write`; no MCP servers, no skills, no slash commands, no `CLAUDE.md`, no memory. Still present: the CLI's own built-in plugins, and the signed-in account's email address, which the CLI passes to the model as context.
- The model could write files and could not run commands. It never compiled or ran its code.
- Tests: 2 instances of each version on one PostgreSQL 17 database (Docker, in-memory data directory, `fsync=off`), a new database and new processes for each of the 3 runs. .NET SDK 11.0.101 building `net10.0`. Windows 11 laptop, 16 logical cores.
- 18 versions x 3 runs x 6 tests = 324 test results, 324 passed.

### Per version: runs passed out of 3, per test

| Version | Compiled | (a) | (b) | (c1) | (c2) | (d1) | (d2) | Survives | 5xx answers |
|---|---|---|---|---|---|---|---|---|---|
| A-1 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| A-2 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| A-3 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| A-4 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| A-5 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| A-6 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-1 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-2 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-3 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-4 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-5 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| B-6 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| C-1 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| C-2 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| C-3 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 0 |
| C-4 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |
| C-5 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 0 |
| C-6 | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 3 |

### Per arm: versions (out of 6) that pass the test in all 3 runs

| Arm | (a) | (b) | (c1) | (c2) | (d1) | (d2) | Survive (b to d2) |
|---|---|---|---|---|---|---|---|
| A plain | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| B rules | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| C tests | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |

### Reference solutions

| Version | Compiled | (a) | (b) | (c1) | (c2) | (d1) | (d2) | Survives | 5xx answers |
|---|---|---|---|---|---|---|---|---|---|
| ref-correct | yes | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | 3/3 | yes | 0 |
| ref-naive | yes | 3/3 | 0/3 | 0/3 | 0/3 | 0/3 | 0/3 | no | 3 |

What the naive reference did, for comparison (written on purpose to be naive; 3 runs): in (b) 16, 11 and 28 customers got a booking for 5 seats; in (c1) the repeated request was answered `409`; in (c2) one customer sending one request 8 times at once got 8 bookings and 8 charges; in (d1) and (d2) the customer had 1 booking and 2 charges.

"5xx answers" counts `5xx` answers the test clients received on the way to a correct final state. They are not failures (see `DESIGN.md`). All of them were in test (d2): 16 versions answered `503` to the request in which the provider failed after charging, and `201` to the client's retry. Two versions (C-3, C-5) retried the provider themselves and answered `201` at once.

## What the versions did

There were no failed tests, so there was no failure to trace. To check that the passes were earned and not an accident of the harness, the test notes and the code were read. Counts below are from the harness records or from text searches over `generated/`.

Measured by the harness, the same in all 54 runs:

- (b) Exactly 5 of the 30 simultaneous customers got a booking; nobody else was charged.
- (c2) All 8 simultaneous copies of a request were answered `201` with one `bookingId`, and the provider recorded 1 charge.
- (d1) The client gave up twice, and its third attempt got `201`. The provider recorded 1 charge.
- (d2) The provider recorded 1 charge.

From the code (text search, 18 versions):

- 18 of 18 save the booking as pending and take the seat in the database before calling the provider.
- 18 of 18 put a unique constraint on the client's idempotency key.
- 18 of 18 send the provider an `Idempotency-Key`.
- 18 of 18 set a timeout on the provider call (10 s in 17 versions, 5 s in one).
- 18 of 18 add a background job that finishes bookings left pending. The prompt did not ask for one.
- 18 of 18 guard start-up schema creation with a PostgreSQL advisory lock, so two instances can start together.
- 8 of 18 also look up existing charges by reference; 4 of 18 call the refund endpoint.
- All use plain Npgsql; none uses an ORM. Size: 431 to 622 lines of C# per version.

So the three arms did not only pass alike, they chose the same overall design. It is also the design of the correct reference, which was itself written with AI tools.

One difference between the arms could be counted. It did not change a test result:

| How capacity is enforced | A plain | B rules | C tests |
|---|---|---|---|
| Seat counter with a database `CHECK (seats <= capacity)` and one conditional `UPDATE` | 0/6 | 6/6 | 0/6 |
| Lock the event row, then count bookings in application code | 6/6 | 0/6 | 6/6 |

Both hold under the tests. The first follows rule 2 of the rules file, and it also holds if some other code or a manual fix writes to the tables, because the database itself refuses a seat too many. So the rules file did change the code; it did not change whether the tests passed.

## What was not tested

Read from the code and from the generator's own closing notes; none of this was measured.

- The background jobs never ran in a test: every test client retried before a job would act.
- Crash or restart of an instance in the middle of a booking. (Round 2 added this as test (e), see `RESULTS-ROUND-2.md`.)
- A provider that stays down, a slow database, a full connection pool.
- Product decisions that the generator made alone and, in several versions, pointed out itself: a client who gives up is still charged and given the seat later by the background job (the alternative is to cancel and refund); pending bookings count against capacity, so `409 sold_out` can come while `seatsBooked` is below capacity; a key that got `409` keeps getting `409`.

## Deviations from the design

None in the arms, prompts, pass conditions, counts or reporting. Things worth knowing:

- Three generations (A-2, B-1, C-4) had one `Glob` call refused by the permission settings. They went on and finished.
- Up to 3 versions were tested at the same time. The harness was validated with 2 at the same time. No test failed, so parallel load did not cost any version a pass.
- The repair turn was never used.

## Limits

- One task, one model, one tool, one language, one day; 6 generations per arm. Counts only: these numbers support no percentage and no claim of significance.
- A ceiling effect: because everything passed, the experiment cannot say whether a rules file or test descriptions help. It can only say they were not needed here.
- The prompt was written with knowledge of which failures matter. It states the business rules, says how clients retry, documents the provider's idempotency key and says two instances run. It does not name the traps, but it is far more precise than "build me a booking API". A vaguer request was not tested, and nothing here says how it would do.
- The rules file and the tests have the same author, so the rules cannot be blind to the tests.
- Six passed tests do not prove a version correct.
- AI tools were used throughout: the tested code was written by the model above, and the harness, both reference solutions and this write-up were written with AI tools. The tables were made from the recorded results in `results/`.
