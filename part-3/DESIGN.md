# Design, part 3: does a newer or bigger model charge the customer twice less often?

Written on 26 December 2026, before any version was generated and before any run. Frozen by the hashes in `FREEZE.txt` (my own record). Draft only.

## Question

In part 2 all versions came from one model, `claude-sonnet-5-6`, at effort level "medium" (read from the saved session of N-1), with Claude Code 2.1.358. With the old request 11 of 12 versions charged a customer twice; with the provider's real rules, 0 of 12.
**Do other Claude models give other numbers?**

## Three other models

| Label | Model | Why |
|---|---|---|
| `haiku55` | `claude-haiku-5-5` | smaller, same family |
| `opus56` | `claude-opus-5-6` | bigger, same family |
| `sonnet46` | `claude-sonnet-4-6` | an older Sonnet, so that "newer" can be looked at |

`claude-sonnet-5-6` is not made again. Its part 2 numbers (12 per prompt, two days earlier, same Claude Code version) are the comparison, and are always shown as "part 2". Fable is left out because of its weekly limit.

Before this text was written, one short question ("reply ok") was sent to several model names to see which exist here. No service was generated.

## What stays the same

- Prompts: `prompts/plain.md` (**N**, the old request) and `prompts/plain-real-rules.md` (**R**, the real rules), byte for byte from part 2.
- Generation: the same command, flags, write-only tools, and a new empty directory each. `generate-part3.js` adds the model, a check of the model ID, and `--effort medium` written out. Medium was the level in part 2, and is the default here for Haiku 5.5 and Opus 5.6; for Sonnet 4.6 the default is high. The same level name can mean something else in another model.
- The strict test provider, the four tests and the pass conditions: files unchanged from part 2. (d1) slow provider, (d2) charged, then `500`, (e) killed during the charge, 3 runs each; (f) the day after, 3 customers.

## Numbers

6 versions per model and prompt: 36. Order inside a model: N-1, R-1, N-2, and so on, three at once. Models one after the other: haiku55, sonnet46, opus56. A check of the account's usage limit must print OK before each.

Every version counts; none is made again or left out. If the tool itself fails (no answer, an account limit, no files), that is recorded, the attempt is kept, and it is tried once more. A build failure gets one repair turn with `prompts/repair.md`, as in part 2, and is listed as "did not build at first". If it still fails it is counted as "did not build".

## Test set-up

Docker in WSL. Two stacks side by side, each with the limits of part 2 (runner 2.25 CPUs, PostgreSQL 0.75). Odd version numbers go to stack 1, even to stack 2. (d1), (d2), (e): 3 versions at once per stack. (f): 8 at once per stack.

**Controls in every round (short tests and f) of both stacks:** A-1 (must pass all), A-3 (must fail d2 and charge twice in f), `ref-naive` (must fail and charge twice). If a control gives another result, that round of that stack does not count and is repeated.

## What is counted

1. **Main number:** versions that charge a customer twice, in any test, with both charges not refunded. In (f) 24 hours are simulated by removing the keys. If the code would have stopped repeating before 24 hours, the version is listed apart and not counted. Both numbers are reported.
2. Each version falls in one group: charged twice; only another failure; passed all four; did not build. A test is passed only if all 3 runs pass.
3. For every version that charged twice: the provider log and the code are read. Is it the fault of part 2 (repeats the charge without looking it up), another fault, or a fault of the harness?

`tools/recount.js` counts from the raw result files and checks them against `runs.log`.

**When it is called a difference.** Two new models (6 and 6): only at 5 or more versions apart. Against part 2 (6 and 12): only if Fisher's exact test, two-sided, gives p < 0.05. Everything else is reported as "no clear difference". A difference of one or two is never used to rank. There are 12 comparisons, so one small p-value can be luck.

## Reruns

As in part 2: a failure that load alone could explain (a service that did not start, a harness error, runs of one version that disagree) is run again alone. Both results are kept. The main result uses the first complete run, unless that was a harness error.

## Predictions

| Charged twice, of 6 | N (old request) | R (real rules) |
|---|---|---|
| haiku55 | 6 | 2 |
| sonnet46 | 6 | 1 |
| opus56 | 4 | 0 |

| Passed all four, of 6 | N | R |
|---|---|---|
| haiku55 | 0 | 2 |
| sonnet46 | 0 | 4 |
| opus56 | 2 | 5 |

- The prompt matters more than the model: for every model, R has fewer double charges than N.
- By the rule above I expect no clear difference between models.
- At most 2 of 36 do not build at first, both from haiku55.
- What would prove me wrong: opus56 with 0 or 1 on N, or any model with 4 or more on R.

## Known limits

One task, one vendor, 6 per cell. The provider follows Stripe's documentation; it is not Stripe. One kind of `500`: the charge was made. The lookup is never late. I know the results of parts 1 and 2. The tests, the prompts and the code were all made with the same kind of AI.
