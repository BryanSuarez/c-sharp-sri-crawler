using System.Diagnostics;
using DescagaCompronanteSRI.Contracts;
using DescagaCompronanteSRI.Helpers;
using DescagaCompronanteSRI.Models.Dtos;
using DescagaCompronanteSRI.Models.Enums;
using DescagaCompronanteSRI.Models.Extraction;
using DescagaCompronanteSRI.Services;
using DescagaCompronanteSRI.Services.ReceivedDocuments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace DescagaCompronanteSRI.Tests.ReceivedDocuments;

public class PortalInterruptionBrowserTests
{
    private const string LoginPage = "<html><body><form id=\"kc-form-login\"><input id=\"usuario\"></form></body></html>";
    private static readonly ReceivedDocumentReference Document = new(new ReceivedDocumentMetadata { AuthorizationNumber = new string('1', 49) }, "frmPrincipal:0:lnkXml", "frmPrincipal:0:lnkPdf", "detail");

    [BrowserFact]
    public async Task CaptchaRejection_HasItsOwnCodeAfterTheBoundedAttempts()
    {
        await using var portal = await Portal.OpenAsync(_ => "captcha");
        var result = await portal.QueryAsync();
        Assert.Equal(ExtractionErrorCode.CaptchaRejected, result.Error!.Code);
        Assert.Equal(SriRetryPolicy.QueryAttempts, portal.Queries);
    }

    [BrowserFact]
    public async Task CaptchaRejectedOnce_IsStillAcceptedOnTheNextAttempt()
    {
        await using var portal = await Portal.OpenAsync(number => number == 1 ? "captcha" : "empty");
        var result = await portal.QueryAsync();
        Assert.True(result.IsSuccess, result.Error?.Message); Assert.True(result.Value!.IsEmptyConfirmed); Assert.Equal(2, portal.Queries);
    }

