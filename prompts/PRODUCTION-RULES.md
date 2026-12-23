# Production rules for backend code

1. Assume every request can arrive twice, or at the same moment as another request for the same thing: from users, from retries, and through another instance of this service.
2. Enforce every business limit and uniqueness rule in the database (a constraint or one atomic statement), never with a read followed by a write in application code.
3. Never rely on in-memory state or in-process locks for correctness. Several instances run at once.
4. A call to another system can be slow, can fail, or can succeed without the answer reaching you. Treat a timeout or a 5xx as "unknown", not as "it did not happen".
5. Before a call that changes something in another system, save a record of what you are about to do. Afterwards, save the result. What is saved must be enough to finish or undo the work after an error or a restart.
6. When the other system accepts an idempotency key, always send one, and derive it from your saved record so that every retry sends the same key.
7. Do not keep a database transaction or lock open while waiting for a network call.
8. Set an explicit timeout on every outgoing call.
9. When the caller disconnects or cancels, do not abandon work halfway after an external side effect has started. Finish and save it.
10. Doing an operation twice must give the same result as doing it once: return the saved result, do not redo the work.
11. Handle the database conflicts you expect (unique violation, serialization failure, deadlock) on purpose, and turn them into the correct answer, not a 500.
12. For every failure path, ask what is left behind in the database or in the other system, and who cleans it up.
