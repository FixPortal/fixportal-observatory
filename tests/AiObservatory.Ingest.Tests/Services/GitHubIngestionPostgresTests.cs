using AiObservatory.Data;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Repositories;
using AiObservatory.Ingest.Services.GitHub;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Testing;
using NSubstitute;

namespace AiObservatory.Ingest.Tests.Services;

/// <summary>
/// The service against the real repository: its unit tests substitute the repository throughout, so
/// they cannot show that what it hands over can be stored.
/// </summary>
[Collection("ProviderPollingWorker")]
public sealed class GitHubIngestionPostgresTests(ProviderPollingDatabase database)
{
    [Fact]
    public async Task APolledPullRequestAndItsReviewsAreStoredOnceAcrossTwoCycles()
    {
        var ct = TestContext.Current.CancellationToken;
        var repository = $"fix-portal/{Guid.NewGuid():N}";
        var now = Instant.FromUtc(2026, 7, 1, 12, 0);
        var review = new GitHubPullRequestReviewRecord(repository, 1, 1001, "chris", false, "APPROVED", now);
        var pullRequest = new GitHubPullRequestRecord(
            repository,
            1,
            "title",
            "chris",
            "open",
            now,
            now,
            null,
            null,
            now,
            1,
            [review]
        );
        var client = Substitute.For<IGitHubActivityClient>();
        client
            .GetPullRequestsAsync(repository, Arg.Any<LocalDate>(), Arg.Any<CancellationToken>())
            .Returns([pullRequest]);
        client
            .GetCommitsAsync(repository, Arg.Any<LocalDate>(), Arg.Any<CancellationToken>())
            .Returns([new GitHubCommitRecord(repository, "abc123", "chris", now, 1, 0)]);
        client
            .GetWorkflowRunsAsync(repository, Arg.Any<LocalDate>(), Arg.Any<Instant?>(), Arg.Any<CancellationToken>())
            .Returns(new GitHubWorkflowRunResult([], false));
        var options = new DbContextOptionsBuilder<AiObservatoryDbContext>()
            .UseNpgsql(database.ConnectionString, npgsql => npgsql.UseNodaTime())
            .Options;
        await using var db = new AiObservatoryDbContext(options);
        var sut = new GitHubIngestionService(
            client,
            new GitHubActivityRepository(db),
            Options.Create(new IngestOptions { GitHubRepoAllowlist = [repository] }),
            NullLogger<GitHubIngestionService>.Instance,
            new FakeClock(now)
        );

        var date = new LocalDate(2026, 7, 1);
        var first = await sut.IngestAsync(date, date, ct);
        await sut.IngestAsync(date, date, ct);

        first.FailedRepoCount.Should().Be(0);
        (await db.GitHubPullRequests.AsNoTracking().CountAsync(p => p.Repo == repository, ct)).Should().Be(1);
        (await db.GitHubPullRequestReviews.AsNoTracking().CountAsync(r => r.Repo == repository, ct)).Should().Be(1);
        (await db.GitHubCommits.AsNoTracking().CountAsync(c => c.Repo == repository, ct)).Should().Be(1);
    }
}
