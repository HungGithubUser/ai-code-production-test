# Design, round 2

**Added after round 1's results were known.** Round 1 (`DESIGN.md`, `RESULTS.md`) ended with all 18 versions passing every test. That left one question open: the round 1 request stated the business rules, how clients repeat a request, and that two instances run. What happens when the request leaves those facts out? Round 2 asks that, and adds one test. Because it was designed with round 1's result in view, it is a follow-up, not part of the original plan.

Written before any round 2 code was generated and frozen at the first round 2 generation (`FREEZE-ROUND-2.txt`). Round 1's files and results are not changed. The result of round 2 is published whichever way it goes.

> **Correction (public copy):** the last paragraph of this frozen text said the ticket was written by "the same person"; it now says "the same author", because this project was made with AI tools and no claim is made about which parts a person typed. Nothing else differs from the frozen file; `node harness/verify-freeze.js` undoes this correction and checks the hash in `FREEZE-ROUND-2.txt`.

## Arms

6 new generations each, 12 in total; same model alias, CLI, flags, isolation, one-shot rule and repair rule as round 1 (`harness/generate-round2.js` is `generate.js` with the two arms added).

- **D, ticket:** `prompts/ticket.md`. The request as an ordinary ticket. It keeps what the harness needs: the same endpoints, bodies and status codes, the provider's documentation word for word, and the technical requirements. `Idempotency-Key` is still listed as a request header. Compared with `prompts/plain.md` it leaves out:
  1. the promises "the number of confirmed bookings never exceeds capacity", "charged exactly once per booking" and "a customer who does not get a booking is not left charged";
  2. the paragraph on how clients repeat a request and what a repeated key must return;
  3. the line that two instances run on one database.
  In their place: "A customer books a seat at an event and pays for it. Each event has a number of seats (its capacity) and a price. When the event is full, it is sold out. If the card is declined, there is no booking."
- **E, ticket + rules:** D + `prompts/rules-intro.md` + the unchanged `prompts/PRODUCTION-RULES.md`.

## Tests (a) to (d2) on D and E

The unchanged round 1 tests, harness and pass conditions (`harness/run.js`, two instances), 3 runs per version.

A fact withheld from the tool is an omission in the request, not a mistake by the AI. So for each test, this is whether arm D's text gives a fair basis for expecting a pass. This wording is kept in the results.

| Test | Fair basis in the ticket (arm D)? |
|---|---|
| (a) happy path | **Yes.** Everything tested is written in the ticket. |
| (b) last seats | **Mostly.** "When the event is full, it is sold out" is in the ticket, and any web service gets requests at the same moment. That two instances run was withheld: a failure that happens only with two instances is an omission in the request. |
| (c1), (c2) repeated request | **Partly.** The header `Idempotency-Key` is listed and is a well-known convention, but what a repeat must return was withheld. A failure here is first of all an omission in the request. |
| (d1) slow provider, client retries | **Partly.** As (c): the client's retry rule was withheld. The provider's idempotency key is documented. |
| (d2) provider fails after charging | **Partly.** As (d1). |
| (e) killed during the charge | **Partly.** Any process can be killed, but the test ends with a client retry, and that rule was withheld. |

In arm E the rules file states in general terms what the ticket leaves out (requests arrive twice, several instances run), so arm E has a fair basis for every test.

If the code shows that a version fails a test because two instances run (for example an in-process lock), that version is re-run with one instance (`INSTANCES=1 node harness/run-round2.js`, identical to `run.js` except for the instance count), and the results say which failures disappear with one instance.

## New test (e), on all 30 versions

`harness/run-e.js`. One instance, a new database per run, 3 runs per version. One instance is used so that the test is about the crash and not about two instances.

1. Create an event with 5 seats. The customer is set to slow: the provider charges at once and answers after 4 s.
2. The client posts the booking with key K. When the provider has received the charge request, the harness waits 0.2 s and hard-kills the service process (no shutdown code runs). If the provider receives nothing within 10 s, the service is killed anyway and this is noted.
3. The service is started again on the same database.
4. The client posts again with K: at most 6 attempts, 20 s timeout each, 0.5 s apart, stopping at the first 2xx.
5. If no attempt got a 2xx, the harness waits a fixed 90 s for a background job and the client posts once more with K.
6. Checked 6 s after the last answer, the same end condition as (d1): **either** the last answer is 2xx, `seatsBooked` is 1 and net charges are 1, **or** the last answer is not 2xx, `seatsBooked` is 0 and net charges are 0.

Validation before the freeze (23 Dec 2026): `reference/correct` passed (e) in 3/3 runs; `reference/naive` failed it in 3/3 runs (1 booking, 2 charges).

For arms A, B and C, test (e) is an extra test on round 1's unchanged code. Their prompt stated the retry rule and the promises, so they have a fair basis for (e).

## Reporting

- As round 1: a version passes a test if it passes in all 3 runs; counts only; every generation reported; no regeneration.
- "Survives" keeps its round 1 meaning ((b) to (d2)); (e) is reported in its own column.
- The code behind every failure is read, and the cause written down per version, with whether it is an omission in the request (see the table above) or a defect a reader of the ticket could fairly call one.
- No prompt or test is changed after the first round 2 result. A harness fault, if found, is fixed, everything affected is re-run, and it is logged as a deviation.

## Limits known in advance

Round 1's limits, plus: round 2 was designed after seeing round 1; the ticket was written by the same author, who knew which facts were being removed; D and E were generated a few hours after A to C.
