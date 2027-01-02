using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;

namespace AiObservatory.Api.IntegrationTests;

[Trait("Category", "Integration")]
[Collection("FixedClockApiFactory")]
public class AdversarialReviewFindingsWafTests(FixedClockApiFactory fixture)
{
    private const string FindingsRoute = "/api/adversarial-review/findings";

    private AiObservatoryApiFactory Factory => fixture.Factory;

    [Fact]
    public void The_host_runs_on_the_fixed_clock_so_the_window_maths_cannot_straddle_midnight()
    {
        Factory.Services.GetRequiredService<IClock>().GetCurrentInstant().Should().Be(FixedClockApiFactory.Now);
    }

    private static JsonObject VersionedBody(string runId)
    {
        var body = JsonNode
            .Parse(
                """
                {
                  "repo":"example-app", "contractVersion":2, "population":"pooled-phase1",
                  "findings":[
                    {"chunkId":"single","findingId":"F1","severity":"medium","outcome":"accepted",
                     "raisedBy":[{"reviewer":"zai","model":"a"},{"reviewer":"zai","model":"b"}],"assessments":[]},
                    {"chunkId":"single","findingId":"F2","severity":"medium","outcome":"retained-unverified",
                     "raisedBy":[{"reviewer":"zai","model":"b"}],"assessments":[]}
                  ]
                }
                """
            )!
            .AsObject();
        body["runId"] = runId;
        return body;
    }

    [Fact]
    public async Task Versioned_detail_owns_counts_across_correction_empty_replacement_and_late_posts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"v2-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id);
        var body = VersionedBody(id);
        var route = $"/api/adversarial-review/runs?runId={id}";
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = (await client.GetFromJsonAsync<JsonElement>(route, ct))[0];
        first.GetProperty("contractVersion").GetInt32().Should().Be(2);
        first.GetProperty("issuesRaised").GetInt32().Should().Be(2);
        first.GetProperty("issuesAccepted").GetInt32().Should().Be(1);
        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={id}", ct);
        rows[1].GetProperty("outcome").GetString().Should().Be("retained-unverified");

        body["findings"]![1]!["outcome"] = "accepted";
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SeedRunAsync(client, id);
        var corrected = (await client.GetFromJsonAsync<JsonElement>(route, ct))[0];
        corrected.GetProperty("issuesAccepted").GetInt32().Should().Be(2);
        corrected.GetProperty("costPerAcceptedFinding").GetDecimal().Should().Be(0.5m);

        body["findings"] = new JsonArray();
        var legacy = new { runId = id, findings = Array.Empty<object>() };
        var posts = await Task.WhenAll(
            client.PostAsJsonAsync(FindingsRoute, legacy, ct),
            client.PostAsJsonAsync(FindingsRoute, body, ct)
        );
        posts[0].StatusCode.Should().Be(HttpStatusCode.Conflict);
        posts[1].StatusCode.Should().Be(HttpStatusCode.OK);
        await SeedRunAsync(client, id, reviewer: "openai");
        await SeedRunAsync(client, id);
        var final = await client.GetFromJsonAsync<JsonElement>(route, ct);
        final.GetArrayLength().Should().Be(2);
        foreach (var row in final.EnumerateArray())
        {
            row.GetProperty("contractVersion").GetInt32().Should().Be(2);
            row.GetProperty("findingsCaptured").GetBoolean().Should().BeTrue();
            row.GetProperty("issuesRaised").GetInt32().Should().Be(0);
            row.GetProperty("issuesAccepted").GetInt32().Should().Be(0);
            row.GetProperty("costPerAcceptedFinding").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Theory]
    [InlineData("example-app")]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Versioned_detail_keeps_the_first_named_repository_across_competing_late_posts(string? repo)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"repo-v2-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id, repo: null);
        var body = VersionedBody(id);
        body["repo"] = repo;
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        const string runs = "/api/adversarial-review/runs";
        Task<HttpResponseMessage> Claim(string reviewer, string name) =>
            client.PostAsJsonAsync(
                runs,
                new
                {
                    RunId = id,
                    Reviewer = reviewer,
                    Role = "reviewer",
                    Model = "test-model",
                    Repo = name,
                    InputTokens = 1,
                    OutputTokens = 1,
                    CostUsd = 1m,
                    ReviewDurationMs = 1,
                    IssuesRaised = 0,
                    IssuesAccepted = 0,
                },
                ct
            );

