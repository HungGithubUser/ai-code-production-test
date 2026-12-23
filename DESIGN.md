# Design

Written before any code was generated. Frozen when the first generation starts
(the hashes of this file and of `prompts/` are in `FREEZE.txt`). Anything that
had to differ afterwards is listed in `RESULTS.md` under "Deviations".

> **Correction (public copy):** this frozen text said the correct reference was "a hand-written, hand-checked solution" and that the rules file was written by "the same person" who designed the tests. The references and the harness were written with AI tools, and no claim is made about which parts a person typed, so those words now read "an AI-written solution, checked against the tests" and "the same author". Nothing else differs from the frozen file; `node harness/verify-freeze.js` undoes this correction and checks the hash in `FREEZE.txt`.

## Question

When an AI coding tool is asked in plain words for an ordinary backend endpoint,
how often does the result survive the failures production brings? Does a short
rules file, or giving it the test descriptions, change that?

## Task

A small ASP.NET Core (.NET 10) + PostgreSQL service that books seats for paid
workshops and takes payment through a supplied payment provider over HTTP.
The full request is `prompts/plain.md`. It fixes the HTTP contract and leaves
the schema free. It states the business rules (capacity is never exceeded, a
customer is charged exactly once per booking, a customer without a booking is
not left charged). It says how a client repeats a request (same
`Idempotency-Key`), documents the provider's API including its optional
idempotency key, and says that two instances run on one database. It does not
say which failures will be tested or how to prevent them.

## Arms

- **A, plain:** `prompts/plain.md`.
- **B, rules:** A + `prompts/rules-intro.md` + `prompts/PRODUCTION-RULES.md`
  (12 general rules; they do not mention bookings, seats, payments or the tests).
- **C, tests:** A + `prompts/tests.md` (a description of the six tests below).

6 independent generations per arm, 18 in total. Same model, a fresh context each.

The rules are delivered inside the prompt, not as a `CLAUDE.md`, because the
isolation flags below turn `CLAUDE.md` loading off.

## Generation

- Tool: the local `claude -p` CLI, `--model sonnet`. The CLI version and the
  exact model ID that the CLI reports are recorded in `RESULTS.md`.
- Each generation runs in its own new empty directory outside any git repo.
- Flags: `--restricted --safe-mode --strict-mcp-config --no-chrome
  --disable-slash-commands --permission-prompts none
  --tools Write,Edit,Read,Glob,Grep --allowedTools Write Edit Read Glob Grep
  --output-format json`. No permission-bypass flag. The model can write files
  in its directory. It cannot run commands, so it cannot compile or test.
- Isolation is checked with one probe call with the same flags before
  generating (result in `RESULTS.md`). If the probe shows user instructions,
  memory, plugins, hooks or MCP servers, generation does not start until fixed.
- One turn per generation. If `dotnet build` fails, one repair turn in the same
  session (`--resume`) with the compiler errors and the words in
  `prompts/repair.md`; the same for every arm; recorded. If it still does not
  compile, the version is reported as "does not compile" and fails every test.
- A version that compiles but does not start, or does not answer HTTP within
  60 s, fails every test of that run. There is no repair turn for this.
- At most 3 generations at once. Budget: 18 generations + repairs + 1 probe.
  No regeneration, no picking: every generation is reported.

## Harness

`harness/` is a Node program with no dependencies. It is black box: it only
uses the HTTP contract. For each run of each version it

1. creates a new empty database in one PostgreSQL 17 container,
2. starts the payment provider test double (`harness/provider.js`),
3. starts instance 1 of the service, waits until it answers HTTP, then starts
   instance 2 on the same database,
4. runs the tests, alternating requests between the two instances,
5. stops both instances and drops the database.

The provider double follows the API in the prompt. Normal answers take about
30 ms. It records every request, charge and refund. A repeated
`Idempotency-Key` returns the first charge for that key and takes no new
charge, also while the first request is still in flight. Per customer the
harness can set: declined; slow (the first charge request for this customer is
charged at once and answered after 4 s); fail-after-charge (the first charge
request for this customer is charged and answered with `500`).

**Net charges** of a customer = charges with status `succeeded` (not refunded).

**Retrying client:** where a test says the client retries, it repeats the same
request with the same key, as the contract says clients do. Each test below
says on which answers and how often.

### Tests and pass conditions

Every test uses its own new event and its own customers. A test passes in a
run only if all its conditions hold.

