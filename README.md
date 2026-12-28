# SeatLock

Twenty buyers click **Book** for the last seat. One gets a ticket. What should happen if that buyer loses the connection and clicks again?

SeatLock is a small ASP.NET Core booking API with a browser demo. It stores the outcome of each request in SQLite. A retry can recover the original ticket, including its booking ID, even after the server restarts.

**[Inspect a recorded race](https://rnva822-alt.github.io/seatlock/)** · [Run it locally](#run-a-race) · [Read the transaction](src/SeatLock/BookingStore.cs)

![A completed race for seat D07 with one booking, nineteen declined buyers and a replay matching the original response](docs/race.webp)

[Still image of the completed race](docs/race.png)

The interactive replay follows 20 real HTTP responses from a local run with fictitious buyers. Select a buyer to see their receipt. Compare the winner’s booking ID with the lookup and retry responses. The timings measure client round trips, so they cannot establish database commit order. The animation above shows a separate run.

## Run a race

### Docker Compose

From the repository root, start the demo with Docker Compose.

```sh
docker compose up --build -d
```

Open [http://127.0.0.1:5157](http://127.0.0.1:5157) and click **Run race**. The container runs as a non-root user and only publishes the port on loopback. Run `docker compose down` to stop it. The `bookings` volume keeps the SQLite database for the next run.

### .NET 10 SDK

To run directly on your machine, use the following commands from the repository root.

```sh
dotnet restore --locked-mode
dotnet run --project src/SeatLock -- --urls http://127.0.0.1:5157
```

Open [localhost on port 5157](http://127.0.0.1:5157). The page uses plain JavaScript and the API creates its database on first use.

1. Click **Run race**. The browser creates a show and sends 5, 10 or 20 booking requests for seat D07.
2. Click **Replay winner**. The page resends the original request and compares the status and response body with the first reply.
3. Select a buyer who got **HTTP 409**. Retry that request too. You should see the same decline and an `Idempotency-Replayed: true` header.
4. Click **Run again** for a fresh show. The earlier receipts stay in the database.

The browser shuffles the queue before dispatch. Connection limits can stagger requests, so the demo illustrates the responses and the integration tests exercise contention across two API hosts.

## Reproduce a lost response

This example uses a POSIX shell, `curl` and `jq`. The first request discards its response. The second uses the same key to recover the booking.

```sh
base=http://127.0.0.1:5157/api/shows
show=$(curl -fsS -X POST "$base" | jq -r .showId)

book() {
  curl -si "$base/$show/bookings" \
    -H 'Content-Type: application/json' \
    -H "Idempotency-Key: $1" \
    -d "{\"buyerId\":\"$2\"}"
}

book order-001 alex >/dev/null
book order-001 alex
book order-002 sam
book order-001 sam
curl -fsS "$base/$show" | jq
```

Expect a replayed `201` for Alex, a `409 sold_out` for Sam's own order, then a `409 key_reused` when Sam tries Alex's key. The final read shows Alex's booking and **two** distinct attempts.

## Check a receipt without making a purchase

If a client wants to check an order before deciding whether to retry, call `/bookings/lookup` with the same key and buyer. Using POST keeps both values out of the URL. The handler performs a single read and never inserts a receipt.

```sh
curl -si "$base/$show/bookings/lookup" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: order-001' \
  -d '{"buyerId":"alex"}'
```

A committed decision returns HTTP 200. Check the body for `booked` or `sold_out`. The original booking ID survives a restart. A missing receipt, a different buyer or an unknown show returns the same `404 receipt_not_found`. An in-flight write may still commit after that read. To retry an order, keep its original key.

To record your own race, run the local server, then use `node docs/record.mjs http://127.0.0.1:5157` from the repository root with Node 22+. This creates a new demo show and replaces `showcase/race.js`. Open `showcase/index.html` to inspect the result.

## API contract

| Method | Route | Result |
| --- | --- | --- |
| POST | `/api/shows` | Creates a show and returns `201` with its ID and seat. |
| GET | `/api/shows/{showId}` | Returns the winner and the count of distinct attempts. |
| POST | `/api/shows/{showId}/bookings` | Accepts a JSON body with `buyerId` and an `Idempotency-Key` header. |
| POST | `/api/shows/{showId}/bookings/lookup` | Reads a matching receipt using the same body and header. |

Keys are scoped to a show. Keys and buyer IDs are case-sensitive and accept ASCII letters, digits, hyphens, underscores and periods. Keys must be 8–100 characters long and buyer IDs 1–48.

| Booking request | HTTP | Meaning |
| --- | --- | --- |
| First sale | 201 | `booked` with a new booking ID |
| New key after the sale | 409 | `sold_out` with a null booking ID |
| Same key and buyer | Original status | Original body with `Idempotency-Replayed: true` |
| Same key, different buyer | 409 | `key_reused` and no change to the receipt |
| Invalid key or buyer | 400 | The request did not consume the seat |
| Unknown show ID | 404 | `show_not_found` |
| SQLite stays busy past the timeout | 503 | Retry with the same key after the interval in `Retry-After` |

## Why only one buyer can win

A receipt with a booking ID represents a sale. A receipt with a null booking ID records a decline. This partial unique index in [BookingStore.cs](src/SeatLock/BookingStore.cs) puts the single-sale rule in the database.

```sql
CREATE UNIQUE INDEX IF NOT EXISTS single_sale
ON receipts (show_id) WHERE booking_id IS NOT NULL;
```

The store starts an immediate transaction before checking the request key. If it finds a receipt, the API checks the buyer and returns the stored result. Otherwise the store tries to insert a sale. When another buyer owns the seat, SQLite rejects that insert through the index and the store records a decline in the same transaction.

The primary key on `(show_id, key)` keeps retries from growing the attempt count. The server commits before sending the response, so a dropped connection leaves a receipt for the client to retrieve.

## Verify it

```sh
dotnet test -c Release
```

The [integration tests](tests/SeatLock.Tests/BookingTests.cs) open two Kestrel listeners on ephemeral loopback ports and point both at a temporary SQLite file. They send 20 distinct orders, then test 20 copies of a single order in a separate race. Other cases cover key reuse, invalid input, missing shows and receipt recovery after both hosts shut down.

## Scope and storage

- Each show has one sellable seat. The other 95 seats illustrate a nearly full auditorium. Payments, holds and cancellations are outside the model.
- SQLite uses write-ahead logging and a single writer. Separate shows still compete for that writer. The synchronous database calls target a local demo with modest contention.
- Data lives in `src/SeatLock/data/seatlock.db` when launched as shown. Set `SeatLock__Database` to choose another file. Receipts have no expiry. To start clean, stop the service and point it at a new file.
- The API accepts buyer labels without authentication and exposes the winning label. Keep the demo on loopback and use fictitious names.
