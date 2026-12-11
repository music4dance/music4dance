using m4d.Areas.Identity.Pages.Account;

namespace m4d.Tests.Identity;

[TestClass]
public class ExternalLoginModelTests
{
    [TestMethod]
    public void Input_IsSetBeforeAnyHandlerRuns()
    {
        // Production 2026-12-10: a Facebook sign-up whose account shared no email reached the
        // registration view with Input still null, and ExternalLogin.cshtml threw reading
        // Input.Email (three 500s for the same person)
#pragma warning disable CS8625 // The handlers aren't run, so the dependencies aren't used
        var model = new ExternalLoginModel(null, null, null, null, null, null, null);
#pragma warning restore CS8625

        Assert.IsNotNull(model.Input);
        Assert.IsNull(model.Input.Email);
    }
}