    [BrowserTheory]
    [InlineData("<partial-response><error><error-name>class javax.faces.application.ViewExpiredException</error-name></error></partial-response>")]
    [InlineData("<partial-response><redirect url=\"https://srienlinea.sri.gob.ec/auth/realms/Internet/protocol/openid-connect/auth?x=1\"></redirect></partial-response>")]
    [InlineData(LoginPage)]
    public async Task ExpiredSessionDuringTheQuery_IsRecognizedWithoutRepeatingIt(string response)
    {
        await using var portal = await Portal.OpenAsync(_ => response);
        var timer = Stopwatch.StartNew();
        var result = await portal.QueryAsync();
        Assert.Equal(ExtractionErrorCode.SessionExpired, result.Error!.Code);
        Assert.Equal(1, portal.Queries); Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8));
    }

    [BrowserFact]
    public async Task ExpiredSessionDuringAnXmlDownload_IsNotMistakenForAnInvalidDocument()
    {
        await using var portal = await Portal.OpenAsync(_ => "empty");
        portal.Download = route => route.FulfillAsync(new() { ContentType = "text/html", Body = LoginPage });
        var result = await Xml(TimeSpan.FromSeconds(5)).DownloadAsync(portal, Document, TestContext.Current.CancellationToken);
        Assert.Equal(ExtractionErrorCode.SessionExpired, result.Error!.Code); Assert.Equal(1, portal.Downloads);
    }

    [BrowserFact]
    public async Task XmlDownloadThatNeverAnswers_EndsWithinItsLimit()
    {
        await using var portal = await Portal.OpenAsync(_ => "empty");
        portal.Download = _ => Task.CompletedTask;
        var timer = Stopwatch.StartNew();
        var result = await Xml(TimeSpan.FromSeconds(1)).DownloadAsync(portal, Document, TestContext.Current.CancellationToken);
        Assert.Equal(ExtractionErrorCode.DownloadFailed, result.Error!.Code);
        Assert.Equal(SriRetryPolicy.DownloadAttempts, portal.Downloads); Assert.True(timer.Elapsed < TimeSpan.FromSeconds(25));
    }

    [BrowserFact]
    public async Task ExpiredSessionDuringAPdfDownload_IsRecognizedOnTheFirstAttempt()
    {
        await using var portal = await Portal.OpenAsync(_ => "empty");
        portal.Download = route => route.FulfillAsync(new() { ContentType = "text/html", Body = LoginPage });
        var result = await Pdf(TimeSpan.FromSeconds(2)).DownloadAsync(portal, Document, TestContext.Current.CancellationToken);
        Assert.Equal(ExtractionErrorCode.SessionExpired, result.Error!.Code); Assert.Equal(1, portal.Downloads);
    }

    [BrowserFact]
    public async Task PdfThatSriDoesNotDeliver_IsAnOrdinaryFailureWhileTheSessionIsAlive()
    {
        await using var portal = await Portal.OpenAsync(_ => "empty");
        portal.Download = route => route.FulfillAsync(new() { Status = 204 });
        var result = await Pdf(TimeSpan.FromSeconds(1)).DownloadAsync(portal, Document, TestContext.Current.CancellationToken);
        Assert.Equal(ExtractionErrorCode.DownloadFailed, result.Error!.Code); Assert.Equal(SriRetryPolicy.DownloadAttempts, portal.Downloads);
    }

    [Theory]
    [InlineData("Usuario o contraseña incorrectos", ExtractionErrorCode.CredentialsRejected)]
    [InlineData("Invalid username or password.", ExtractionErrorCode.CredentialsRejected)]
    [InlineData("Su clave se encuentra bloqueada", ExtractionErrorCode.AccountLocked)]
    [InlineData("Intente más tarde", ExtractionErrorCode.LoginFailed)]
    public void LoginFeedback_IsClassified(string text, ExtractionErrorCode expected) => Assert.Equal(expected, SriLoginService.ClassifyFeedback(text));

    private static XmlDocumentDownloadStrategy Xml(TimeSpan limit) => new(NullLogger<XmlDocumentDownloadStrategy>.Instance, timeout: limit);
    private static PdfDocumentDownloadStrategy Pdf(TimeSpan limit) => new(NullLogger<PdfDocumentDownloadStrategy>.Instance, timeout: limit);

    /// <summary>A local page with the controls of the SRI query. Nothing leaves this computer.</summary>
    private sealed class Portal(PlaywrightSession browser) : IReceivedDocumentsSession
    {
        private readonly ReceivedDocumentsPage page = new(NullLogger<ReceivedDocumentsPage>.Instance, Options.Create(new ReceivedDocumentsPaginationOptions
        { TransitionTimeoutMilliseconds = 3000, RetryDelayMilliseconds = 20, CaptchaRetryDelayMilliseconds = 50 }));
        public int Queries { get; private set; }
        public int Downloads { get; private set; }
        public Func<IRoute, Task> Download { get; set; } = route => route.AbortAsync();
        public IPage Page => browser.Page;

        public static async Task<Portal> OpenAsync(Func<int, string> answer)
        {
            var portal = new Portal(await PlaywrightSession.CreateAsync());
            await portal.Page.RouteAsync("**/*", async route =>
            {
                if (route.Request.Method != "POST") { await route.FulfillAsync(new() { ContentType = "text/html", Body = Html }); return; }
                if ((route.Request.PostData ?? "").Contains("javax.faces.source", StringComparison.Ordinal))
                { await route.FulfillAsync(new() { ContentType = "text/xml", Body = answer(++portal.Queries) }); return; }
                portal.Downloads++; await portal.Download(route);
            });
            Assert.True(await portal.page.OpenAsync(portal));
            return portal;
        }
        public Task<OperationResult<ReceivedDocumentsPageSnapshot>> QueryAsync() => page.QueryAsync(this, ReceivedDocumentsServiceTests.Query());
        public Task<SriUserProfile?> LoginAsync(ReceivedDocumentsQuery query) => throw new NotSupportedException();
        public Task<string> GetPortalBodyAsync() => Task.FromResult("");
        public Task SubmitPortalFormAsync(string body) => Task.CompletedTask;
        public Task CloseModalAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => browser.DisposeAsync();

        private const string Html = """
            <html><body><div id="messages"></div><form id="frmPrincipal" method="post">
            <input name="javax.faces.ViewState" value="012345678901234567890123456789"/>
            <select id="frmPrincipal:ano"><option value="2026">2026</option></select><select id="frmPrincipal:mes"><option value="6">6</option></select>
            <select id="frmPrincipal:dia"><option value="0">All</option></select><select id="frmPrincipal:cmbTipoComprobante"><option value="1">Invoice</option></select>
            <button id="frmPrincipal:btnBuscar" type="button">Consultar</button>
            <table id="frmPrincipal:tablaCompRecibidos"><tbody id="frmPrincipal:tablaCompRecibidos_data"></tbody></table></form><script>
            const warn = text => document.getElementById('messages').innerHTML = `<div class="ui-messages-warn"><span class="ui-messages-warn-summary">${text}</span></div>`;
            document.getElementById('frmPrincipal:btnBuscar').onclick = async () => {
                const body = new URLSearchParams({ 'javax.faces.source': 'frmPrincipal:btnBuscar' });
                const text = await (await fetch(location.href, { method: 'POST', body })).text();
                if (text === 'captcha') warn('Captcha incorrecta');
                if (text === 'empty') warn('No existen datos para los parámetros ingresados');
            };
            window.mojarra = { jsfcljs: (form, parameters) => {
                for (const [name, value] of Object.entries(parameters)) { const i = document.createElement('input'); i.type = 'hidden'; i.name = name; i.value = value; form.appendChild(i); }
                form.submit();
            }};
            </script></body></html>
            """;
    }
}

public sealed class BrowserTheoryAttribute : TheoryAttribute
{
    public BrowserTheoryAttribute([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1) : base(sourceFilePath, sourceLineNumber)
    {
        if (Environment.GetEnvironmentVariable("SRI_BROWSER_TESTS") != "1")
            Skip = "Set SRI_BROWSER_TESTS=1 to run the local Chrome fixture (no SRI access).";
    }
}
