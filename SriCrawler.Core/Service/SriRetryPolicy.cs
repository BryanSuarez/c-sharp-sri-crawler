namespace DescagaCompronanteSRI.Services;

public static class SriRetryPolicy
{
    public const int QueryAttempts = 4;
    public const int DownloadAttempts = 3;

    // A lost SRI session is opened again within the same attempt. Every renewal repeats login and query.
    public const int SessionRenewals = 2;
    // Consecutive failed downloads that suggest a lost session the portal did not announce.
    public const int SuspiciousDownloadFailures = 3;

    public static readonly TimeSpan XmlDownloadTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PdfDownloadTimeout = TimeSpan.FromSeconds(40);

    // After SRI rejects the CAPTCHA in every query attempt, wait before asking again. Nothing tries to solve it.
    public static readonly IReadOnlyList<TimeSpan> CaptchaDeferrals =
        [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    public static TimeSpan CaptchaBackoff(int attempt) => TimeSpan.FromSeconds(4 * attempt);

    public static TimeSpan QueryBackoff(int attempt) => TimeSpan.FromSeconds(2 * attempt);

    public static TimeSpan DownloadBackoff(int attempt) => TimeSpan.FromMilliseconds(1_500 * attempt);
}
