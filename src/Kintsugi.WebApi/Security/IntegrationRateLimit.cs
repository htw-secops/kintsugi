using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Kintsugi.WebApi.Security;

/// <summary>
/// The rate limit on <c>/api/integration/</c> routes (IP-1011), per source address. Checked by the rate-limiting
/// middleware before the endpoint's filters run, so an anonymous caller is counted before any token is verified and
/// cannot make this server fetch Google's keys or parse tokens as fast as it likes.
/// </summary>
/// <remarks>The caller is another system reading a few times a day (the asset register reads host health four times a
/// day and on "Refresh now"), so sixty an hour is generous. Partitioned like <see cref="EnrollmentRateLimit"/>, for the
/// same reasons.</remarks>
public static class IntegrationRateLimit
{
    public const string PolicyName = "integration";

    public const int PermitLimit = 60;

    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    public static void Configure(RateLimiterOptions options) =>
        options.AddPolicy(PolicyName, httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                EnrollmentRateLimit.PartitionKey(httpContext.Connection.RemoteIpAddress?.ToString()),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = PermitLimit, Window = Window, QueueLimit = 0 }));
}
