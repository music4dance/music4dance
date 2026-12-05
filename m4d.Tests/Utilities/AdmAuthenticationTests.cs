using System.Security.Claims;

using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace m4d.Tests.Utilities;

[TestClass]
public class AdmAuthenticationTests
{
    private sealed class TestAuthentication() : SpotAuthentication(new ConfigurationBuilder().Build())
    {
        public void Expire() => OnTokenExpiredCallback(this);
    }

    [TestMethod]
    public void OnTokenExpired_BeforeTheRenewerIsStored_DoesNotThrow()
    {
        // CI 2026-11-24: a token with no time left fired its timer before `new Timer(...)` was
        // assigned to AccessTokenRenewer; the NullReferenceException on the timer thread
        // crashed the test host.
        using var auth = new TestAuthentication();

        auth.Expire();
    }

    [TestMethod]
    public async Task TryCreate_WithoutAnAccessToken_ReturnsNull()
    {
        // A user who signed in with email or Google has no Spotify token in the sign-in;
        // the caller falls back to the app-level token (2026-12-04 log triage).
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("Identity.Application")),
            new AuthenticationProperties(), "Identity.Application");

        var auth = await AdmAuthentication.TryCreate(new ConfigurationBuilder().Build(),
            ServiceType.Spotify, AuthenticateResult.Success(ticket));

        Assert.IsNull(auth);
    }
}
