# AI-written backend code against production failures

**Result with a kind test provider:** 29 of 30 versions passed all seven tests. The one failure is a retry-timing case, described below. Passing these tests is not proof that the code is correct; see "Limits". The freeze times below are my own record. Write-up: [Is AI-written code ready for production?](https://hunggithubuser.github.io/reliable-backend/blog/ai-written-code-in-production.html)

**Result with a strict test provider (round 3), which answers like Stripe's documentation says:** 5 of 30 versions pass every round 3 test. 14 of 30 charge the customer twice: their background job repeats an unclear charge until the provider has removed the idempotency key (24 hours or more; simulated), and then it is a new charge. The other 11 end with the right money, but late or with an error to the client first; in two rarer cases, forced later, 10 of these 11 charge twice too. The AI was not told about these rules, and its request said the opposite, so this measures robustness, not disobedience. See "Round 3" below and `RESULTS-ROUND-3.md`.

**Result when the request states the provider's real rules (part 2, 24 new versions):** none of 12 charge twice, against 11 of 12 with the old request. 3 of those 12 still fail another test. The new request states the rules that the tests check. See `part-2/`.

**Result with three other Claude models (part 3, 36 new versions):** with the old request, Opus 5.6 charges twice in 5 of 6 versions, the older Sonnet 4.6 in 6 of 6, and Haiku 5.5 in 0 of 6. Haiku is not the better service: with that request only 2 of its 6 versions pass everything, and one never books anyone. With the real rules it is 0, 1 and 0 of 6. This is no ranking of models. See `part-3/`.

Without Docker you can check the recorded results: `node harness/verify-freeze.js` and `node harness/report.js refs`.

An AI coding tool (Claude Sonnet 5.6 through the Claude Code CLI) was asked 30 times for the same service: book a seat with limited capacity and take a payment. ASP.NET Core, PostgreSQL. It could write files but not run commands. Each version was then tested from the outside, with two instances on one database, 3 runs per test:

- (a) happy path
- (b) 30 customers at once for the last 5 seats
- (c1), (c2) the same request repeated, one after another and 8 at once
- (d1) a slow payment provider, so the client gives up and retries
- (d2) a provider that charges and then answers with an error
- (e) the service killed during the charge (round 2, one instance)

A version passes a test only if it passes in all 3 runs.

## Results (23 December 2026)

Versions out of 6 that pass.

| Round 1: way of asking | (a) | (b) | (c1) | (c2) | (d1) | (d2) | (e) |
|---|---|---|---|---|---|---|---|
| A plain request (`prompts/plain.md`) | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| B request + rules file | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| C request + test descriptions | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |

| Round 2: way of asking | (a) | (b) | (c1) | (c2) | (d1) | (d2) | (e) |
|---|---|---|---|---|---|---|---|
| D bare ticket (`prompts/ticket.md`) | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 | 6/6 |
| E ticket + rules file | 6/6 | 6/6 | 6/6 | 6/6 | 5/6 | 6/6 | 6/6 |

**The test payment provider of rounds 1 and 2 is kinder than Stripe**, which limits what (d1), (d2) and (e) show:

- After it charged and answered `500`, a repeat with the same idempotency key gets `201` and the charge. Stripe (API v1) saves the `500` and [repeats it](https://docs.stripe.com/api/idempotent_requests). In (d2), 25 of 30 versions sent that repeat in every run.
- While the first request is still running, a repeat with the same key waits and gets `201`. Stripe [answers `409`](https://docs.stripe.com/error-low-level). In (d1), 6 of 30 versions sent such a repeat. In (e), 25 of 30 sent the key again after the restart; the provider may still have been working on the first request.
- It ignores a changed amount or customer on a repeat. Stripe returns an error.

Round 3 tests the same 30 versions with a provider that follows those documented rules.

## Round 3: the strict provider (23 December 2026)

Only the tests that depend on the provider, 3 runs each, plus a new test (f): the charge is made and answered `500`, the customer stops, and later the provider removes its idempotency keys.

| Versions that pass | (d1) | (d2) | (e) | (f) the day after |
|---|---|---|---|---|
| Kind provider | 29 of 30 | 30 of 30 | 30 of 30 | not run |
| Strict provider | 23 of 30 | 5 of 30 | 30 of 30 | 16 of 30 |

The 14 that fail (f) charge twice. The 5 that pass everything look the charge up before they charge again. `reference/correct` fails (d2) and (f) too: it was only correct for the kind provider. Design, written before the runs: `DESIGN-ROUND-3.md`.

## Two rarer cases, forced (26 December 2026)

The 14 versions that fail (f) are left out here. The other 16 were put in two rarer cases. Both start like (f): the strict provider makes the charge and answers `500`.

| Versions out of 16 that ended with two charges | |
|---|---|
| The client asks every 5 s until the provider has removed the key | 8: D-1, D-2, D-4, D-5, D-6, E-1, E-3, E-5 |
| The service is off for a day, and the client asks as soon as it is back | 6 in 3 of 3 runs: D-1, D-2, D-3, D-4, D-6, E-3; and E-6 in 1 of 3 |
| The service is off for a day, and the client asks a minute after it is back | 0 |
| In at least one of these | 10 |

- The 5 versions that pass every round 3 test (A-1, A-2, B-2, B-3, C-1) charged once every time. So did E-2.
- "Ended with two charges" means that both were kept. D-5 (both ways of asking) and D-1 (a minute later) also charged a second time after the day off, but refunded one of the two, in all 3 runs.
- **An earlier test of "service off" is not in the counts.** It removed the keys but took seconds, so the services' own time limits had not passed. That was unfair to E-2, which stops charging 10 minutes after the booking was made, and it gave 11 versions instead of 10. The case was run again on all 16 with the times in the database moved back. The plan for that run predicted 10 versions for "as soon as it is back" and 0 for "a minute later"; the first was wrong.

Limits: the first case is one run with 3 customers per version, the second is 3 runs with one customer each. The key was removed after 15 minutes, not 24 hours. The day off is simulated: every timestamp in the service's database is moved back 25 hours. How often these cases happen was not measured; both need a charge that was answered with `500`.

`harness/forced/` holds the scripts, `results/forced/` one file per version and case. The scripts were rewritten for reading after the recorded runs, and the recorded files got clearer field names; the values are unchanged. As a check, the rewritten scripts were then run from a fresh clone for B-2, D-4, D-5 and E-2, both cases (`*-rerun1.json`): the same results. Only details differ: some second charges came a few seconds earlier, and some runs had one provider call more or fewer.

```sh
node harness/forced/report-forced.js       # the counts per version, from the recorded files (needs Node)

# on Linux or inside WSL, with Docker, from the repository root
export SUFFIX=-rerun2                      # keeps the recorded files; leave it out to overwrite them
sh harness/forced/run-all.sh setup
sh harness/forced/run-all.sh build B-2 D-4 D-5 E-2
sh harness/forced/run-all.sh run service-off B-2 D-4 D-5 E-2     # about 8 minutes
sh harness/forced/run-all.sh run keeps-asking B-2 D-4 D-5 E-2    # about 18 minutes
sh harness/forced/run-all.sh cleanup
```

Without version names, `build` and `run` take all 16, 4 at a time (`JOBS=8` changes that).

## Part 2: the same request with the real rules (24 December 2026)

The plain request was given 12 times unchanged, and 12 times with its wrong line about repeats replaced by the strict provider's rules. Strict provider only.

| Versions out of 12 | Old request | Real rules |
|---|---|---|
| Charged a customer twice | 11 | 0 |
| Other failure, (d1) | 0 | 3 |
| Passed (d1), (d2), (e) and (f) | 1 | 9 |

Everything about it is in [`part-2/`](part-2/README.md).

## Part 3: three other models (26 December 2026)

The same two requests, the same strict provider and the same four tests. 6 new versions per model and request. Sonnet 5.6 was not run again: its rows are those of part 2.

| Charged a customer twice | Old request | Real rules |
|---|---|---|
| Haiku 5.5 | 0 of 6 | 0 of 6 |
| Sonnet 4.6 (older) | 6 of 6 | 1 of 6 |
| Opus 5.6 | 5 of 6 | 0 of 6 |
| Sonnet 5.6 (part 2) | 11 of 12 | 0 of 12 |

The other failures, and what 6 versions cannot show, are in [`part-3/`](part-3/README.md).

## Notes on rounds 1 and 2

Round 2 was designed after round 1's result was known. Its ticket leaves out the business promises, the client retry rules and the fact that two instances run. Test (e) was added in round 2 and run on all 30 versions.

The one failure: E-2 on (d1), 0 of 3 runs. While the first slow charge is running, a retry gets `503 booking_pending` with `Retry-After: 5`. The test client ignores that header, retries every 0.5 s and stops after 6 attempts. The booking is then confirmed and charged once. That fails the frozen pass condition, so it is counted as a failure. The timing decides: a repeat of this test on 25 December 2026, in Linux containers, passed 1 of 3 runs, which is still a failure by the same rule.

The same harness fails a deliberately naive version on (b) to (e) in 3 of 3 runs.

The rules file is `prompts/PRODUCTION-RULES.md`. It changed the code (capacity enforced by a database `CHECK`: 12 of 12 versions with it, 0 of 18 without) but not the test results.

Details: `RESULTS.md` (round 1), `RESULTS-ROUND-2.md`, `RESULTS-ROUND-3.md`. Designs, frozen before generating: `DESIGN.md`, `DESIGN-ROUND-2.md`, hashes in `FREEZE*.txt` (`node harness/verify-freeze.js`). Both design files carry a marked correction; the script undoes it before it checks the hash. **The freeze is self-recorded:** everything was published in one commit after the runs, so the hashes show that the files match the list, not when the list was made.

## Layout

`prompts/` what the tool was asked · `harness/` tests, provider double, build, run, report (Node, no dependencies) · `reference/correct`, `reference/naive` check the harness · `generated/<arm>-<n>/` the 30 versions, unedited · `results/` raw results · `harness/strict/`, `results/strict/` round 3 · `harness/forced/`, `results/forced/` the two rarer cases · `part-2/` the 24 versions of part 2, with their own prompts, harness and results · `part-3/` the 36 versions of part 3, in the same way.

## Run it again

Needs Node 20+, the .NET 10 SDK (or a later SDK plus the ASP.NET Core 10 runtime), and Docker. The harness calls Docker through `wsl` (Windows with Docker in WSL); run the two `docker` lines inside WSL. On Linux (or macOS, not tested), put an executable file named `wsl` with these two lines on your `PATH`, so that no harness file has to change (a changed file makes `verify-freeze.js` report `MISMATCH`):

```sh
#!/bin/sh
shift; exec "$@"
```

13 of the 30 versions ask for `Npgsql 10.0.*`, so a later build can use a newer version than the tested one. The version used here was not recorded.

```sh
docker run -d --name aicode-pg -e POSTGRES_PASSWORD=pw -p 127.0.0.1:5599:5432 \
  --tmpfs /var/lib/postgresql/data postgres:17-alpine -c max_connections=400 -c fsync=off

node harness/build.js reference/naive ref-naive   # builds in .build/
node harness/run.js ref-naive 3                   # tests (a) to (d2), writes results/ref-naive.json
node harness/run-e.js ref-naive 3                 # test (e), writes results/e-ref-naive.json
node harness/build.js generated/E-2 E-2 && node harness/run.js E-2 3
node harness/report.js refs && node harness/report-round2.js

docker rm -f aicode-pg
```

`PG_CONTAINER`, `PG_PORT` and `PG_PASSWORD` override the defaults. The password is for a throwaway local container. A run overwrites that version's file in `results/`.

## Limits

One task, one tool, one maker of models; one model in rounds 1 to 3 and part 2, three others in part 3. 6 versions per way of asking (12 in part 2), so counts only. Almost everything passed in rounds 1 and 2, so those tests cannot rank the five ways of asking. Passing seven tests is not proof of correctness. Both requests fix the HTTP contract, including an `Idempotency-Key` header; a request with no contract was not tested. Listing that header and the provider's own key is a strong hint at the answer.

In rounds 1 and 2 every test client retries; a client that never comes back was not tested. In (a) to (d2) of rounds 1 and 2 no background job had to finish a booking, and (e) does not show whether the client's retry or the job did.

AI tools wrote the tested code, the harness, both reference solutions and this write-up, so the code and the tests can miss the same problem. Earlier texts called the references "hand-written"; that is corrected here. Session ids and local paths were removed from the recorded files.

MIT licence. By Duong Quang Hung, [Reliable Backend](https://hunggithubuser.github.io/reliable-backend/en.html).
