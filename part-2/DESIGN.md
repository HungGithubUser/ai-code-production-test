# Design, part 2: does it help to state the provider's real rules?

Written on 24 December 2026, before any version was generated and before any run. Frozen by the hashes in `FREEZE.txt`. The freeze is my own record. Draft only: nothing here is published.

## Question

In part 1 the request said that a repeated `Idempotency-Key` never charges again. With a strict test provider that was not true, and 13 of the 18 versions from the detailed request charged twice.
**If the request states the provider's real rules, does the AI still write code that charges twice with the strict provider?**

## Two arms, 12 versions each

- **N (old text):** `prompts/plain.md`, byte for byte the detailed request of part 1.
- **R (real rules):** `prompts/plain-real-rules.md`. One line is replaced by four: answers are saved and repeated, also a `500`; `409` while the first request runs; `400` for other parameters; keys can be removed after 24 hours, and a repeat then charges again.

Nothing else differs. The R text states only how the provider behaves. It does not say that a `500` can come after a charge, and does not say "look the charge up first" or "stop before 24 hours". Both texts describe the lookup, `GET /charges?reference=`.

N is made new, not taken from part 1, so that both arms have the same day and the same tool version. No rules file and no test descriptions in either arm.

## Generation

As in part 1: `claude -p --model sonnet` with the same flags, a new empty directory each, write-only tools, no command line. `harness/generate-part2.js` differs from part 1's `generate.js` only in its list of prompts. The model ID that the tool reports must be `claude-sonnet-5-6`; if it is another one, generation stops.
Order N-1, R-1, N-2, R-2, and so on; three at once. One probe call first, to see that no personal instructions reach the model.
Every version counts. None is made again or left out. If the tool itself fails (no answer, an account limit, no files), that is recorded, the attempt is kept, and it is tried once more. A build failure gets one repair turn with `prompts/repair.md`; if it still fails, the version fails every test.

## Tests

Strict provider only. The files `provider-strict.js`, `run-strict.js`, `tests.js`, `provider.js`, `build.js` are part 1's, unchanged: (d1) slow provider, (d2) charged, then `500`, (e) killed during the charge, all 3 runs; (f) the day after, 3 customers. Pass conditions: `DESIGN-ROUND-3.md` and `DESIGN.md` of part 1.

**Different set-up:** all versions share one container (2.25 CPUs) and one PostgreSQL (0.75), instead of a container per version. (d1), (d2), (e): 3 versions at once. (f): 8 at once, because it is mostly waiting. To check this set-up, the known versions A-1 (passed all), A-3 (charged twice), `ref-correct` and `ref-naive` run first and must repeat their part 1 results.

## What is counted

1. **Main number:** versions per arm that charge a customer twice, in any test, both charges not refunded. For (f), the 24 hours are simulated by removing the keys early. So for each version that charges twice there, the code is read: if it would have stopped repeating before 24 hours, it is listed apart and not counted as a double charge. Both numbers are reported.
2. Versions per arm that pass (d1), (d2), (e), (f), and all four. A version passes a test only if it passes in all 3 runs.
3. For (f): what the customer got: the booking at the next try; settled later by the service (booked or refunded); stuck; charged twice.
4. From the code: does it look a charge up before it repeats an unclear one? Does it stop the repeats by age?

12 per arm is small. Counts are the result. Fisher's exact test (two-sided) on the main number is given as a note, not as the finding.

## Reruns

A failure that load alone could explain (a service that did not start, a harness error, runs of one version that disagree) is run again alone. Both results are kept and listed. The main result uses the first complete run, unless the first was a harness error.

## Known limits

One task, one model, two short periods in one day. The provider follows Stripe's documentation; it is not Stripe. One kind of `500`: the charge was made. The lookup is never late. I know part 1's results, and I wrote the new text knowing what the test checks. The same kind of AI wrote the tests, the text and the code.
