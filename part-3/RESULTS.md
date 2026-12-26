# Results, part 3: does a newer or bigger Claude model charge twice less often?

Run on 26 December 2026. Design and predictions were written before the first version was generated: `DESIGN.md`.

## Verdict

**No, not in this test.** With the old request, the biggest model (Opus 5.6) charged customers twice in 5 of 6 versions. That is no clear difference from Sonnet 5.6 in part 2 (11 of 12) or from the older Sonnet 4.6 (6 of 6).

**The smallest model was the exception.** Haiku 5.5 charged nobody twice (0 of 6). That is a clear difference by the rule set before the test. But it was not the better service: only 2 of its 6 versions passed all four tests, 3 told a charged customer only "error", and 1 never booked anyone.

**With the provider's real rules in the request, double charges almost disappeared:** 1 of 18 versions in this part, 0 of 12 in part 2. There is no clear difference between models there.

## Results

Part 2 used one model, `claude-sonnet-5-6`. Its rows are from 24 December and were not run again. All other rows: 6 new versions each. Each version is in one of the first four columns.

| Model | Request | Charged twice | Only other errors | Never booked anyone | Passed all four | Did not build at first |
|---|---|---|---|---|---|---|
| Haiku 5.5 | old | **0 of 6** | 3 | 1 | 2 | 0 |
| Sonnet 4.6 (older) | old | **6 of 6** | 0 | 0 | 0 | 2 |
| Opus 5.6 | old | **5 of 6** | 1 | 0 | 0 | 0 |
| *Sonnet 5.6, part 2* | *old* | *11 of 12* | *0* | *0* | *1* | *0* |
| Haiku 5.5 | real rules | **0 of 6** | 3 | 0 | 3 | 1 |
| Sonnet 4.6 (older) | real rules | **1 of 6** | 2 | 0 | 3 | 0 |
| Opus 5.6 | real rules | **0 of 6** | 0 | 0 | 6 | 0 |
| *Sonnet 5.6, part 2* | *real rules* | *0 of 12* | *3* | *0* | *9* | *0* |

- **Did not build:** 3 of 36 at first (haiku55-R-3, sonnet46-N-3, sonnet46-N-4). Each built after its one repair turn and is counted in the other columns. None stayed broken.
- **Counted by the rule fixed before the test:** Sonnet 4.6 with the real rules is 2 before the code is read, and 1 after. R-6 refuses to repeat a charge after 23 hours. The test removes the keys early to simulate a day, so its double charge would not happen after a real day. It fails two other tests.
- **Never booked anyone:** haiku55-N-2 has a syntax error in its SQL and answers `500` to every booking. The frozen tests called this a pass (no booking, no charge). With the frozen rule alone, Haiku "passed" 3 of 6. I found this after round 1 and then checked every version of parts 2 and 3: it is the only one.

Versions that pass each test (all 3 runs):

| Model | Request | Slow provider (d1) | Charged, then `500` (d2) | Killed during the charge (e) | The day after (f) |
|---|---|---|---|---|---|
| Haiku 5.5* | old | 3 | 3 | 6 | 6 |
| Sonnet 4.6 | old | 1 | 0 | 6 | 0 |
| Opus 5.6 | old | 6 | 0 | 6 | 1 |
| Haiku 5.5 | real rules | 3 | 5 | 6 | 6 |
| Sonnet 4.6 | real rules | 3 | 4 | 6 | 4 |
| Opus 5.6 | real rules | 6 | 6 | 6 | 6 |

*Each number in this row includes the version that never booked anyone.

## Is it really the same fault?

Yes. I read the provider log and the charge code of all 13 versions that charged twice in a run. All double charges happened in (f). Each version sent the charge again with the same key and never looked it up after the `500`. When the key was gone, that repeat was a new charge. This is the fault of part 2.

- **Who sends the repeat differs.** In Opus 5.6 the service's own background job does it. Sonnet 4.6 wrote no background job in any version: the second charge comes when the customer tries again a day later with the same key.
- **The unused lookup.** Two of the five Opus versions that charged twice have lookup code, but not at the place that matters: N-4 uses it only after a "declined" answer, N-3 only for a refund. N-2 uses it in its background check, and did not charge twice.
- **Why Haiku 5.5 did not.** All 6 versions with the old request have code that looks the charge up. In the 5 that work, the log shows a lookup that found the first charge and no second one.
- **Not the harness.** The controls ran in both rounds on both stacks, and all 12 control results were as expected: A-1 passed all, A-3 and the naive service charged twice. No harness errors.

**The old request is partly wrong.** It says that a repeated key never charges again. The strict provider forgets keys after a day, as Stripe's documentation allows. Opus and Sonnet trusted the text. So this measures "does the model check what it is told?", not "can it write payment code?".

## What 6 per cell can and cannot show

- **Can:** a very large gap. Haiku against Sonnet 5.6 with the old request: 0 of 6 against 11 of 12, Fisher p = 0.0004. Against Sonnet 4.6: 6 apart, p = 0.002. Against Opus: 5 apart, p = 0.015. Without the version that never booked (0 of 5) the Opus comparison is still p = 0.015.
- **Weak spot:** there are 12 comparisons. The 0.015 against Opus alone could be luck; the other two are much less likely to be.
- **Cannot:** rank the models. Opus 5 of 6, Sonnet 4.6 6 of 6 and Sonnet 5.6 11 of 12 are the same result here. So are 0, 1 and 0 of 6 with the real rules.
- **Cannot:** say that Opus is best with the real rules. It passed 6 of 6, Haiku and Sonnet 4.6 3 of 6. That is 3 apart, below the limit of 5.
- **Same setting, not the same work.** All ran at effort "medium", but Haiku wrote about 73,000 output tokens per version, Sonnet 4.6 about 82,000, Opus about 24,000. More work may be part of why Haiku did better. It is not enough alone: Sonnet 4.6 wrote as much and charged twice in every version with the old request. Other effort levels were not tested.
- One task, one vendor, one kind of `500`, a lookup that is never late, a test provider that is not Stripe. No tests, review or command line for the model.

## Predictions

| | Predicted, charged twice | Found |
|---|---|---|
| Haiku 5.5, old / real rules | 6 / 2 | 0 / 0 |
| Sonnet 4.6, old / real rules | 6 / 1 | 6 / 1 |
| Opus 5.6, old / real rules | 4 / 0 | 5 / 0 |

- Wrong: Haiku; "no clear difference between models"; "every model has fewer double charges with the real rules" (Haiku had none to lose).
- Wrong: "at most 2 do not build, both from Haiku". It was 3, two of them Sonnet 4.6.

## Changes after the freeze

Full list with times and reasons: `CHANGES.md`. The important ones:

1. **Sonnet 4.6 got 90 minutes instead of 30.** R-1 and N-3 were stopped at 30 minutes without a file. Their logs show real work: full answers of 32,000 tokens, thinking only. That is a stop of the set-up, not a result; both attempts are kept, and each got the one new try the design allows. The limit covers all 12 versions; three had already finished within 30 minutes and were kept. Decided before any test had run.
2. **Two test rounds instead of one,** each with all controls.
3. **The repair turn got the full compiler message.** The frozen script had cut it off.
4. **"Never booked anyone" was added** after round 1.

sonnet46-N-4 gave different results in d1 (fail, pass, fail). Repeated alone it failed 3 of 3. Its group does not change.
