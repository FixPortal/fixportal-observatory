using AiObservatory.Api.Audit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Testing;

namespace AiObservatory.Api.Tests.Audit;

/// <summary>
/// The two audit hosted loops: the gate that keeps them idle, and the catch that keeps one failed
/// pass from ending retention or verification for the life of the process.
/// </summary>
public class AuditWorkerLoopTests
{
    private static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Both_workers_stay_idle_unless_both_gates_are_on(bool enabled, bool workerEnabled)
    {
        var passes = 0;
        await using var services = new ServiceCollection()
            .AddScoped<AuditRetentionService>(_ => throw new InvalidOperationException($"pass {++passes}"))
            .AddScoped<AuditWorkerService>(_ => throw new InvalidOperationException($"pass {++passes}"))
            .BuildServiceProvider();
        var options = Options.Create(new AuditOptions { Enabled = enabled, WorkerEnabled = workerEnabled });
        using var retention = Retention(services, options, new SignalLogger<AuditRetentionWorker>());
        using var hosted = Hosted(services, options, new SignalLogger<AuditHostedWorker>());

        await retention.StartAsync(TestContext.Current.CancellationToken);
        await hosted.StartAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(retention.ExecuteTask!, hosted.ExecuteTask!)
            .WaitAsync(HangCeiling, TestContext.Current.CancellationToken);

        passes.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_retention_pass_is_logged_and_the_loop_waits_for_the_next_one()
    {
        await using var services = new ServiceCollection()
            .AddScoped<AuditRetentionService>(_ => throw new InvalidOperationException("database down"))
            .BuildServiceProvider();
        var logger = new SignalLogger<AuditRetentionWorker>();
        using var worker = Retention(services, Enabled(), logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        var first = await Task.WhenAny(logger.Warned, worker.ExecuteTask!)
            .WaitAsync(HangCeiling, TestContext.Current.CancellationToken);

        first.Should().BeSameAs(logger.Warned, "a failed pass must not end the loop");
        worker.ExecuteTask!.IsCompleted.Should().BeFalse("it is waiting for the hourly tick");
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_failed_verification_pass_is_followed_by_another()
    {
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        await using var services = new ServiceCollection()
            .AddScoped<AuditWorkerService>(_ =>
            {
                if (Interlocked.Increment(ref passes) == 2)
                {
                    secondPass.TrySetResult();
                }
                throw new InvalidOperationException("database down");
            })
            .BuildServiceProvider();
        using var worker = Hosted(services, Enabled(), new SignalLogger<AuditHostedWorker>());

        await worker.StartAsync(TestContext.Current.CancellationToken);
        var first = await Task.WhenAny(secondPass.Task, worker.ExecuteTask!)
            .WaitAsync(HangCeiling, TestContext.Current.CancellationToken);

        first.Should().BeSameAs(secondPass.Task, "a failed pass must be retried");
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    private static IOptions<AuditOptions> Enabled() =>
        Options.Create(new AuditOptions { Enabled = true, WorkerEnabled = true });

    private static AuditRetentionWorker Retention(
        ServiceProvider services,
        IOptions<AuditOptions> options,
        ILogger<AuditRetentionWorker> logger
    ) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            new FakeClock(Instant.FromUtc(2026, 9, 1, 0, 0)),
            logger
        );

    private static AuditHostedWorker Hosted(
        ServiceProvider services,
        IOptions<AuditOptions> options,
        ILogger<AuditHostedWorker> logger
    ) => new(services.GetRequiredService<IServiceScopeFactory>(), options, logger);

    private sealed class SignalLogger<T> : ILogger<T>
    {
        private readonly TaskCompletionSource _warned = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Warned => _warned.Task;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
            {
                _warned.TrySetResult();
            }
        }
    }
}
