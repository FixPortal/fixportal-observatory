using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>
/// Any authenticated principal passes every API-key check, so the JWT validation Program.cs wires is
/// the whole admin boundary for human callers. The pipeline, the Microsoft.Identity.Web handler and
/// its validators are the real ones; only the HTTP channel that downloads the tenant's metadata and
/// signing keys is answered locally.
/// </summary>
public sealed class EntraTokenValidationWafTests : IAsyncLifetime
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string OtherTenantId = "22222222-2222-2222-2222-222222222222";
    private const string ClientId = "33333333-3333-3333-3333-333333333333";
    private const string Instance = "https://login.microsoftonline.com/";
    private const string KeyId = "test-signing-key";

    // Microsoft.Identity.Web caches the tenant's issuer validator, with the HTTP client that reads the
    // signing keys, for the life of the process. A key per test would leave later tests reading the
    // first test's disposed key, so the tenant has one key and nothing disposes it.
    private static readonly RSA TenantKey = RSA.Create(2048);

    private static readonly string[] EntraVariables = ["AzureAd__Instance", "AzureAd__TenantId", "AzureAd__ClientId"];

    private readonly RSA _foreignKey = RSA.Create(2048);
    private readonly AiObservatoryApiFactory _factory = new() { Environment = Environments.Production };
    private WebApplicationFactory<Program> _host = null!;

    public ValueTask InitializeAsync()
    {
        // Program.cs reads AzureAd:ClientId while building, before factory configuration callbacks
        // apply, so the settings have to be environment variables, as they are in App Service.
        Environment.SetEnvironmentVariable("AzureAd__Instance", Instance);
        Environment.SetEnvironmentVariable("AzureAd__TenantId", TenantId);
        Environment.SetEnvironmentVariable("AzureAd__ClientId", ClientId);
        _host = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.BackchannelHttpHandler = new TenantMetadata(TenantKey)
                );
                // Microsoft.Identity.Web's issuer validator downloads the tenant metadata over its own client.
                services
                    .AddHttpClient(nameof(TenantMetadata))
                    .ConfigurePrimaryHttpMessageHandler(() => new TenantMetadata(TenantKey));
                services.Configure<AadIssuerValidatorOptions>(o => o.HttpClientName = nameof(TenantMetadata));
            })
        );
        _ = _host.Services;
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var variable in EntraVariables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
        await _host.DisposeAsync();
        await _factory.DisposeAsync();
        _foreignKey.Dispose();
    }

    [Fact]
    public async Task A_token_issued_by_this_tenant_for_this_api_is_accepted_for_reads_and_writes()
    {
        using var client = ClientWith(Token());
        var ct = TestContext.Current.CancellationToken;

        using var read = await client.GetAsync("/api/subscriptions", ct);
        using var write = await client.PostAsJsonAsync(
            "/api/subscriptions",
            new
            {
                provider = "anthropic",
                name = "token write",
                costAmount = 1m,
                currency = "GBP",
                billingDay = 1,
                activeFrom = "2026-01-01",
            },
            ct
        );

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        write.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("foreign-signature")]
    [InlineData("wrong-audience")]
    [InlineData("foreign-tenant")]
    [InlineData("expired")]
    [InlineData("no-scope-or-role")]
    public async Task A_token_that_fails_validation_gets_no_access(string defect)
    {
        var token = defect switch
        {
            "foreign-signature" => Token(key: _foreignKey),
            "wrong-audience" => Token(audience: "44444444-4444-4444-4444-444444444444"),
            "foreign-tenant" => Token(tenant: OtherTenantId),
            "expired" => Token(expires: DateTime.UtcNow.AddHours(-1)),
            "no-scope-or-role" => Token(scope: null),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        using var client = ClientWith(token);

        using var response = await client.GetAsync("/api/subscriptions", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private HttpClient ClientWith(string token)
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private string Token(
        RSA? key = null,
        string audience = ClientId,
        string tenant = TenantId,
        string? scope = "access_as_user",
        DateTime? expires = null
    )
    {
        var claims = new List<Claim>
        {
            new("tid", tenant),
            new("oid", "55555555-5555-5555-5555-555555555555"),
            new("sub", "subject"),
            new("ver", "2.0"),
        };
        if (scope is not null)
        {
            claims.Add(new Claim("scp", scope));
        }
        var until = expires ?? DateTime.UtcNow.AddHours(1);
        return new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = $"{Instance}{tenant}/v2.0",
                Audience = audience,
                Subject = new ClaimsIdentity(claims),
                NotBefore = until.AddHours(-2),
                IssuedAt = until.AddHours(-2),
                Expires = until,
                SigningCredentials = new SigningCredentials(
                    new RsaSecurityKey(key ?? TenantKey) { KeyId = KeyId },
                    SecurityAlgorithms.RsaSha256
                ),
            }
        );
    }

    private sealed class TenantMetadata(RSA key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.AbsoluteUri;
            object body;
            if (url.Contains(".well-known/openid-configuration", StringComparison.Ordinal))
            {
                body = new Dictionary<string, object>
                {
                    ["issuer"] = $"{Instance}{TenantId}/v2.0",
                    ["jwks_uri"] = $"{Instance}{TenantId}/discovery/v2.0/keys",
                    ["authorization_endpoint"] = $"{Instance}{TenantId}/oauth2/v2.0/authorize",
                    ["token_endpoint"] = $"{Instance}{TenantId}/oauth2/v2.0/token",
                };
            }
            else
            {
                var parameters = key.ExportParameters(false);
                body = new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = "RSA",
                            use = "sig",
                            kid = KeyId,
                            n = Base64UrlEncoder.Encode(parameters.Modulus),
                            e = Base64UrlEncoder.Encode(parameters.Exponent),
                            issuer = $"{Instance}{TenantId}/v2.0",
                        },
                    },
                };
            }
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                }
            );
        }
    }
}
