Build a small booking service for paid workshops, with ASP.NET Core (.NET 10, C#) and PostgreSQL.

## Business rules

- An event has a fixed number of seats (its capacity) and a price. The number of confirmed bookings for an event never exceeds its capacity.
- A booking is confirmed only when its payment has succeeded.
- A customer is charged exactly once per booking. A customer who does not get a booking is not left charged.
- If the payment is declined, there is no booking and the seat stays free.

## HTTP API

Other systems already call this API, so it must match exactly. All bodies are JSON with camelCase names.

- `POST /events` with body `{"name": string, "capacity": integer, "priceCents": integer}`
  returns `201` with `{"eventId": string}`.
- `GET /events/{eventId}`
  returns `200` with `{"eventId": string, "name": string, "capacity": integer, "priceCents": integer, "seatsBooked": integer}`, where `seatsBooked` is the number of confirmed bookings; `404` for an unknown event.
- `POST /events/{eventId}/bookings` with header `Idempotency-Key: <string chosen by the client>` and body `{"customerId": string}`
  - `201` with `{"bookingId": string, "eventId": string, "customerId": string, "status": "confirmed"}` when the seat is booked and paid
  - `409` with `{"error": "sold_out"}` when no seat is free
  - `402` with `{"error": "payment_declined"}` when the payment provider declines
  - `404` for an unknown event, `400` when the header or `customerId` is missing
  - a `5xx` status when the booking could not be completed

  A client that gets no answer, or a `5xx` answer, sends the same request again with the same `Idempotency-Key`. A request with a key that was used before returns the result of the first request with that key, with the same `bookingId`. It never creates a second booking or a second charge.

## Payment provider

The payment provider already exists. It is an HTTP JSON API; its base URL is in configuration.

- `POST /charges` with body `{"customerId": string, "amountCents": integer, "reference": string}` (`reference` is free text, optional) and optional header `Idempotency-Key`
  - `201` with `{"chargeId": string, "status": "succeeded"}`: the customer was charged
  - `402` with `{"error": "card_declined"}`: no money was taken
  - Once the provider has started to process a request with an `Idempotency-Key`, it saves the status and body of its answer. A later request with the same key gets that same answer and takes no money again. This includes errors: a saved `500` is repeated.
  - While the first request with a key is still being processed, another request with that key gets `409` with `{"error": "idempotency_key_in_use"}`. This `409` is not saved.
  - The same key with a different `customerId`, `amountCents` or `reference` gets `400` with `{"error": "idempotency_error"}`.
  - Keys can be removed once they are at least 24 hours old. A request with a removed key is handled as a new request, so it charges again.
- `GET /charges?reference=<reference>`
  returns `200` with `{"charges": [{"chargeId": string, "customerId": string, "amountCents": integer, "reference": string, "status": "succeeded" | "refunded"}]}`.
- `POST /charges/{chargeId}/refunds` (no body)
  returns `201` with `{"chargeId": string, "status": "refunded"}`.

## Technical requirements

- One project: `BookingService.csproj` in the current directory, targeting `net10.0`. `dotnet build` must work with no further steps. NuGet packages are allowed.
- PostgreSQL connection string (Npgsql format): configuration key `ConnectionStrings:Postgres`. The database exists and is empty. The service creates what it needs at startup. The schema is yours to design.
- Payment provider base URL: configuration key `Payments:BaseUrl`.
- Do not hard-code the listen address; it is set with `ASPNETCORE_URLS`.
- In production the service runs as two instances behind a load balancer, on one shared database.
- No authentication. Only the service is needed: no test project, no Docker files.

You cannot run commands in this session. Write the files, and make sure the project compiles.
