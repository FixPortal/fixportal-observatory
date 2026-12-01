using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>
/// Every route the host maps under /api (the IDE partner surface has its own key and its own
/// tests) must refuse a caller with no key. The route table is enumerated from the running host
/// rather than listed by hand, so a route mapped outside the /api group, or one added later
/// without the group filter, is caught instead of silently shipping open. A verb the table
/// maps is exercised with that verb; the existing attachment tests cover only a hand-picked
/// subset of GETs and one POST.
/// </summary>
[Collection("ApiFactory")]
public class AnonymousRouteSweepTests(AiObservatoryApiFactory factory)
{
    private const string IdePrefix = "/api/ide/v1";

    // Minimal API binds parameters before the endpoint filters run, so a route with a required
    // query parameter answers 400 to a request that omits it, whoever the caller is. These
    // routes get the parameter so the request reaches the key check.
    // The same holds for the body: a route bound to an array answers 400 to an object.
    private static readonly HashSet<string> ArrayBodies = ["POST /api/spend/entries"];

    private static readonly Dictionary<string, string> RequiredQuery = new(StringComparer.Ordinal)
    {
        ["GET /api/events"] = "?provider=Anthropic",
        ["PATCH /api/events/00000000-0000-0000-0000-000000000000/cost"] = "?provider=Anthropic",
    };

    [Fact]
    public async Task EveryApiRouteAndVerbRefusesACallerWithNoKey()
    {
        var routes = MappedApiRoutes(factory);
        routes.Should().NotBeEmpty("the sweep must see the mapped table, not an empty one");
        using var client = factory.CreateAnonymousClient();
        var notRefused = new List<string>();

        foreach (var (method, path) in routes)
        {
            var query = RequiredQuery.GetValueOrDefault($"{method} {path}", "");
            using var request = new HttpRequestMessage(new HttpMethod(method), path + query);
            if (method is not ("GET" or "DELETE"))
            {
                var body = ArrayBodies.Contains($"{method} {path}") ? "[]" : "{}";
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                notRefused.Add($"{method} {path} -> {(int)response.StatusCode}");
            }
        }

        notRefused.Should().BeEmpty("every /api route must answer 401 to a caller with no key");
    }

    // The shared host has Audit off, so the audit, machine and evidence routes are not in its table.
    [Fact]
    public async Task EveryRouteAnAuditEnabledHostAddsAlsoRefusesACallerWithNoKey()
    {
        await using var audited = new AiObservatoryApiFactory();
        audited.ConfigurationOverrides["Audit:Enabled"] = "true";
        await audited.InitializeAsync();
        var added = MappedApiRoutes(audited).Except(MappedApiRoutes(factory)).ToList();
        added.Should().Contain(("POST", "/api/audits/machines/"));
        using var client = audited.CreateAnonymousClient();
        var notRefused = new List<string>();

        foreach (var (method, path) in added)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is not ("GET" or "DELETE"))
            {
                request.Content = new StringContent("""{"schemaVersion":1}""", Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                notRefused.Add($"{method} {path} -> {(int)response.StatusCode}");
            }
        }

        notRefused.Should().BeEmpty("every audit route must answer 401 to a caller with no key");
    }

    // The sweeps cover /api; anything mapped elsewhere is unauthenticated unless it brings its own
    // check, so a new one has to be added here on purpose.
    [Fact]
    public void NothingIsMappedOutsideApiExceptTheBuildIdentityAndTheDevelopmentOpenApiDocument()
    {
        var outside = factory
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => "/" + endpoint.RoutePattern.RawText?.TrimStart('/'))
            .Where(template => !template.StartsWith("/api/", StringComparison.Ordinal));

        outside.Should().BeEquivalentTo("/version", "/openapi/{documentName}.json");
    }

    // The limiter only applies where a route asks for it.
    [Fact]
    public void EveryApiRouteAsksForTheRateLimiter()
    {
        var unlimited = factory
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint =>
                endpoint.RoutePattern.RawText!.TrimStart('/').StartsWith("api/", StringComparison.Ordinal)
            )
            .Where(endpoint => endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != "api")
            .Select(endpoint => endpoint.DisplayName);

        unlimited.Should().BeEmpty();
    }

    [Fact]
    public void TheSweepSeesTheRoutesTheAttachmentTestsAlreadyNameAndTheDeletePurges()
    {
        var routes = MappedApiRoutes(factory);

        routes.Should().Contain(("GET", "/api/spend/reporting"));
        routes.Should().Contain(("GET", "/api/notification-settings"));
        routes.Should().Contain(("DELETE", "/api/aggregates"));
        routes.Should().Contain(("DELETE", "/api/insights"));
    }

    private static List<(string Method, string Path)> MappedApiRoutes(AiObservatoryApiFactory host)
    {
        var routes = new List<(string, string)>();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var template = "/" + endpoint.RoutePattern.RawText?.TrimStart('/');
            if (
                !template.StartsWith("/api/", StringComparison.Ordinal)
                || template.StartsWith(IdePrefix + "/", StringComparison.Ordinal)
            )
            {
                continue;
            }

            var path = FillParameters(template);
            var methods = endpoint.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods;
            foreach (var method in methods)
            {
                routes.Add((method, path));
            }
        }

        return routes;
    }

    private static string FillParameters(string template)
    {
        return string.Join('/', template.Split('/').Select(Fill));
    }

    private static string Fill(string segment)
    {
        if (!segment.StartsWith('{'))
        {
            return segment;
        }
        return segment.Contains(":int", StringComparison.Ordinal) ? "0" : Guid.Empty.ToString();
    }
}