        var responses = await Task.WhenAll(Claim("vendor-a", "example-app"), Claim("vendor-b", "other-app"));
        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict]);
        var bound = responses[0].IsSuccessStatusCode ? "example-app" : "other-app";
        if (!string.IsNullOrWhiteSpace(repo))
        {
            bound.Should().Be(repo);
        }
        var detail = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={id}", ct);
        detail[0].GetProperty("repo").GetString().Should().Be(bound);
        await SeedRunAsync(client, id, repo: "  ", reviewer: "late");
        var participants = await client.GetFromJsonAsync<JsonElement>($"{runs}?runId={id}", ct);
        participants
            .EnumerateArray()
            .Select(row => row.GetProperty("repo").GetString())
            .Should()
            .OnlyContain(name => name == bound);
        body["repo"] = "  ";
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        body["repo"] = bound;
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("different-model", 2, HttpStatusCode.Conflict)]
    [InlineData("GLM-5.3", 0, HttpStatusCode.Conflict)]
    [InlineData("glm-5.3", 2, HttpStatusCode.OK)]
    [InlineData("glm-5.3", 0, HttpStatusCode.OK)]
    public async Task Versioned_usage_corrections_require_the_original_model(
        string model,
        int cost,
        HttpStatusCode expected
    )
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"model-v2-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id);
        (await client.PostAsJsonAsync(FindingsRoute, VersionedBody(id), ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        const string runs = "/api/adversarial-review/runs";
        var route = $"{runs}?runId={id}";
        var before = await client.GetFromJsonAsync<JsonElement>(route, ct);
        var correction = new
        {
            RunId = id,
            Reviewer = "zai",
            Role = "reviewer",
            Model = model,
            Summary = "Corrected",
            ChunkCount = 3,
            InputTokens = 16,
            OutputTokens = 8,
            CostUsd = cost,
            ReviewDurationMs = 100,
            IssuesRaised = 0,
            IssuesAccepted = 0,
        };
        (await client.PostAsJsonAsync(runs, correction, ct)).StatusCode.Should().Be(expected);
        var after = await client.GetFromJsonAsync<JsonElement>(route, ct);
        if (expected == HttpStatusCode.Conflict)
        {
            JsonElement.DeepEquals(before, after).Should().BeTrue();
            return;
        }
        var row = after[0];
        row.GetProperty("summary").GetString().Should().Be("Corrected");
        row.GetProperty("chunkCount").GetInt32().Should().Be(3);
        row.GetProperty("costUsd").GetDecimal().Should().Be(cost == 0 ? 1m : 2m);
        row.GetProperty("inputTokens").GetInt64().Should().Be(cost == 0 ? 1 : 16);
        row.GetProperty("outputTokens").GetInt64().Should().Be(cost == 0 ? 1 : 8);
        row.GetProperty("reviewDurationMs").GetInt64().Should().Be(100);
        row.GetProperty("issuesAccepted").GetInt32().Should().Be(1);
        row.GetProperty("costPerAcceptedFinding").GetDecimal().Should().Be(cost == 0 ? 1m : 2m);
    }

    [Theory]
    [InlineData("zai")]
    [InlineData("other-vendor")]
    public async Task A_judge_assessment_gets_no_raiser_credit_and_stale_detail_cannot_revive_a_deleted_run(
        string vendor
    )
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"role-v2-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id);
        var judge = new
        {
            Reviewer = vendor,
            Model = "judge",
            Role = "judge",
            RunId = id,
            Repo = "example-app",
            InputTokens = 1,
            OutputTokens = 1,
            CostUsd = 1m,
            ReviewDurationMs = 1,
            IssuesRaised = 0,
            IssuesAccepted = 0,
        };
        const string runs = "/api/adversarial-review/runs";
        (await client.PostAsJsonAsync(runs, judge, ct)).IsSuccessStatusCode.Should().BeTrue();
        var body = VersionedBody(id);
        body["findings"]![0]!["assessments"]!
            .AsArray()
            .Add(
                new JsonObject
                {
                    ["reviewer"] = vendor,
                    ["model"] = "judge",
                    ["verdict"] = "agree",
                }
            );
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={id}", ct);
        detail[0].GetProperty("assessments")[0].GetProperty("reviewer").GetString().Should().Be(vendor);
        var participants = await client.GetFromJsonAsync<JsonElement>($"{runs}?runId={id}", ct);
        var row = participants.EnumerateArray().Single(r => r.GetProperty("role").GetString() == "judge");
        row.GetProperty("issuesRaised").GetInt32().Should().Be(0);
        row.GetProperty("issuesAccepted").GetInt32().Should().Be(0);
        (await client.DeleteAsync($"{runs}/{id}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(runs, judge, ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("[\"private text\"]")]
    [InlineData("null")]
    [InlineData("{\"contractVersion\":null,")]
    [InlineData("{\"contractVersion\":\"2\",")]
    public async Task Invalid_wire_shapes_cannot_replace_detail(string prefix)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"wire-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id);
        var body = VersionedBody(id);
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        body.Remove("contractVersion");
        body["findings"] = new JsonArray();
        if (prefix.Contains("null", StringComparison.Ordinal))
        {
            body.Remove("population");
        }
        var json = prefix.StartsWith('{') ? prefix + body.ToJsonString()[1..] : prefix;
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.PostAsync(FindingsRoute, content, ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(ct)).Should().NotContain("private text");
        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={id}", ct);
        rows.GetArrayLength().Should().Be(2);
    }

    [Theory]
    [InlineData("unversioned")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("private")]
    [InlineData("high")]
    [InlineData("future")]
    [InlineData("population")]
    [InlineData("duplicate")]
    [InlineData("foreign")]
    [InlineData("foreign-assessor")]
    public async Task Invalid_versioned_replacement_keeps_the_previous_set(string mutation)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var id = $"bad-v2-{Guid.NewGuid():N}";
        await SeedRunAsync(client, id);
        var body = VersionedBody(id);
        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var finding = body["findings"]![1]!;
        switch (mutation)
        {
            case "unversioned":
                body.Remove("contractVersion");
                body.Remove("population");
                break;
            case "unknown":
                finding["outcome"] = "other";
                break;
            case "missing":
                body.Remove("findings");
                break;
            case "private":
                finding["report"] = "private text";
                break;
            case "high":
                finding["severity"] = "high";
                break;
            case "future":
                body["contractVersion"] = 3;
                break;
            case "population":
                body["population"] = "other";
                break;
            case "foreign-assessor":
                finding["assessments"]!
                    .AsArray()
                    .Add(
                        new JsonObject
                        {
                            ["reviewer"] = "absent",
                            ["model"] = "other",
                            ["verdict"] = "agree",
                        }
                    );
                break;
            case "foreign":
                finding["raisedBy"]![0]!["reviewer"] = "absent";
                break;
            case "duplicate":
                break;
            default:
                throw new ArgumentException("Unknown fixture", nameof(mutation));
        }
        var json = body.ToJsonString();
        if (mutation == "duplicate")
        {
            json = json.Insert(1, "\"contractVersion\":2,");
        }
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.PostAsync(FindingsRoute, content, ct);
        response
            .StatusCode.Should()
            .Be(mutation is "foreign" or "foreign-assessor" ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(ct)).Should().NotContain("private text");
        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={id}", ct);
        rows.GetArrayLength().Should().Be(2);
        rows[1].GetProperty("outcome").GetString().Should().Be("retained-unverified");
    }

    private static string FixtureDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "superpowers", "contracts", "panel-findings");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("panel-findings contract fixtures not found above the test binaries");
    }

    private static JsonObject ValidBody(string runId, string? repo = "example-app")
    {
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDir(), "post-valid.json")))!.AsObject();
        body["runId"] = runId;
        body["repo"] = repo;
        return body;
    }

    public static TheoryData<string> InvalidCaseNames()
    {
        var data = new TheoryData<string>();
        var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDir(), "post-invalid-cases.json")))!.AsArray();
        foreach (var c in cases.Where(c => c!["body"] is not null))
        {
            data.Add(c!["name"]!.GetValue<string>());
        }
        return data;
    }

    private async Task SeedRunAsync(
        HttpClient client,
        string runId,
        string? repo = "example-app",
        string reviewer = "zai"
    )
    {
        var body = new
        {
            EventType = "adversarial-review-run",
            Reviewer = reviewer,
            Model = "glm-5.3",
            InputTokens = 1,
            OutputTokens = 1,
            CostUsd = 1m,
            ReviewDurationMs = 1,
            IssuesRaised = 2,
            IssuesAccepted = 1,
            RunId = runId,
            Role = "reviewer",
            Repo = repo,
        };
        (await client.PostAsJsonAsync("/api/adversarial-review/runs", body, TestContext.Current.CancellationToken))
            .IsSuccessStatusCode.Should()
            .BeTrue();
    }

    [Fact]
    public async Task Posted_findings_come_back_with_their_raisers_and_assessors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"findings-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);

        var post = await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct);
        post.StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}", ct);

        rows.GetArrayLength().Should().Be(4);
        var corroborated = rows.EnumerateArray()
            .Single(r =>
                r.GetProperty("chunkId").GetString() == "C1" && r.GetProperty("findingId").GetString() == "F2"
            );
        corroborated.GetProperty("raisedBy").GetArrayLength().Should().Be(2);
        corroborated.GetProperty("assessments")[0].GetProperty("verdict").GetString().Should().Be("agree");
        corroborated.GetProperty("repo").GetString().Should().Be("example-app");
    }

    // The window floor is a UTC midnight, so "tomorrow" is always after a row recorded now,
    // "yesterday" always before it, and today's own date (offset 0) opens the window at or before it.
    // The host runs on a fixed clock, so "now" cannot cross UTC midnight between the date and the post.
    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    public async Task The_since_window_keeps_only_findings_recorded_on_or_after_it(int dayOffset, bool expectedPresent)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"since-{Guid.NewGuid():N}";
        var since = FixedClockApiFactory
            .Now.InUtc()
            .Date.PlusDays(dayOffset)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await SeedRunAsync(client, runId);
        (await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?since={since}", ct);

        rows.EnumerateArray().Any(r => r.GetProperty("runId").GetString() == runId).Should().Be(expectedPresent);
    }

    [Fact]
    public async Task A_named_run_is_returned_whole_whatever_the_window()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"named-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        (await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var tomorrow = FixedClockApiFactory
            .Now.InUtc()
            .Date.PlusDays(1)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}&since={tomorrow}", ct);

        rows.GetArrayLength().Should().Be(4);
    }

    [Fact]
    public async Task A_malformed_since_is_a_400()
    {
        using var client = Factory.CreateAdminClient();

        var response = await client.GetAsync($"{FindingsRoute}?since=last-week", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_repost_replaces_the_set_and_leaves_no_stale_findings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"replace-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        (await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var smaller = ValidBody(runId);
        smaller["findings"] = new JsonArray(smaller["findings"]!.AsArray()[0]!.DeepClone());
        (await client.PostAsJsonAsync(FindingsRoute, smaller, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(FindingsRoute, smaller, ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}", ct);
        rows.GetArrayLength().Should().Be(1);
        rows[0].GetProperty("assessments").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Concurrent_posts_for_one_run_all_succeed_and_leave_one_consistent_set()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"concurrent-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct))
        );

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}", ct);
        rows.GetArrayLength().Should().Be(4);
    }

    [Theory]
    [MemberData(nameof(InvalidCaseNames))]
    public async Task Invalid_bodies_are_a_400_that_never_echoes_input(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"invalid-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId, "x");
        var cases = JsonNode
            .Parse(await File.ReadAllTextAsync(Path.Combine(FixtureDir(), "post-invalid-cases.json"), ct))!
            .AsArray();
        var body = cases.Single(c => c!["name"]!.GetValue<string>() == name)!["body"]!.DeepClone().AsObject();
        body["runId"] = runId;

        var response = await client.PostAsJsonAsync(FindingsRoute, body, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(ct)).Should().NotContain("drop").And.NotContain("Open AI");
    }

    [Fact]
    public async Task A_model_over_200_characters_is_a_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"longmodel-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        var body = ValidBody(runId);
        body["findings"]![0]!["raisedBy"]![0]!["model"] = new string('m', 201);

        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_repeated_assessor_is_a_400_so_one_assessor_cannot_count_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"dupassess-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        var body = ValidBody(runId);
        var assessment = JsonNode.Parse("""{"reviewer":"Openai","model":"m","verdict":"agree"}""")!;
        body["findings"]![0]!["assessments"] = new JsonArray(assessment.DeepClone(), assessment.DeepClone());

        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task More_than_2000_findings_is_a_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"toomany-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        var findings = new JsonArray();
        for (var i = 0; i < 2001; i++)
        {
            findings.Add(
                JsonNode.Parse(
                    $$"""{"chunkId":"single","findingId":"F{{i}}","severity":"low","outcome":"dropped","raisedBy":[{"reviewer":"zai","model":"m"}],"assessments":[]}"""
                )
            );
        }
        var body = new JsonObject
        {
            ["runId"] = runId,
            ["repo"] = "example-app",
            ["findings"] = findings,
        };

        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_run_with_no_run_rows_is_a_404()
    {
        using var client = Factory.CreateAdminClient();

        var response = await client.PostAsJsonAsync(
            FindingsRoute,
            ValidBody($"norun-{Guid.NewGuid():N}"),
            TestContext.Current.CancellationToken
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_repo_that_differs_from_the_run_rows_is_a_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"repo-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId, "example-app");

        var response = await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId, "another-app"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Run_rows_that_disagree_on_repo_reject_a_post_matching_only_one()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"splitrepo-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId, "repo-a", "zai");
        await SeedRunAsync(client, runId, "repo-b", "openai");

        var response = await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId, "repo-a"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_mixed_case_reviewer_is_accepted_and_stored_lowercase()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"case-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId, reviewer: "OpenAI");
        var body = ValidBody(runId);
        body["findings"]![0]!["raisedBy"]![0]!["reviewer"] = "OpenAI";

        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}", ct);
        rows.EnumerateArray()
            .Single(r => r.GetProperty("findingId").GetString() == "F1" && r.GetProperty("chunkId").GetString() == "C1")
            .GetProperty("raisedBy")[0]
            .GetProperty("reviewer")
            .GetString()
            .Should()
            .Be("openai");
    }

    [Fact]
    public async Task One_vendor_with_two_models_is_two_independent_raisers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"twoseats-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        var body = ValidBody(runId);
        body["findings"] = new JsonArray(
            JsonNode.Parse(
                """{"chunkId":"single","findingId":"F1","severity":"high","outcome":"accepted","raisedBy":[{"reviewer":"anthropic","model":"claude-opus-5-5"},{"reviewer":"anthropic","model":"claude-sonnet-5-5"}],"assessments":[]}"""
            )
        );

        (await client.PostAsJsonAsync(FindingsRoute, body, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Deleting_the_run_removes_its_findings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = Factory.CreateAdminClient();
        var runId = $"delete-{Guid.NewGuid():N}";
        await SeedRunAsync(client, runId);
        (await client.PostAsJsonAsync(FindingsRoute, ValidBody(runId), ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.DeleteAsync($"/api/adversarial-review/runs/{runId}", ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        var rows = await client.GetFromJsonAsync<JsonElement>($"{FindingsRoute}?runId={runId}", ct);
        rows.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Read_only_key_cannot_post_findings()
    {
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await Factory
            .CreateReadOnlyClient()
            .PostAsync(FindingsRoute, body, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
