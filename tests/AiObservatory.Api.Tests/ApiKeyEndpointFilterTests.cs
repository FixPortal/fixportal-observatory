using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace AiObservatory.Api.Tests;

public class ApiKeyEndpointFilterTests
{
    private readonly IConfiguration _config = Substitute.For<IConfiguration>();
    private readonly IHostEnvironment _env = Substitute.For<IHostEnvironment>();
    private readonly ApiKeyEndpointFilter _sut;

    public ApiKeyEndpointFilterTests()
    {
        // Default to a non-dev environment; the keyless-GET test overrides this per case.
        _env.EnvironmentName.Returns(Environments.Production);
        _sut = new ApiKeyEndpointFilter(_config, _env);
    }

    [Theory]
    // Keyless requests are allowed only in Development (reads and writes); any other
    // environment fails closed (503).
    [InlineData("GET", "Development", true, 200)]
    [InlineData("GET", "Production", false, 503)]
    [InlineData("POST", "Development", true, 200)]
    [InlineData("POST", "Production", false, 503)]
    public async Task InvokeAsync_WhenKeysNotConfigured_FailsClosedOutsideDev(
        string method,
        string environment,
        bool expectNext,
        int expectedStatus
    )
    {
        // Arrange
        _env.EnvironmentName.Returns(environment);
        _config["OBSERVATORY_API_KEY"].Returns((string?)null);
        _config["OBSERVATORY_READONLY_API_KEY"].Returns((string?)null);

        var httpContext = CreateHttpContext(method);
        var context = EndpointFilterInvocationContext.Create(httpContext);

        var nextCalled = false;
        ValueTask<object?> Next(EndpointFilterInvocationContext _)
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        }

        // Act
        var result = await _sut.InvokeAsync(context, Next);

        // Assert
        nextCalled.Should().Be(expectNext);
        if (expectNext)
        {
            result.Should().BeOfType<Ok>();
        }
        else
        {
            var statusResult = result.Should().BeOfType<StatusCodeHttpResult>().Subject;
            statusResult.StatusCode.Should().Be(expectedStatus);
        }
    }

    // A null read-only key is the unconfigured case; the admin key must still work there.
    [Theory]
    [InlineData("GET", null, "admin-key-12345", true)]
    [InlineData("GET", null, "wrong-key-12345", false)]
    [InlineData("GET", "readonly-key-12345", "readonly-key-12345", true)]
    [InlineData("GET", "readonly-key-12345", "admin-key-12345", true)]
    [InlineData("GET", "readonly-key-12345", "wrong-key-12345", false)]
    [InlineData("GET", "readonly-key-12345", "short", false)]
    [InlineData("POST", null, "admin-key-12345", true)]
    [InlineData("POST", null, "wrong-admin-key", false)]
    [InlineData("POST", null, "short", false)]
    public async Task InvokeAsync_WithConfiguredKeys_AllowsOnlyAMatchingKey(
        string method,
        string? readOnlyKey,
        string providedKey,
        bool allowed
    )
    {
        _config["OBSERVATORY_API_KEY"].Returns("admin-key-12345");
        _config["OBSERVATORY_READONLY_API_KEY"].Returns(readOnlyKey);
        var context = EndpointFilterInvocationContext.Create(CreateHttpContext(method, providedKey));
        var nextCalled = false;
        ValueTask<object?> Next(EndpointFilterInvocationContext _)
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        }

        var result = await _sut.InvokeAsync(context, Next);

        nextCalled.Should().Be(allowed);
        result.Should().BeOfType(allowed ? typeof(Ok) : typeof(UnauthorizedHttpResult));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task InvokeAsync_WhenUserAuthenticated_AllowsRegardlessOfKeys(string method)
    {
        // Arrange — keys configured, but no key header supplied. An Entra-authenticated
        // user (JWT bearer) must be allowed through for both reads and writes.
        _config["OBSERVATORY_API_KEY"].Returns("admin-key-12345");
        _config["OBSERVATORY_READONLY_API_KEY"].Returns("readonly-key-12345");

        var httpContext = CreateHttpContext(
            method,
            user: new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "chris")], authenticationType: "Bearer")
            )
        );
        var context = EndpointFilterInvocationContext.Create(httpContext);

        var nextCalled = false;
        ValueTask<object?> Next(EndpointFilterInvocationContext _)
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        }

        // Act
        var result = await _sut.InvokeAsync(context, Next);

        // Assert
        nextCalled.Should().BeTrue();
        result.Should().BeOfType<Ok>();
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task InvokeAsync_WhenMutation_RejectsValidReadOnlyKey(string method)
    {
        _config["OBSERVATORY_API_KEY"].Returns("admin-key-12345");
        _config["OBSERVATORY_READONLY_API_KEY"].Returns("readonly-key-12345");
        var context = EndpointFilterInvocationContext.Create(CreateHttpContext(method, "readonly-key-12345"));
        var nextCalled = false;
        ValueTask<object?> Next(EndpointFilterInvocationContext _)
        {
            nextCalled = true;
            return ValueTask.FromResult<object?>(Results.Ok());
        }

        var result = await _sut.InvokeAsync(context, Next);

        nextCalled.Should().BeFalse();
        result.Should().BeOfType<UnauthorizedHttpResult>();
    }

    private static DefaultHttpContext CreateHttpContext(string method, string? key = null, ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext { Request = { Method = method }, User = user ?? new ClaimsPrincipal() };
        if (key is not null)
        {
            context.Request.Headers["X-Observatory-Key"] = key;
        }

        return context;
    }
}
