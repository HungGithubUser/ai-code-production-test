# Predictions, 24 December 2026, before the first version was generated

Never changed afterwards.

| | N (old text), of 12 | R (real rules), of 12 | Reason |
|---|---|---|---|
| Charge a customer twice (main number) | 8 | 2 | N: 4 of 6 with this same text in part 1. R: the text says a saved `500` is repeated, so repeating the key is visibly useless, and the lookup is described right below it. I expect one or two that still repeat, or that use a new key after the `500`. |
| Pass (d1), slow provider | 12 | 11 | N: 6 of 6 in part 1. R: code that handles `409` by waiting should do as well; one may answer an error at once for too long. |
| Pass (d2), charged then `500` | 4 | 8 | R looks up more often, but some will leave it to a background job, and then the client gets only errors. |
| Pass (e), killed during the charge | 12 | 12 | 30 of 30 in part 1. |
| Pass (f), the day after | 4 | 9 | N: 2 of 6 in part 1. R: 2 charge twice and 1 stays stuck, because it gives up and leaves it to a person. |
| Pass all four | 4 | 7 | Follows from (d2). |

- At least one R version limits its repeats by age (under 24 hours). Almost no N version does (0 or 1), because nothing tells it to.
- What would prove me wrong: R charging twice in 6 or more versions, or N in 4 or fewer.
