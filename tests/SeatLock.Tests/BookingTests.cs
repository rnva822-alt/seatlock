using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace SeatLock.Tests;

public sealed class BookingTests : IAsyncLifetime
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("seatlock-");
    private readonly List<WebApplication> apps = [];
    private readonly List<HttpClient> clients = [];

    public async Task InitializeAsync()
    {
        // These are independent Kestrel listeners and stores backed by the same file.
        await StartHost();
        await StartHost();
    }

    private async Task StartHost()
    {
        var app = SeatLockApplication.Build([
            "--urls=http://127.0.0.1:0",
            "--Logging:LogLevel:Default=Error",
            $"--SeatLock:Database={Path.Combine(folder.FullName, "test.db")}"
        ]);
        await app.StartAsync();
        apps.Add(app);
        clients.Add(new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
    }

    private async Task StopHosts()
    {
        foreach (var client in clients)
            client.Dispose();
        clients.Clear();
        foreach (var app in apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        apps.Clear();
    }

    public async Task DisposeAsync()
    {
        await StopHosts();
        folder.Delete(recursive: true);
    }

    [Fact]
    public async Task Twenty_distinct_buyers_produce_one_sale_across_two_hosts()
    {
        var id = await CreateShow();
        var results = await Task.WhenAll(Enumerable.Range(1, 20)
            .Select(i => Book(id, $"request-{i}", $"buyer-{i}", i % 2)));

        var winner = Assert.Single(results, result => result.Status == HttpStatusCode.Created);
        Assert.Equal(19, results.Count(r => r.Status == HttpStatusCode.Conflict));
        Assert.All(results, result => Assert.Equal("false", result.Replayed));
        var receipt = await clients[1].GetFromJsonAsync<Show>($"/api/shows/{id}");
        Assert.NotNull(receipt);
        Assert.Equal(20, receipt.Attempts);
        Assert.NotNull(receipt.BookingId);
        Assert.Contains(receipt.BookingId.Value.ToString(), winner.Body);
        Assert.Contains(receipt.BuyerId!, winner.Body);
        foreach (var decline in results.Where(r => r.Status == HttpStatusCode.Conflict))
            Assert.Contains("\"outcome\":\"sold_out\"", decline.Body);
    }

    [Fact]
    public async Task Concurrent_copies_of_one_request_get_the_same_receipt()
    {
        var id = await CreateShow();
        var results = await Task.WhenAll(Enumerable.Range(1, 20)
            .Select(i => Book(id, "one-click", "buyer-1", i % 2)));

        Assert.All(results, result => Assert.Equal(HttpStatusCode.Created, result.Status));
        Assert.Single(results.Select(r => r.Body).Distinct());
        Assert.Single(results, r => r.Replayed == "false");
        Assert.Equal(19, results.Count(r => r.Replayed == "true"));
        Assert.Equal(1, (await clients[0].GetFromJsonAsync<Show>($"/api/shows/{id}"))!.Attempts);
    }

    [Fact]
    public async Task Success_and_decline_survive_a_full_restart()
    {
        var id = await CreateShow();
        var sale = await Book(id, "original-A", "alex");
        var decline = await Book(id, "original-B", "bryn");
        Assert.Equal(HttpStatusCode.Created, sale.Status);
        Assert.Equal(HttpStatusCode.Conflict, decline.Status);

        await StopHosts();
        await StartHost();
        Assert.Equal(sale with { Replayed = "true" }, await Book(id, "original-A", "alex"));
        Assert.Equal(decline with { Replayed = "true" }, await Book(id, "original-B", "bryn"));
        Assert.Equal(2, (await clients[0].GetFromJsonAsync<Show>($"/api/shows/{id}"))!.Attempts);
    }

    [Fact]
    public async Task Lookup_never_places_an_order_or_exposes_another_buyers_receipt()
    {
        var id = await CreateShow();
        var miss = await Lookup(id, "original-A", "alex");
        Assert.Equal(HttpStatusCode.NotFound, miss.Status);
        Assert.Equal(0, (await clients[0].GetFromJsonAsync<Show>($"/api/shows/{id}"))!.Attempts);
        Assert.Equal(HttpStatusCode.BadRequest, (await Lookup(id, "bad", "alex")).Status);

        var win = await Book(id, "original-A", "alex");
        var loss = await Book(id, "original-B", "bryn");
        Assert.Equal(miss, await Lookup(id, "original-A", "bryn"));
        Assert.Equal(miss, await Lookup(await CreateShow(), "original-A", "alex"));
        await StopHosts();
        await StartHost();
        Assert.Equal(new Reply(HttpStatusCode.OK, win.Body, null), await Lookup(id, "original-A", "alex"));
        Assert.Equal(new Reply(HttpStatusCode.OK, loss.Body, null), await Lookup(id, "original-B", "bryn"));
        Assert.Equal(2, (await clients[0].GetFromJsonAsync<Show>($"/api/shows/{id}"))!.Attempts);
    }

    [Fact]
    public async Task A_key_cannot_be_reassigned_but_can_be_reused_on_another_show()
    {
        var id = await CreateShow();
        var sale = await Book(id, "original-A", "alex");
        var changed = await Book(id, "original-A", "bryn", 1);
        Assert.Equal(HttpStatusCode.Conflict, changed.Status);
        Assert.Contains("key_reused", changed.Body);
        Assert.Equal(sale with { Replayed = "true" }, await Book(id, "original-A", "alex"));
        var next = await Book(await CreateShow(), "original-A", "bryn", 1);
        Assert.Equal(HttpStatusCode.Created, next.Status);
        Assert.Equal("false", next.Replayed);
    }

    [Theory]
    [InlineData(null, "alex")]
    [InlineData("short", "alex")]
    [InlineData("spaces invalid", "alex")]
    [InlineData("original-A", "")]
    [InlineData("original-A", "bad buyer")]
    [InlineData("original-A", null)]
    public async Task Invalid_requests_do_not_consume_the_seat(string? key, string? buyer)
    {
        var id = await CreateShow();
        var invalid = await Book(id, key, buyer);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        Assert.Equal(0, (await clients[0].GetFromJsonAsync<Show>($"/api/shows/{id}"))!.Attempts);
        Assert.Equal(HttpStatusCode.Created, (await Book(id, "original-A", "alex")).Status);
    }

    [Fact]
    public async Task A_missing_show_cannot_receive_a_booking()
    {
        var id = Guid.NewGuid();
        var result = await Book(id, "original-A", "alex");
        Assert.Equal(HttpStatusCode.NotFound, result.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await clients[1].GetAsync($"/api/shows/{id}")).StatusCode);
    }

    private async Task<Guid> CreateShow()
    {
        using var response = await clients[0].PostAsync("/api/shows", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var show = await response.Content.ReadFromJsonAsync<Show>();
        Assert.NotNull(show);
        Assert.Equal("D07", show.Seat);
        Assert.Null(show.BookingId);
        Assert.Equal(0, show.Attempts);
        return show.ShowId;
    }

    private sealed record Reply(HttpStatusCode Status, string Body, string? Replayed);

    private Task<Reply> Lookup(Guid show, string key, string buyer) =>
        Send(show, key, buyer, 0, "/lookup");

    private Task<Reply> Book(Guid show, string? key, string? buyer, int host = 0) =>
        Send(show, key, buyer, host, "");

    private async Task<Reply> Send(Guid show, string? key, string? buyer, int host, string suffix)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/shows/{show}/bookings{suffix}");
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(new { buyerId = buyer });
        using var response = await clients[host].SendAsync(request);
        var replayed = response.Headers.TryGetValues("Idempotency-Replayed", out var values)
            ? values.Single() : null;
        return new(response.StatusCode, await response.Content.ReadAsStringAsync(), replayed);
    }
}
