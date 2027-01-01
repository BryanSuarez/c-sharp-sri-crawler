using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DescagaCompronanteSRI.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace DescagaCompronanteSRI.Tests.ReceivedDocuments;

public class PlaywrightSessionSecurityTests
{
    // Taxpayer credentials are typed into this browser: an impostor site must never load.
    [BrowserFact]
    public async Task Session_RejectsAnUntrustedCertificateBeforeSendingARequest()
    {
        var requests = 0;
        using var certificate = SelfSignedCertificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var impostor = builder.Build();
        impostor.Run(context =>
        {
            Interlocked.Increment(ref requests);
            return context.Response.WriteAsync("<html><body>Impostor</body></html>");
        });
        await impostor.StartAsync();
        var address = impostor.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        await using var session = await PlaywrightSession.CreateAsync();
        var error = await Assert.ThrowsAnyAsync<PlaywrightException>(() => session.Page.GotoAsync(address));

        Assert.Contains("ERR_CERT", error.Message);
        Assert.Equal(0, requests);
    }

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
