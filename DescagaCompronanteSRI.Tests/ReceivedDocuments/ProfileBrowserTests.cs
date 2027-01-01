using DescagaCompronanteSRI.Helpers;
using DescagaCompronanteSRI.Services;

namespace DescagaCompronanteSRI.Tests.ReceivedDocuments;

public class ProfileBrowserTests
{
    [BrowserTheory]
    [InlineData("<label class=\"titulo-campo porciento nombre-contribuyente\"> EMPRESA   DE PRUEBA S.A. </label>", "EMPRESA DE PRUEBA S.A.", 1)]
    [InlineData("<span id=\"id_nombre_razon_social\">EMPRESA DE PRUEBA S.A.</span>", "EMPRESA DE PRUEBA S.A.", 1)]
    [InlineData("<label class=\"nombre-contribuyente\"></label>", "", 2)]
    public async Task Login_WaitsForTheBusinessNameThatThePageRendersLater(string name, string expected, int visits)
    {
        var profileVisits = 0;
        await using var session = await PlaywrightSession.CreateAsync();
        await session.Page.RouteAsync("**/*", async route =>
        {
            var profile = route.Request.Url.Contains("/contribuyente/perfil", StringComparison.Ordinal) && !route.Request.Url.Contains("/auth/", StringComparison.Ordinal);
            if (profile) profileVisits++;
            await route.FulfillAsync(new() { ContentType = "text/html", Body = profile
                ? $"<html><body><nav id='sri-menu'>Menu</nav><main></main><script>setTimeout(() => document.querySelector('main').innerHTML = `{name}`, 900)</script></body></html>"
                : "<html><body><input id='usuario'><input id='password'><button id='kc-login' onclick=\"location.href='https://srienlinea.sri.gob.ec/sri-en-linea/contribuyente/perfil'\">Entrar</button></body></html>" });
        });
        var result = await new SriLoginService().LoginAsync(session, "1790012345001", "fixture-only", null);
        Assert.NotNull(result);
        Assert.Equal(expected, result.BusinessName); Assert.Equal(visits, profileVisits);
    }
}
