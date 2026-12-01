using System.Net;
using System.Text.Json;
using AiObservatory.Api.Services;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Repositories;
using AiObservatory.Data.Security;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using NodaTime.Testing;
using NSubstitute;

namespace AiObservatory.Api.Tests.Services;

public class SlackAlertNotifierTests
{
    private readonly IBudgetAlertRepository _budgetAlerts = Substitute.For<IBudgetAlertRepository>();

    // ponytail: StubHttpMessageHandler (shared with FxRateProviderTests/GitHubBillingClientTests)
    // takes a fixed (status, body) pair and only records request URIs, not bodies or
    // per-call responses -- doesn't fit needing both a captured JSON body and dynamic status
    // per test, so this is a small local double instead of extending the shared one.
    private sealed class CapturingHandler(HttpStatusCode status, string? responseBody = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.Content is not null)
            {
                // Force the content to be buffered before the request object is handed back,
                // since HttpClient may dispose/consume the stream after SendAsync returns.
                var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new("application/json");
            }

            Requests.Add(request);
            return new HttpResponseMessage(status)
            {
                Content = responseBody is null ? null : new StringContent(responseBody),
            };
        }
    }

    private sealed class CapturingLogger : ILogger<SlackAlertNotifier>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }

    private static readonly Guid ClaimId = Guid.Parse("10000000-0000-0000-0000-000000000001");

    private static AlertMessage MakePayload() =>
        new(
            "Budget alert: Anthropic Daily billed spend exceeded £10.00",
            "Total daily billed spend for Anthropic reached £15.00, exceeding your £10.00 threshold.",
            "budget-alert-10000000000000000000000000000001@observatory.fixportal.com",
            ClaimId
        );

    /// <summary>An alert that fences itself, as the source-health digest does.</summary>
    private static AlertMessage MakeUnfencedPayload() =>
        new("Observatory: 2 ingest sources degraded", "claude-pricing — failing\nkimi-pricing — failing");

    [Fact]
    public async Task NotifyAsync_is_noop_when_webhook_not_configured()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>()).Returns((NotificationSettings?)null);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var result = await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        result.Should().Be(AlertDeliveryResult.NoRecipientConfigured);
        handler.Requests.Should().BeEmpty();
    }

    // A transport fault is not a delivery: it must reach CompositeAlertNotifier, which logs it, and
    // must leave the claim unfenced so a later pass tries Slack again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotifyAsync_propagates_a_transport_fault_without_fencing_the_claim(bool timeout)
    {
        Exception fault = timeout ? new TaskCanceledException("timed out") : new HttpRequestException("refused");
        using var http = new HttpClient(new ThrowingHandler(fault));
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));
        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);

        var act = () => sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(fault.GetType());
        await _budgetAlerts
            .DidNotReceive()
            .MarkBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<Instant>(), Arg.Any<CancellationToken>());
    }

    private sealed class ThrowingHandler(Exception fault) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromException<HttpResponseMessage>(fault);
    }

    [Fact]
    public async Task NotifyAsync_throws_for_an_undecryptable_stored_webhook()
    {
        // M13: when the protection key is lost, the read path yields a sentinel instead of
        // throwing inside EF materialisation (which took the whole settings row, and email
        // alerting with it, down). The plaintext is actually needed HERE, so the hard
        // failure lives here -- CompositeAlertNotifier catches and logs it on every pass,
        // which a silent NoRecipientConfigured would never surface.
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = SlackWebhookProtector.UndecryptableSentinel,
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var act = () => sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*SLACK_WEBHOOK_PROTECTION_KEY*");
        handler.Requests.Should().BeEmpty();
        await _budgetAlerts
            .DidNotReceive()
            .MarkBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<Instant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_posts_a_text_payload_to_the_configured_webhook()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(false);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        handler.Requests.Should().ContainSingle();
        var request = handler.Requests[0];
        request.RequestUri.Should().Be(new Uri("https://hooks.slack.com/services/T0/B0/xyz"));
        request.Content.Should().NotBeNull();
        var body = await request.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        json.GetProperty("text").GetString().Should().Contain("Anthropic").And.Contain("£10.00");
    }

    [Fact]
    public async Task NotifyAsync_posts_an_unfenced_alert_without_touching_budget_claim_state()
    {
        // The source-health digest fences itself on a per-day claim, so it carries no
        // SlackFenceClaimId. Reading or writing BudgetAlertClaim.SlackSentAt for it would be
        // consulting another feature's delivery state -- and there is no claim row to consult.
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var result = await sut.NotifyAsync(MakeUnfencedPayload(), TestContext.Current.CancellationToken);

        result.Should().Be(AlertDeliveryResult.Sent);
        handler.Requests.Should().ContainSingle();
        var body = await handler.Requests[0].Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
        JsonSerializer
            .Deserialize<JsonElement>(body)
            .GetProperty("text")
            .GetString()
            .Should()
            .StartWith("*Observatory: 2 ingest sources degraded*");
        await _budgetAlerts.DidNotReceive().GetBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _budgetAlerts
            .DidNotReceive()
            .MarkBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<Instant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_does_not_throw_when_the_webhook_call_fails()
    {
        var handler = new CapturingHandler(HttpStatusCode.InternalServerError);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(false);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var result = await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        result.Should().Be(AlertDeliveryResult.Failed);
        await _budgetAlerts
            .DidNotReceive()
            .MarkBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<Instant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_does_not_post_when_slack_already_sent_for_this_claim()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(true);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var result = await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        // Fenced by an earlier pass: the alert already reached Slack, so this channel reports
        // delivery even though this call posts nothing.
        result.Should().Be(AlertDeliveryResult.Sent);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyAsync_logs_the_response_body_when_the_webhook_call_fails()
    {
        // Slack puts the actionable reason (invalid_payload, channel_not_found, ...) in a
        // plain-text body; the status code alone cannot tell a rotated webhook from a bad payload.
        var handler = new CapturingHandler(HttpStatusCode.BadRequest, "invalid_payload");
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(false);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));
        var logger = new CapturingLogger();

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, logger);
        var result = await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        result.Should().Be(AlertDeliveryResult.PermanentlyRejected);
        logger.Messages.Should().ContainSingle(m => m.Contains("invalid_payload") && m.Contains("BadRequest"));
    }

    /// <summary>
    /// A 4xx (rotated webhook, channel_not_found) is static — the same request fails the same
    /// way on every retry — so it is recorded distinctly from a transient 5xx/429, the only
    /// kind a later pass can fix (M17).
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, AlertDeliveryResult.PermanentlyRejected)]
    [InlineData(HttpStatusCode.Forbidden, AlertDeliveryResult.PermanentlyRejected)]
    [InlineData(HttpStatusCode.NotFound, AlertDeliveryResult.PermanentlyRejected)]
    [InlineData(HttpStatusCode.Gone, AlertDeliveryResult.PermanentlyRejected)]
    [InlineData(HttpStatusCode.TooManyRequests, AlertDeliveryResult.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, AlertDeliveryResult.Failed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AlertDeliveryResult.Failed)]
    public async Task NotifyAsync_classifies_terminal_4xx_apart_from_transient_failures(
        HttpStatusCode status,
        AlertDeliveryResult expected
    )
    {
        var handler = new CapturingHandler(status, "channel_not_found");
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(false);
        var clock = new FakeClock(Instant.FromUtc(2026, 8, 30, 0, 0));

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        var result = await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        result.Should().Be(expected);
        await _budgetAlerts
            .DidNotReceive()
            .MarkBudgetAlertSlackSentAsync(Arg.Any<Guid>(), Arg.Any<Instant>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_marks_slack_sent_after_a_successful_post()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var repo = Substitute.For<IUsageRepository>();
        repo.GetNotificationSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(
                new NotificationSettings
                {
                    SlackWebhookUrl = "https://hooks.slack.com/services/T0/B0/xyz",
                    UpdatedAt = Instant.FromUtc(2026, 8, 30, 0, 0),
                }
            );
        _budgetAlerts.GetBudgetAlertSlackSentAsync(ClaimId, Arg.Any<CancellationToken>()).Returns(false);
        var now = Instant.FromUtc(2026, 8, 30, 0, 0);
        var clock = new FakeClock(now);

        var sut = new SlackAlertNotifier(http, repo, _budgetAlerts, clock, NullLogger<SlackAlertNotifier>.Instance);
        await sut.NotifyAsync(MakePayload(), TestContext.Current.CancellationToken);

        await _budgetAlerts.Received(1).MarkBudgetAlertSlackSentAsync(ClaimId, now, Arg.Any<CancellationToken>());
    }
}
