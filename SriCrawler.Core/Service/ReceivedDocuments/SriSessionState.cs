using Microsoft.Playwright;

namespace DescagaCompronanteSRI.Services.ReceivedDocuments;

/// <summary>Recognizes that SRI ended the signed-in session instead of answering the request.</summary>
internal static class SriSessionState
{
    private const string Markers = "kc-form-login|ViewExpiredException|<redirect[^>]+openid-connect/auth";

    public static bool IsLost(string body) => System.Text.RegularExpressions.Regex.IsMatch(body, Markers);

    public static async Task<bool> IsLostAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>("""
                expected => location.href.split(/[?#;]/)[0] !== expected || !!document.querySelector('#kc-form-login')
                """, ReceivedDocumentsPage.Url).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { return false; }
    }
}
