using System.Diagnostics;
using System.Net;
using UrlShortener.IntegrationTests.Infrastructure;

namespace UrlShortener.IntegrationTests;

/// <summary>
/// Failure scenario F2: Redis is up but slow. CLIENT PAUSE makes Redis hold every client's commands
/// for the given time, like a blocked or overloaded server. The API must give up after its short
/// timeout (250 ms) and answer from SQL instead of waiting.
/// </summary>
[Collection(SqlCollection.Name)]
public class SlowRedisTests(ApiFactory api)
{
    [Fact]
    public async Task Slow_redis_times_out_quickly_and_redirect_is_served_from_sql()
    {
        var (_, key) = await api.CreateClientAsync();
        var code = await ApiFactory.CreateLinkAsync(api.CreateClientWithKey(key), "https://example.com/slow-redis");
        var anon = api.CreateClientWithKey(null);
        await anon.GetAsync($"/{code}"); // cached, so a working Redis would answer this one

        var redis = await api.RedisDbAsync();
        await redis.ExecuteAsync("CLIENT", "PAUSE", "1500", "ALL");

        var watch = Stopwatch.StartNew();
        var response = await anon.GetAsync($"/{code}");
        watch.Stop();

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://example.com/slow-redis", response.Headers.Location?.OriginalString);
        // GET and SET each wait at most ~250 ms before falling back; a hung request would take >= 1.5 s.
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1200), $"redirect took {watch.Elapsed} while Redis was paused for 1.5 s");

        await Task.Delay(1600); // let the pause end so later tests see a normal Redis
    }
}
