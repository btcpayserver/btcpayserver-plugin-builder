using System.Threading.RateLimiting;

namespace PluginBuilder;

public class Policies
{
    public const string OwnPlugin = "OwnPlugin";
    public const string PublicApiRateLimit = "PublicApiRateLimit";
    public const string ForgotPasswordRateLimit = "ForgotPasswordRateLimit";
    public const string PasswordResetRateLimit = "PasswordResetRateLimit";
    public const string LoginRateLimit = "LoginRateLimit";
    public const string TwoFactorRateLimit = "TwoFactorRateLimit";
    public const string BtcMapsSubmitRateLimit = "BtcMapsSubmitRateLimit";
    public const string BuildCreateRateLimit = "BuildCreateRateLimit";

    // Each step has its own quota. Authenticator and recovery codes share the second step.
    public static IEnumerable<(string Name, TokenBucketRateLimiterOptions Options)> GetAuthRateLimits()
    {
        yield return (ForgotPasswordRateLimit, Limit(perMinute: 1, burst: 3));
        yield return (PasswordResetRateLimit, Limit(perMinute: 5, burst: 5));
        yield return (LoginRateLimit, Limit(perMinute: 5, burst: 5));
        yield return (TwoFactorRateLimit, Limit(perMinute: 5, burst: 5));
    }

    public static TokenBucketRateLimiterOptions GetBuildCreateRateLimit() => Limit(perMinute: 60, burst: 5);

    private static TokenBucketRateLimiterOptions Limit(int perMinute, int burst) => new()
    {
        TokenLimit = burst,
        TokensPerPeriod = 1,
        ReplenishmentPeriod = TimeSpan.FromSeconds(60d / perMinute),
        QueueLimit = 0
    };
}
