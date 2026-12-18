using Dispatch.Application;
using Dispatch.Domain;
using Npgsql;

namespace Dispatch.Adapters.Postgres;

/// <summary>
/// Commitments and outbox in PostgreSQL. Every write is a single statement, so the change and its
/// event are atomic without an explicit transaction, and no lock is held between round trips.
/// </summary>
/// <remarks>The times come from the application clock, never from the database's now().</remarks>
public sealed class PostgresOfferStore(NpgsqlDataSource dataSource) : IOfferStore, IEventLog
{
    private const string OfferColumns = "id, order_id, courier_id, expires_at, status, version";

    /// <summary>Copies into the outbox the offers produced by the previous step of the statement.</summary>
    private const string RecordEvents =
        "INSERT INTO outbox (offer_id, order_id, courier_id, expires_at, status, version, occurred_at) "
        + $"SELECT {OfferColumns}, @now FROM changed";

    public async ValueTask<SavedOrder> AddOrderAsync(Order order, CancellationToken cancellationToken)
    {
        // The update changes nothing. Unlike DO NOTHING, it returns the row already there, even one
        // that another connection saved a moment ago.
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """
            INSERT INTO orders (id, latitude, longitude, food_ready_at)
            VALUES (@id, @latitude, @longitude, @ready)
            ON CONFLICT (id) DO UPDATE SET id = excluded.id
            RETURNING id, latitude, longitude, food_ready_at,
                NOT EXISTS (SELECT 1 FROM offers WHERE order_id = @id AND status IN (1, 4))
            """);
        command.Parameters.AddWithValue("id", order.Id.Value);
        command.Parameters.AddWithValue("latitude", order.Store.Latitude);
        command.Parameters.AddWithValue("longitude", order.Store.Longitude);
        command.Parameters.AddWithValue("ready", order.FoodReadyAt.ToUniversalTime()); // Npgsql only takes UTC
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new SavedOrder(ReadOrder(reader, 0), reader.GetBoolean(4));
    }

    public async ValueTask<CourierOffer?> FindByCourierAsync(CourierId courier, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """
            SELECT f.id, order_id, courier_id, expires_at, status, version, o.id, latitude, longitude, food_ready_at
            FROM offers f JOIN orders o ON o.id = f.order_id
            WHERE courier_id = @courier AND status IN (0, 1)
            """);
        command.Parameters.AddWithValue("courier", courier.Value);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new CourierOffer(ReadOffer(reader), ReadOrder(reader, 6))
            : null;
    }

    public async ValueTask<ActiveCommitments> LoadActiveAsync(CancellationToken cancellationToken)
    {
        List<Order> orders = [];
        await using (NpgsqlCommand command = dataSource.CreateCommand(
            """
            SELECT id, latitude, longitude, food_ready_at FROM orders
            WHERE NOT EXISTS (SELECT 1 FROM offers WHERE order_id = orders.id AND status IN (1, 4))
            ORDER BY arrival
            """))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                orders.Add(ReadOrder(reader, 0));
            }
        }

        await using NpgsqlCommand live = dataSource.CreateCommand(
            $"SELECT {OfferColumns} FROM offers WHERE status IN (0, 1)");
        return new ActiveCommitments(orders, await ReadOffersAsync(live, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<IReadOnlySet<OfferId>> CreateAsync(
        ReadOnlyMemory<Offer> offers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        int count = offers.Length;
        var ids = new Guid[count];
        var orders = new long[count];
        var couriers = new long[count];
        var deadlines = new DateTimeOffset[count];
        for (int i = 0; i < count; i++)
        {
            Offer offer = offers.Span[i];
            (ids[i], orders[i], couriers[i]) = (offer.Id.Value, offer.Order.Value, offer.Courier.Value);
            deadlines[i] = offer.ExpiresAt.ToUniversalTime();
        }

        // One round trip for the whole round. The partial unique indexes decide who gets in.
        await using NpgsqlCommand command = dataSource.CreateCommand(
            $"""
            WITH changed AS (
                INSERT INTO offers ({OfferColumns})
                SELECT *, 0, 1 FROM unnest(@ids, @orders, @couriers, @deadlines)
                ON CONFLICT DO NOTHING
                RETURNING {OfferColumns}),
            recorded AS ({RecordEvents})
            SELECT {OfferColumns} FROM changed
            """);
        command.Parameters.AddWithValue("ids", ids);
        command.Parameters.AddWithValue("orders", orders);
        command.Parameters.AddWithValue("couriers", couriers);
        command.Parameters.AddWithValue("deadlines", deadlines);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        List<Offer> created = await ReadOffersAsync(command, cancellationToken).ConfigureAwait(false);
        return created.Select(offer => offer.Id).ToHashSet();
    }

    public async ValueTask<OfferResult> ChangeAsync(
        OfferId id, Func<Offer, OfferResult> change, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Optimistic: losing a race means reading again. It ends because an offer changes at most twice.
        while (true)
        {
            if (await FindAsync(id, cancellationToken).ConfigureAwait(false) is not { } seen)
            {
                return OfferResult.NotFound;
            }

            OfferResult result = change(seen);
            if (!result.Changed || await TrySaveAsync(seen, result.Offer, now, cancellationToken).ConfigureAwait(false))
            {
                return result;
            }
        }
    }

    public async ValueTask<IReadOnlyList<Offer>> ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Same rule as Offer.Expire, in bulk. Keep both in step.
        await using NpgsqlCommand command = dataSource.CreateCommand(
            $"""
            WITH changed AS (
                UPDATE offers SET status = 3, version = version + 1
                WHERE status = 0 AND expires_at <= @now
                RETURNING {OfferColumns}),
            recorded AS ({RecordEvents})
            SELECT {OfferColumns} FROM changed
            """);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await ReadOffersAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<DispatchEvent>> ReadUnpublishedAsync(int max, CancellationToken cancellationToken)
    {
        List<DispatchEvent> events = [];
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """
            SELECT offer_id, order_id, courier_id, expires_at, status, version, id, occurred_at
            FROM outbox WHERE published_at IS NULL ORDER BY id LIMIT @max
            """);
        command.Parameters.AddWithValue("max", max);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(new DispatchEvent(reader.GetInt64(6), ReadOffer(reader), reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return events;
    }

    public async ValueTask MarkPublishedAsync(
        IReadOnlyList<DispatchEvent> events, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // By id, not "up to the last id": ids are handed out before commit, so an event with a lower
        // id can still show up after this batch was read.
        await using NpgsqlCommand command = dataSource.CreateCommand(
            "UPDATE outbox SET published_at = @now WHERE id = ANY(@ids)");
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("ids", events.Select(item => item.Id).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<Offer?> FindAsync(OfferId id, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand($"SELECT {OfferColumns} FROM offers WHERE id = @id");
        command.Parameters.AddWithValue("id", id.Value);
        List<Offer> found = await ReadOffersAsync(command, cancellationToken).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>Saves only if nobody changed the offer since it was read.</summary>
    private async ValueTask<bool> TrySaveAsync(
        Offer seen, Offer next, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand(
            $"""
            WITH changed AS (
                UPDATE offers SET status = @status, version = @version
                WHERE id = @id AND version = @seen
                RETURNING {OfferColumns})
            {RecordEvents}
            """);
        command.Parameters.AddWithValue("status", (short)next.Status);
        command.Parameters.AddWithValue("version", next.Version);
        command.Parameters.AddWithValue("id", seen.Id.Value);
        command.Parameters.AddWithValue("seen", seen.Version);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static async ValueTask<List<Offer>> ReadOffersAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        List<Offer> offers = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            offers.Add(ReadOffer(reader));
        }

        return offers;
    }

    /// <summary>Expects id, latitude, longitude and food_ready_at starting at the given column.</summary>
    private static Order ReadOrder(NpgsqlDataReader reader, int column) => new(
        new OrderId(reader.GetInt64(column)),
        new GeoPoint(reader.GetDouble(column + 1), reader.GetDouble(column + 2)),
        reader.GetFieldValue<DateTimeOffset>(column + 3));

    /// <summary>Expects the columns in the order of <see cref="OfferColumns"/>.</summary>
    private static Offer ReadOffer(NpgsqlDataReader reader) => new(
        new OfferId(reader.GetGuid(0)),
        new OrderId(reader.GetInt64(1)),
        new CourierId(reader.GetInt64(2)),
        reader.GetFieldValue<DateTimeOffset>(3),
        (OfferStatus)reader.GetInt16(4),
        reader.GetInt32(5));
}
