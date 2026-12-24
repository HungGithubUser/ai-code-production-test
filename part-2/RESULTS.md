# Results, part 2: does it help to state the provider's real rules?

Run on 24 December 2026 (UTC). Design and predictions were written before the first version was generated: `DESIGN.md`, `predictions.md`.

**Yes, in this test.** The new request states the rules that these tests check, so this shows that the AI used rules it was given, not that it finds them itself. Without the rules, 11 of 12 versions charged customers twice. With them, none did, but 3 of 12 failed another test.

## Results and predictions

Strict provider only. `tools/recount.js` counts `runs.log`; `harness/report-part2.js` agrees from the result files.

| | Old text (N): found (predicted) | Real rules (R): found (predicted) |
|---|---|---|
| Passed all four tests | 1 (4) | 9 (7) |
| Charged twice | 11 (8) | 0 (2) |
| Other failure only | 0 | 3 |
| Pass d1, slow provider | 12 (12) | 9 (11) |
| Pass d2, charged, then `500` | 1 (4) | 12 (8) |
| Pass e, killed during the charge | 12 (12) | 12 (12) |
| Pass f, the day after | 1 (4) | 12 (9) |

The direction held; most numbers did not. "At least one R version limits repeats by age" held (R-3, 23 hours).

All repeats of a version agreed. Fisher's exact test on "charged twice": p < 0.0001. The harness simulates 24 hours by removing keys early. None of the 11 versions limits its repeats by age, so all 11 count.

## Common faults

**1. Repeats the charge without looking it up (11 N).** The provider charged, then saved a `500`. The service gets that `500` until the key is removed; the next repeat charges again. N-8, shortened:

```csharp
if (result == ChargeResult.Unknown)
    // the recovery job repeats the charge with the same key
    await store.ReleaseAsync(booking.Id, leaseToken);
```

N-9 and all R versions look the charge up before a new charge can be made. In d2 and f, 8 of the 12 R versions first repeated the charge once with the same key, got the saved `500` again, and then looked it up. The other 4 R versions and N-9 looked it up right away.

**2. Answers `503` at once while the first request still runs (R-2, R-3, R-6).** The client used up its six tries. It was booked and charged once, never told. R-6, shortened:

```csharp
// Returns false if another request is working on this booking
await processor.TryProcessAsync(booking.Id);
// still pending: 503
```

## Excluded runs

R-12, tests d1, d2 and e: the containers stopped during run 3, before a result file was written. Runs 1 and 2 (both passed) and the unfinished run 3 are excluded; all three were repeated and passed. No harness errors, build repairs or regenerated versions.

New containers (same images and limits) ran the R-12 repeat and all of f. The four known versions had matched part 1 before the stop; not repeated.

## Limits

- One model (`claude-sonnet-5-6`), one task, 12 versions per group.
- Each version came from one prompt, without a command line, tests or review.
- The provider follows Stripe's documentation; it is not Stripe. One kind of `500`: the money was taken.
- The lookup is never late. All R versions can use a new key when it finds nothing, so a late lookup might still cause a second charge. Not tested.
- I knew part 1's results when I wrote the new text. The same kind of AI wrote tests, text and code.
- `report-part2.js` is not in `FREEZE.txt`; git shows it was committed before the first run.

## What a buyer may conclude

- Give the AI the provider's real rules on repeats, saved errors and key lifetime. Here the versions that had them never charged twice.
- Still test: 3 of 12 failed anyway.
- Check that the code looks up an unclear charge, and does not only repeat it.

**Not:** that AI code is safe with the rules in the prompt, that 11 of 12 AI-written payment clients charge twice, or that other models or tasks give these numbers.
