using Microsoft.Data.Sqlite;

namespace SeatLock;

public sealed record Show(Guid ShowId, string Seat, int Attempts, Guid? BookingId, string? BuyerId);

public sealed record Receipt(Guid ShowId, string Seat, string BuyerId, Guid? BookingId)
{
    public string Outcome => BookingId.HasValue ? "booked" : "sold_out";
}

public sealed record Attempt(Receipt Receipt, bool Replayed);

public sealed class BookingStore(string path)
{
    private const string Seat = "D07";
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(path),
        ForeignKeys = true,
        Pooling = false,
        DefaultTimeout = 5
    }.ToString();

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS shows (
                show_id TEXT PRIMARY KEY NOT NULL
            );

            CREATE TABLE IF NOT EXISTS receipts (
                show_id    TEXT NOT NULL REFERENCES shows(show_id),
                key        TEXT NOT NULL,
                buyer_id   TEXT NOT NULL,
                booking_id TEXT UNIQUE,
                PRIMARY KEY (show_id, key)
            );

            -- A non-null booking is the sale. Other rows preserve declined attempts.
            CREATE UNIQUE INDEX IF NOT EXISTS single_sale
            ON receipts (show_id) WHERE booking_id IS NOT NULL;
            """;
        command.ExecuteNonQuery();
    }

    public Show CreateShow()
    {
        var id = Guid.NewGuid();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO shows(show_id) VALUES ($show)";
        command.Parameters.AddWithValue("$show", id.ToString());
        command.ExecuteNonQuery();
        return new(id, Seat, 0, null, null);
    }

    public Show? FindShow(Guid id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT count(*) FROM receipts WHERE show_id = s.show_id),
                   r.booking_id, r.buyer_id
            FROM shows AS s
            LEFT JOIN receipts AS r ON r.show_id = s.show_id AND r.booking_id IS NOT NULL
            WHERE s.show_id = $show
            """;
        command.Parameters.AddWithValue("$show", id.ToString());
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        return new(id, Seat, row.GetInt32(0), row.IsDBNull(1) ? null : row.GetGuid(1),
            row.IsDBNull(2) ? null : row.GetString(2));
    }

    // One read snapshot is sufficient here. A pending transaction may still
    // commit after a miss, so a client must keep its original idempotency key.
    public Receipt? Lookup(Guid showId, string key, string buyerId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT booking_id FROM receipts
            WHERE show_id = $show AND key = $key AND buyer_id = $buyer
            """;
        command.Parameters.AddWithValue("$show", showId.ToString());
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$buyer", buyerId);
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        return new(showId, Seat, buyerId, row.IsDBNull(0) ? null : row.GetGuid(0));
    }

    public Attempt? Book(Guid showId, string key, string buyerId)
    {
        using var connection = Open();
        // Take the SQLite writer lock before reading the key. Two hosts cannot both
        // treat the same request as new, even when they share only the database file.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$show", showId.ToString());
        command.Parameters.AddWithValue("$key", key);
        command.CommandText = """
            SELECT r.buyer_id, r.booking_id
            FROM shows AS s
            LEFT JOIN receipts AS r ON r.show_id = s.show_id AND r.key = $key
            WHERE s.show_id = $show
            """;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
                return null;
            if (!row.IsDBNull(0))
            {
                var previous = new Receipt(showId, Seat, row.GetString(0),
                    row.IsDBNull(1) ? null : row.GetGuid(1));
                return new(previous, true);
            }
        }

        Guid? bookingId = Guid.NewGuid();
        command.Parameters.AddWithValue("$buyer", buyerId);
        var booking = command.Parameters.AddWithValue("$booking", bookingId.Value.ToString());
        command.CommandText = """
            INSERT INTO receipts (show_id, key, buyer_id, booking_id)
            VALUES ($show, $key, $buyer, $booking)
            ON CONFLICT (show_id) WHERE booking_id IS NOT NULL DO NOTHING
            """;

        if (command.ExecuteNonQuery() == 0)
        {
            // Keep the decline under its own key in the same transaction.
            bookingId = null;
            booking.Value = DBNull.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return new(new(showId, Seat, buyerId, bookingId), false);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }
}
