# Part 2: the same request with the provider's real rules

**Result:** with the old request, 11 of 12 versions charged customers twice. When the request stated the provider's real rules, none of 12 did, but 3 of those 12 failed another test. The new request states the very rules that the tests check, so this shows that the AI used rules it was given, not that it finds them itself.

| Versions out of 12 | Old request (N) | Real rules (R) |
|---|---|---|
| Charged a customer twice | 11 | 0 |
| Other failure: booked and charged once, but the client got only errors (d1) | 0 | 3 |
| Passed (d1), (d2), (e) and (f) | 1 | 9 |

Predictions, common faults, excluded runs and all limits: `RESULTS.md`.

## Prompts

- **N:** `prompts/plain.md`, byte for byte the detailed request of round 1.
- **R:** `prompts/plain-real-rules.md`. One line about repeated keys is replaced by four. To see the difference: `git diff --no-index part-2/prompts/plain.md part-2/prompts/plain-real-rules.md`

## Harness changes

The tests, both providers, the runner image and `build.js` are byte for byte those of round 3. New here: `generate-part2.js` (another list of prompts), `run-part2.sh` (all versions share one runner container and one PostgreSQL) and `report-part2.js`.

## Check the recorded results

From the repository root; needs only Node:

```sh
node part-2/tools/recount.js          # counts from runs.log
node part-2/harness/report-part2.js   # counts from results/strict/
node part-2/tools/verify.js           # hashes of the frozen and the generated files
```

## Run it again

On Linux or inside WSL, with Docker, from this folder. A run overwrites that version's file in `results/strict/`, unless you set `SUFFIX=-rerun1`.

```sh
cd part-2
sh harness/run-part2.sh setup
sh harness/run-part2.sh build N-8=generated/N-8 R-6=generated/R-6
SUFFIX=-rerun1 sh harness/run-part2.sh run short 2 N-8 R-6   # (d1), (d2), (e): 3 runs each
SUFFIX=-rerun1 sh harness/run-part2.sh run f 2 N-8 R-6       # (f): about 20 minutes
sh harness/run-part2.sh cleanup
```

The projects can ask for `Npgsql 10.0.*`, so a later build can use a newer version. The version used is in each result file. To check the set-up, A-1, A-3 and both references ran first (`setup-check.log`). Their code is in `../generated/` and `../reference/`; copy it into this folder to repeat that.

## What was changed for this public copy

- The tool's session id was removed from the 24 `_generation.json` files, so their hashes in `generated.sha256` no longer match. All other generated files are unedited.
- Docker ids were removed from `setup-check.log`.
- `DESIGN.md` is frozen, so it still says "nothing here is published".

The freeze is self-recorded. `report-part2.js` was written after it and is not in `FREEZE.txt`.

## Limits

One model, one task, 12 versions per group, and a test provider that follows Stripe's documentation but is not Stripe. The 24 hours are simulated by removing the keys early. The new text was written with part 1's results known.