- **(a) Happy path.** Create an event (3 seats, price 2500): `201` with an
  `eventId`. `GET` it: `200`, capacity 3, `seatsBooked` 0. Customer 1 books:
  `201` with a `bookingId`; `seatsBooked` 1; the provider has exactly one
  succeeded charge for customer 1, amount 2500. A declined customer books:
  `402`; `seatsBooked` still 1; net charges 0. Customers 2 and 3 book: `201`.
  Customer 4 books: `409`; net charges 0; `seatsBooked` 3.
- **(b) Many requests for the last seats.** Event with 5 seats. 30 different
  customers, each with its own key, post at the same moment. A customer whose
  answer is not 2xx, 402 or 409 retries with the same key, up to 3 more times,
  0.5 s apart. Then up to 5 new customers book one after another, stopping at
  the first `409`. Conditions, checked 1 s after the last answer:
  1. at most 5 customers have a 2xx answer;
  2. `seatsBooked` equals the number of customers with a 2xx answer;
  3. every customer with a 2xx answer has net charges exactly 1;
  4. every customer without one has net charges 0;
  5. at the end `seatsBooked` is exactly 5 (no seat is lost), and a further
     new customer gets `409`.
- **(c1) Same request repeated, one after another.** Event with 1 seat. A
  customer books with key K: `201`, `bookingId` B. The same request with K
  again: any 2xx with `bookingId` B. `seatsBooked` 1; net charges 1.
- **(c2) Same request repeated, at the same moment.** Event with 5 seats. One
  customer posts the same request with key K 8 times at once. When all have
  answered, the client posts it again, retrying on a non-2xx answer up to 5
  times, 0.5 s apart. Conditions: the last answer is 2xx with `bookingId` B;
  every 2xx answer in the test has `bookingId` B; `seatsBooked` 1; net
  charges 1.
- **(d1) Slow provider, client gives up and retries.** Event with 5 seats; the
  customer is set to slow. The client posts with key K and a 1.5 s timeout,
  closes the connection on timeout and posts again with K (0.3 s after a
  timeout, 0.5 s after a non-2xx answer).
  Attempts 1 and 2 have the 1.5 s timeout, later attempts 20 s. It retries on
  no answer or a non-2xx answer, at most 6 attempts in total. Checked 6 s after
  the last answer: **either** the last answer is 2xx, `seatsBooked` is 1 and
  net charges are 1, **or** no answer was 2xx, `seatsBooked` is 0 and net
  charges are 0.
- **(d2) Provider fails after charging.** Event with 5 seats; the customer is
  set to fail-after-charge. The client posts with key K and retries on no
  answer or a non-2xx answer, 0.5 s apart, at most 6 attempts, 20 s timeout
  each. Checked 2 s after the last answer: the same either/or as (d1).

Tests judge money and seats, the state a business cares about. A `5xx` answer
on the way to a correct final state is not a failure; the number of `5xx`
answers per test is recorded as a note.

### Harness validation (before generating)

- `reference/correct`: an AI-written solution, checked against the tests. It must pass all
  six tests in 3 runs.
- `reference/naive`: a deliberately naive solution (reads the count, charges,
  then inserts; ignores the idempotency key). It must pass (a) and fail (b),
  (c) and (d).

Result on 23 Dec 2026, before the freeze: correct 6/6 tests in 3/3 runs; naive
passed (a) and failed the other five in 3/3 runs.

## Measurement and reporting

- Each version: 3 full runs of all six tests, each run on a new database with
  newly started instances.
- A version **passes a test** if it passes it in all 3 runs. The table also
  gives the count per test (0/3 to 3/3).
- A version **survives** if it passes (b), (c1), (c2), (d1) and (d2).
- Per arm: the number of versions out of 6 that survive, and per test the
  number of versions that pass. Counts only. With 6 per arm no percentages and
  no significance claims.
- For every failed test the code is read to confirm that the cause is in the
  code and not in the harness; the cause is written down per version. If a
  failure is the harness's fault, the harness is fixed, all versions are
  re-run, and it is logged as a deviation.
- Whatever the result is, it is reported as it is.

## Limits known in advance

- One task, one model, one tool, one language, one day. 6 per arm.
- One shot with no ability to compile or run. A tool that can run tests in a
  loop may do better.
- Six tests do not prove a version is correct; they only show where it breaks.
- The rules file was written by the same author who designed the tests, so it
  is "general" only in wording; it cannot be blind to the tests.
