using DescagaCompronanteSRI.Diagnostics;
using DescagaCompronanteSRI.Models.Enums;
using Microsoft.Playwright;

namespace DescagaCompronanteSRI.Jobs;

/// <summary>Stable codes that explain why an extraction failed or is waiting. Clients translate them by code.</summary>
public static class ExtractionFailures
{
    public const string Interrupted = "interrupted";
    public static readonly string Captcha = ExtractionDiagnostics.Name(ExtractionErrorCode.CaptchaRejected);
    public static readonly string Portal = ExtractionDiagnostics.Name(ExtractionErrorCode.PortalUnavailable);
    public static readonly string Stalled = ExtractionDiagnostics.Name(ExtractionErrorCode.ExtractionStalled);

    // Attempts that are repeated shortly after, up to the same common limit.
    public static readonly string[] Transient = [Interrupted, Portal, Stalled];

    public static string Classify(Exception exception) =>
        exception is TimeoutException || exception is PlaywrightException && exception.Message.Contains("net::ERR_", StringComparison.Ordinal)
            ? Portal : Interrupted;

    public static string? Describe(string? code) => code switch
    {
        null => null,
        "credentialsRejected" => "SRI rejected the user or password. Update the credentials before trying again.",
        "accountLocked" => "SRI reports that the account is locked or disabled.",
        "loginFailed" => "SRI rejected the login without an identifiable reason.",
        "captchaRejected" => "SRI asked for a CAPTCHA that the crawler does not solve.",
        "sessionExpired" => "SRI kept closing the session before the downloads finished.",
        "portalUnavailable" => "SRI did not answer in time.",
        "portalAccessFailed" => "The received documents section of SRI could not be opened.",
        "queryFailed" => "SRI did not return a usable result for the query.",
        "extractionStalled" => "The extraction stopped making progress and was released.",
        Interrupted or "shutdown" => "The attempt was interrupted and continues automatically.",
        "credentialsExpired" => "The extraction waited longer than its credentials are kept.",
        "downloadFailed" => "None of the documents could be downloaded.",
        _ => "The extraction could not be completed. See its errors for details."
    };
}
