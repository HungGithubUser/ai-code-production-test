# Part 3: the same two requests, three other Claude models

**Result:** a newer or bigger model did not stop the double charges. The provider's real rules in the request almost did. The smallest model charged nobody twice, but it was not the better service.

| Model | Request | Charged twice | Only other errors | Never booked anyone | Passed all four tests |
|---|---|---|---|---|---|
| Haiku 5.5 | old (N) | 0 of 6 | 3 | 1 | 2 |
| Sonnet 4.6, older | old (N) | 6 of 6 | 0 | 0 | 0 |
| Opus 5.6 | old (N) | 5 of 6 | 1 | 0 | 0 |
| Haiku 5.5 | real rules (R) | 0 of 6 | 3 | 0 | 3 |
| Sonnet 4.6, older | real rules (R) | 1 of 6 | 2 | 0 | 3 |
| Opus 5.6 | real rules (R) | 0 of 6 | 0 | 0 | 6 |

Sonnet 5.6, from [part 2](../part-2/README.md) and not run again: 11 of 12 with the old request, 0 of 12 with the real rules.

**This is no ranking of models.** 6 versions per cell show only a very large gap. A difference of one or two means nothing here. `RESULTS.md` has the predictions (some were wrong), the fault in the code, and all limits. `CHANGES.md` has every change after the design was frozen.

## Files

- `prompts/`, the strict provider, the four tests and `build.js`: byte for byte those of part 2.
- `generated/<model>-<request>-<n>/`: the 36 versions. `before-repair/`: three versions that did not build at first. `stopped-at-time-limit/`: two attempts that wrote no file.
- `results/strict/`: raw results. `traces.txt`: the provider's log, short, for every version.

## Check the recorded results

From the repository root; needs only Node:

```sh
node part-3/tools/final-count.js    # the tables, from the raw results, checked against the run logs
node part-3/tools/never-booked.js   # versions that never charged anyone
node part-3/tools/verify.js         # hashes of the frozen and the generated files
```

`tools/recount.js` is the count script that was frozen with the design. It counts the version that never booked anyone as "passed", and the version that stops after 23 hours as "charged twice".

## Run it again

On Linux or inside WSL, with Docker, from this folder. `1` is the number of the test stack.

```sh
cd part-3
sh harness/run-part3.sh 1 setup
sh harness/run-part3.sh 1 build opus56-N-1=generated/opus56-N-1 opus56-R-1=generated/opus56-R-1
SUFFIX=-rerun1 sh harness/run-part3.sh 1 run short 2 opus56-N-1 opus56-R-1   # (d1), (d2), (e): 3 runs each
SUFFIX=-rerun1 sh harness/run-part3.sh 1 run f 2 opus56-N-1 opus56-R-1       # (f): about 25 minutes
sh harness/run-part3.sh 1 cleanup
```

The controls A-1, A-3 and `ref-naive` are in `../generated/` and `../reference/naive`; copy them into this folder to repeat that. A build can use a newer Npgsql than the tested one; the version used is in each result file.

## What was changed for this public copy

- Session ids and local paths were removed from the `_generation.json` files. All other generated files are unedited.
- One sentence of `DESIGN.md` named a private tool that checks the account's usage limit. It now says what the tool does. So the hash of `DESIGN.md` in `FREEZE.txt` does not match.
- Two entries of `CHANGES.md` were shortened for the same reason. The small scripts that only started the runs are left out.

The freeze is self-recorded: everything was published after the runs. The tests, the prompts, the code and this text were made with AI tools.
