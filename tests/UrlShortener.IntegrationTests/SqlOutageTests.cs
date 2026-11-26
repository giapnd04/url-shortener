using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;
using Testcontainers.Redis;
using UrlShortener.Infrastructure;
using UrlShortener.Infrastructure.Caching;
using UrlShortener.IntegrationTests.Infrastructure;

namespace UrlShortener.IntegrationTests;

/// <summary>
/// App whose SQL Server is unreachable from the start: the connection string points at a closed
/// local port. Redis is real, so cached links can still be served.
/// </summary>
public sealed class SqlDownFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7.4-alpine").Build();

    public Task InitializeAsync() => _redis.StartAsync();

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _redis.DisposeAsync();
    }

    public async Task<IDatabase> RedisDbAsync() =>
        (await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString())).GetDatabase();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Port 1 on loopback: nothing listens there, so every connection attempt is refused.
            [$"ConnectionStrings:{InfrastructureSetup.ConnectionStringName}"] =
                "Server=127.0.0.1,1;Database=UrlShortener;User Id=sa;Password=not-used;Connect Timeout=2;TrustServerCertificate=True",
            [$"ConnectionStrings:{CacheOptions.RedisConnectionStringName}"] = _redis.GetConnectionString(),
            ["Analytics:Enabled"] = "false",
        }));
    }
}

/// <summary>Failure scenario F8: SQL Server down.</summary>
public class SqlOutageTests(SqlDownFactory api) : IClassFixture<SqlDownFactory>
{
    [Fact]
    public async Task Cached_link_still_redirects_while_sql_is_down()
    {
        const string code = "sqlD0wn";
        var value = """{"i":1,"t":"https://example.com/still-works","s":"active","e":null,"u":"2026-11-26T00:00:00Z"}""";
        await (await api.RedisDbAsync()).StringSetAsync(RedisLinkCache.Key(code), value, TimeSpan.FromMinutes(5));

        var response = await api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync($"/{code}");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://example.com/still-works", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Cache_miss_returns_503_with_retry_after_not_500()
    {
        var response = await api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync($"/{FakeCodeGenerator.NewCode()}");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.DoesNotContain("127.0.0.1", body); // no connection details leak
    }

    [Fact]
    public async Task Readiness_is_unhealthy_while_sql_is_down()
    {
        var response = await api.CreateClient().GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync());
    }
}
