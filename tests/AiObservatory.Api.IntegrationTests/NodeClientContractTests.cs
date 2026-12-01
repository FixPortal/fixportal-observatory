using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AiObservatory.Audit.Contracts;
using AiObservatory.Data;
using AiObservatory.Data.Audit;
using AiObservatory.Testing;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>
/// The two Node clients against the real API on a real socket. Each side is otherwise tested only
/// against hand-written fixtures of the other, so a renamed field or a new response member would
/// pass both suites: the server ignores unknown members, and the poller rejects them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NodeClientContractTests : IDisposable
{
    private readonly OwnedTempDirectory _directory = OwnedTempDirectory.Create("aiobs-node-contract-");

    public void Dispose() => _directory.Delete();

    [Fact]
    public async Task The_sweep_clients_events_bind_every_counter_the_server_stores()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await ListeningApi(auditEnabled: false);
        var timestamp = DateTime
            .UtcNow.AddDays(-1)
            .ToString("yyyy-MM-dd'T'12:00:00.000'Z'", CultureInfo.InvariantCulture);
        var claudeHome = Path.Combine(_directory.Path, "claude");
        var codexHome = Path.Combine(_directory.Path, "codex");
        await WriteJsonLines(
            Path.Combine(claudeHome, "projects", "synthetic", "session.jsonl"),
            new
            {
                type = "assistant",
                timestamp,
                message = new
                {
                    id = "synthetic-message",
                    model = "claude-opus-5",
                    usage = new
                    {
                        input_tokens = 11,
                        output_tokens = 13,
                        cache_read_input_tokens = 17,
                        cache_creation_input_tokens = 42,
                        cache_creation = new { ephemeral_5m_input_tokens = 19, ephemeral_1h_input_tokens = 23 },
                    },
                },
            }
        );
        await WriteJsonLines(
            Path.Combine(codexHome, "sessions", "rollout-synthetic.jsonl"),
            new { type = "turn_context", payload = new { model = "gpt-5.5" } },
            new
            {
                type = "event_msg",
                timestamp,
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 31,
                            cached_input_tokens = 2,
                            output_tokens = 37,
                            reasoning_output_tokens = 29,
                        },
                    },
                },
            }
        );

        var output = await RunNode(
            ["clients/observatory-sweep.mjs"],
            new()
            {
                ["OBSERVATORY_URL"] = Origin(factory),
                ["OBSERVATORY_API_KEY"] = AiObservatoryApiFactory.AdminKey,
                ["OBSERVATORY_STATE"] = Path.Combine(_directory.Path, "state.json"),
                ["OBSERVATORY_LOCAL_SOURCES"] = "claude,codex",
                ["OBSERVATORY_MACHINE"] = $"contract-{Guid.NewGuid():N}",
                ["CLAUDE_HOME"] = claudeHome,
                ["CODEX_HOME"] = codexHome,
            },
            ct
        );

        using var scope = factory.Services.CreateScope();
        var events = await scope
            .ServiceProvider.GetRequiredService<AiObservatoryDbContext>()
            .UsageEvents.AsNoTracking()
            .ToListAsync(ct);
        events.Should().HaveCount(2, output);
        var claude = events.Single(e => e.Runtime == "claude");
        claude.InputTokens.Should().Be(11);
        claude.OutputTokens.Should().Be(13);
        claude.CacheReadTokens.Should().Be(17);
        claude.CacheWriteTokens.Should().Be(42);
        claude.CacheWrite1hTokens.Should().Be(23);
        claude.SourceId.Should().StartWith("claude-local@");
        var codex = events.Single(e => e.Runtime == "codex");
        codex.InputTokens.Should().Be(29);
        codex.OutputTokens.Should().Be(37);
        codex.CacheReadTokens.Should().Be(2);
        codex.ThoughtTokens.Should().Be(29);
        codex.Model.Should().Be("gpt-5.5");
    }

    [Fact]
    public async Task The_poll_client_accepts_the_generic_claim_and_seals_the_capture()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await ListeningApi(auditEnabled: true);
        using var admin = factory.CreateAdminClient();
        using var issued = await admin.PostAsJsonAsync("/api/audits/machines", new { schemaVersion = 1 }, ct);
        issued.EnsureSuccessStatusCode();
        var credential = await issued.Content.ReadFromJsonAsync<JsonElement>(ct);
        var machine = credential.GetProperty("machineId").GetGuid();
        Guid requestId;
        using (var scope = factory.Services.CreateScope())
        {
            var store = new AuditStore(
                scope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>(),
                scope.ServiceProvider.GetRequiredService<IClock>()
            );
            requestId = await store.CreateCaptureRequestAsync(
                machine,
                new(
                    new(2026, 10, 19),
                    new(2026, 10, 21),
                    [new(machine, "claude-local")],
                    [CheckCode.SourceAccounting],
                    [],
                    true
                ),
                scope.ServiceProvider.GetRequiredService<IClock>().GetCurrentInstant(),
                ct
            );
        }
        var sourceRoot = Path.Combine(_directory.Path, "source");
        await WriteJsonLines(
            Path.Combine(sourceRoot, "session.jsonl"),
            new
            {
                type = "assistant",
                sessionId = "s",
                uuid = "m",
                timestamp = "2026-10-20T12:00:00Z",
                message = new
                {
                    id = "m",
                    model = "claude-opus-5",
                    usage = new { input_tokens = 1, output_tokens = 2 },
                },
            }
        );
        var configuration = Path.Combine(_directory.Path, "poll.json");
        await File.WriteAllTextAsync(
            configuration,
            JsonSerializer.Serialize(
                new
                {
                    origin = Origin(factory),
                    key = credential.GetProperty("secret").GetString(),
                    allowLoopbackHttp = true,
                    machineId = machine,
                    stateDirectory = Path.Combine(_directory.Path, "poll-state"),
                    identityDirectory = Path.Combine(_directory.Path, "identity"),
                    sources = new[]
                    {
                        new
                        {
                            sourceId = "claude-local",
                            tool = "claude",
                            roots = new[] { sourceRoot },
                        },
                    },
                }
            ),
            ct
        );

        var output = await RunNode(
            ["clients/observatory-audit.mjs", "poll", "--config", configuration, "--once"],
            [],
            ct
        );

        output.Should().Contain("audit_poll_sealed");
        using var verify = factory.Services.CreateScope();
        var sealedCaptures = await verify
            .ServiceProvider.GetRequiredService<AiObservatoryDbContext>()
            .Database.SqlQuery<int>(
                $"""SELECT count(*)::int AS "Value" FROM "AuditCaptureRequests" r JOIN "AuditEvidenceCaptures" c ON c."RequestId" = r."Id" WHERE r."Id" = {requestId}"""
            )
            .SingleAsync(ct);
        sealedCaptures.Should().Be(1);
    }

    private static async Task<AiObservatoryApiFactory> ListeningApi(bool auditEnabled)
    {
        var factory = new AiObservatoryApiFactory();
        factory.ConfigurationOverrides["Audit:Enabled"] = auditEnabled ? "true" : "false";
        factory.UseKestrel(0);
        await factory.InitializeAsync();
        factory.StartServer();
        return factory;
    }

    private static string Origin(AiObservatoryApiFactory factory)
    {
        using var client = factory.CreateClient();
        return $"http://127.0.0.1:{client.BaseAddress!.Port}";
    }

    private static async Task WriteJsonLines(string path, params object[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, rows.Select(row => JsonSerializer.Serialize(row)));
    }

    private static async Task<string> RunNode(
        string[] arguments,
        Dictionary<string, string> environment,
        CancellationToken ct
    )
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "clients", "observatory-audit.mjs")))
        {
            root = root.Parent;
        }
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = root!.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ceiling.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ceiling.Token);
            var error = process.StandardError.ReadToEndAsync(ceiling.Token);
            await process.WaitForExitAsync(ceiling.Token);
            var combined = await output + await error;
            process.ExitCode.Should().Be(0, combined);
            return combined;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }
}
