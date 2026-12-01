using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AiObservatory.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>Two deliveries of one idempotency key that both pass the existence check.</summary>
[Trait("Category", "Integration")]
public sealed class IdeEventRaceWafTests
{
    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.Conflict)]
    public async Task The_delivery_that_loses_the_insert_race_is_answered_by_what_the_winner_stored(
        bool differentContent,
        HttpStatusCode loser
    )
    {
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = ceiling.Token;
        await using var factory = new AiObservatoryApiFactory();
        await factory.InitializeAsync();
        var text = await File.ReadAllTextAsync(
            Path.GetFullPath("Fixtures/routing.decided.v1.json", AppContext.BaseDirectory),
            ct
        );
        var second = differentContent ? text.Replace("assisted-v1", "assisted-v2", StringComparison.Ordinal) : text;
        using var client = factory.CreateIdeClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>();
        Task<HttpResponseMessage>[] deliveries;
        await using (var gate = await db.Database.BeginTransactionAsync(ct))
        {
            // SHARE lets both existence checks read and holds both inserts.
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "IdeEvents" IN SHARE MODE""", ct);
            deliveries =
            [
                client.PostAsync("/api/ide/v1/events", Json(text), ct),
                client.PostAsync("/api/ide/v1/events", Json(second), ct),
            ];
            await using var monitorScope = factory.Services.CreateAsyncScope();
            var monitor = monitorScope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>();
            while (await BlockedSessions(monitor, ct) < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }
            await gate.CommitAsync(ct);
        }

        var statuses = (await Task.WhenAll(deliveries)).Select(response => response.StatusCode);

        statuses.Should().BeEquivalentTo([HttpStatusCode.Created, loser]);
    }

    private static Task<int> BlockedSessions(AiObservatoryDbContext db, CancellationToken ct) =>
        db
            .Database.SqlQueryRaw<int>(
                """
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname = current_database() AND pid <> pg_backend_pid() AND wait_event_type = 'Lock'
                """
            )
            .SingleAsync(ct);

    private static ByteArrayContent Json(string body)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }
}
