using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SeatLock;

await SeatLockApplication.Build(args).RunAsync();

namespace SeatLock
{
    public static class SeatLockApplication
    {
        public static WebApplication Build(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 4096);
            builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);

            var path = builder.Configuration["SeatLock:Database"] ??
                Path.Combine(builder.Environment.ContentRootPath, "data", "seatlock.db");
            var store = new BookingStore(path);
            store.Initialize();
            builder.Services.AddSingleton(store);
            var app = builder.Build();

            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.Use(async (context, next) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                try
                {
                    await next();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    // The caller can safely retry with the same key, even if a response was lost.
                    context.Response.Headers.RetryAfter = "1";
                    await Results.Json(new { error = "database_busy" }, statusCode: 503)
                        .ExecuteAsync(context);
                }
            });

            var shows = app.MapGroup("/api/shows");
            shows.MapPost("/", (BookingStore db) =>
            {
                var show = db.CreateShow();
                return Results.Created($"/api/shows/{show.ShowId}", show);
            });

            shows.MapGet("/{showId:guid}", (Guid showId, BookingStore db) =>
                db.FindShow(showId) is { } show ? Results.Ok(show) : MissingShow());

            shows.MapPost("/{showId:guid}/bookings", Book);
            shows.MapPost("/{showId:guid}/bookings/lookup", Lookup);
            return app;
        }

        private static IResult? Validate(string key, string? buyerId)
        {
            if (!ValidToken(key, 8, 100))
                return Results.BadRequest(new { error = "invalid_idempotency_key" });
            if (buyerId is null || !ValidToken(buyerId, 1, 48))
                return Results.BadRequest(new { error = "invalid_buyer_id" });

            return null;
        }

        private static IResult Lookup(
            Guid showId, BookingRequest request, HttpContext context, BookingStore db)
        {
            var key = context.Request.Headers["Idempotency-Key"].ToString();
            if (Validate(key, request.BuyerId) is { } error)
                return error;

            // Keep the order key and buyer label out of URLs and access logs.
            var receipt = db.Lookup(showId, key, request.BuyerId!);
            return receipt is null
                ? Results.NotFound(new { error = "receipt_not_found" })
                : Results.Ok(receipt);
        }

        private static IResult Book(
            Guid showId, BookingRequest request, HttpContext context, BookingStore db)
        {
            var key = context.Request.Headers["Idempotency-Key"].ToString();
            if (Validate(key, request.BuyerId) is { } error)
                return error;

            var buyerId = request.BuyerId!;
            var attempt = db.Book(showId, key, buyerId);
            if (attempt is null)
                return MissingShow();
            if (attempt.Receipt.BuyerId != buyerId)
                return Results.Conflict(new { error = "key_reused" });

            context.Response.Headers["Idempotency-Replayed"] = attempt.Replayed ? "true" : "false";
            return Results.Json(attempt.Receipt, statusCode: attempt.Receipt.BookingId is null ? 409 : 201);
        }

        private static IResult MissingShow() => Results.NotFound(new { error = "show_not_found" });

        private static bool ValidToken(string value, int min, int max) =>
            value.Length >= min && value.Length <= max &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    public sealed record BookingRequest(string? BuyerId);
}
