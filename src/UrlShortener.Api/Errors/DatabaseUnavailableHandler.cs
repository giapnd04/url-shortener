using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.SqlClient;

namespace UrlShortener.Api.Errors;

/// <summary>
/// Failure scenario F8: SQL Server is down. A cache hit still redirects (no SQL needed), but a miss
/// cannot be answered. That is a temporary outage of a dependency, not a bug, so it returns
/// 503 + Retry-After ("try again later") instead of a generic 500, and logs a Warning, not an Error.
///
/// Only connection-level failures count; anything else (bad SQL, constraint violation) is a real
/// bug and still goes to GlobalExceptionHandler as 500.
/// </summary>
public sealed class DatabaseUnavailableHandler(IProblemDetailsService problemDetails, ILogger<DatabaseUnavailableHandler> logger)
    : IExceptionHandler
{
    public const int RetryAfterSeconds = 5;

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (!IsUnavailable(exception))
        {
            return false;
        }

        logger.LogWarning(exception, "SQL Server unavailable; answering 503");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "The service is temporarily unavailable.",
                Detail = "Please retry shortly.",
            },
        });
    }

    /// <summary>
    /// Connection-level SqlException: severity class 20 or higher (SqlClient reports network and login
    /// failures as fatal, class 20), or one of the well-known "cannot reach / cannot open" numbers.
    /// -2 is the client-side timeout.
    /// </summary>
    public static bool IsUnavailable(Exception exception) =>
        exception is SqlException sql
        && (sql.Class >= 20 || UnavailableNumbers.Contains(sql.Number));

    private static readonly HashSet<int> UnavailableNumbers =
    [
        -2,     // timeout
        2, 53,  // server not found / network path not found
        4060,   // cannot open database
        40613,  // database not currently available (Azure SQL)
        10053, 10054, 10060, 10061, // connection aborted / reset / timed out / refused
    ];
}
