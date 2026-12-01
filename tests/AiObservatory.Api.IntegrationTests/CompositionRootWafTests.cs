using System.Net;
using System.Text.Json;
using AiObservatory.Data.Entities;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>Behaviour that exists only because of how Program.cs wires the pieces together.</summary>
[Trait("Category", "Integration")]
public sealed class CompositionRootWafTests
{
    [Fact]
    public async Task Provider_wire_names_are_the_lower_cased_member_names_under_the_hosts_own_options()
    {
        await using var factory = new AiObservatoryApiFactory { UseMigratedTemplate = true };
        var options = factory.Services.GetRequiredService<IOptions<HttpJsonOptions>>().Value.SerializerOptions;

        foreach (var provider in Enum.GetValues<Provider>())
        {
            var wireName = $"\"{provider.ToString().ToLowerInvariant()}\"";
            JsonSerializer.Serialize(provider, options).Should().Be(wireName);
            JsonSerializer.Deserialize<Provider>(wireName, options).Should().Be(provider);
        }
    }

    [Theory]
    [InlineData("Audit:Enabled", "true", "MaxChunkBytes")]
    [InlineData("Suggestions:SeatWindowDays", "-1", "SeatWindowDays")]
    public async Task An_invalid_option_stops_the_host_at_boot(string key, string value, string named)
    {
        await using var factory = new AiObservatoryApiFactory { UseMigratedTemplate = true };
        factory.ConfigurationOverrides[key] = value;
        if (key == "Audit:Enabled")
        {
            factory.ConfigurationOverrides["Audit:MaxChunkBytes"] = "-1";
        }

        var thrown = Record.Exception(() => factory.Services);

        thrown.Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain(named);
    }

    // One request per window, so the second from one client is refused. Behind a trusted proxy the
    // client is the forwarded address: if the limiter ran before UseForwardedHeaders, every caller
    // would share the proxy's bucket and the second client below would be refused too.
    [Fact]
    public async Task The_rate_limiter_partitions_by_the_forwarded_client_address()
    {
        await using var factory = new AiObservatoryApiFactory { UseMigratedTemplate = true };
        factory.ConfigurationOverrides["RateLimiting:ApiPermitLimit"] = "1";
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, BehindTrustedProxy>())
        );
        using var client = host.CreateClient();

        var first = await Version(client, "203.0.113.1");
        var otherClient = await Version(client, "203.0.113.2");
        var firstAgain = await Version(client, "203.0.113.1");

        first.Should().Be(HttpStatusCode.OK);
        otherClient.Should().Be(HttpStatusCode.OK);
        firstAgain.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static async Task<HttpStatusCode> Version(HttpClient client, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/version");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    private sealed class BehindTrustedProxy : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    (context, pipeline) =>
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
                        return pipeline(context);
                    }
                );
                next(app);
            };
    }
}
