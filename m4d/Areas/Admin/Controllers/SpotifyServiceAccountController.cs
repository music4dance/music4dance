using m4d.Configuration;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;

using m4dModels;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.Security.Claims;

namespace m4d.Areas.Admin.Controllers;

/// <summary>
/// The connection that lets the scheduled UpdateBatch?type=SpotifyFromSearch runs write to the
/// music4dance Spotify account's playlists (architecture/music-services/spotify-playlist-automation.md).
/// </summary>
public class SpotifyServiceAccountController(
    DanceMusicContext context, UserManager<ApplicationUser> userManager,
    ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
    IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backgroundTaskQueue,
    IFeatureManagerSnapshot featureManager, ILogger<SpotifyServiceAccountController> logger,
    ServiceHealthManager serviceHealth)
    : AdminControllerBase(context, userManager, searchService, danceStatsManager, configuration,
        fileProvider, backgroundTaskQueue, featureManager, logger, serviceHealth)
{
    //
    // GET: /Admin/SpotifyServiceAccount
    public async Task<ActionResult> Index(
        [FromServices] IServiceAccountTokenStore store, string message = null)
    {
        ViewBag.Message = message;
        return View(await store.Get(ServiceType.Spotify));
    }

    //
    // GET: /Admin/SpotifyServiceAccount/Connect
    // Runs the normal Spotify OAuth handshake, but returns to Callback instead of signing in, so
    // the admin's own site login doesn't change. Spotify shows its account dialog so the admin
    // can sign in to Spotify as the music4dance account.
    public ActionResult Connect()
    {
        var properties = new AuthenticationProperties
        {
            RedirectUri = Url.Action(nameof(Callback))
        };
        properties.Items[AuthenticationBuilderExtensions.ServiceAccountItem] = "true";
        return Challenge(properties, AspNet.Security.OAuth.Spotify.SpotifyAuthenticationDefaults.AuthenticationScheme);
    }

    //
    // GET: /Admin/SpotifyServiceAccount/Callback
    public async Task<ActionResult> Callback([FromServices] IServiceAccountTokenStore store)
    {
        // The Spotify handler signs the result in to the external cookie; take it and clear it
        var result = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

        var refreshToken = result.Properties?.GetTokenValue("refresh_token");
        if (!result.Succeeded ||
            result.Properties?.Items.ContainsKey(AuthenticationBuilderExtensions.ServiceAccountItem) != true ||
            string.IsNullOrEmpty(refreshToken))
        {
            Logger.LogWarning("Spotify service account connection failed: {Failure}", result.Failure?.Message);
            return RedirectToAction(nameof(Index),
                new { message = "Spotify didn't return a usable connection; nothing was changed." });
        }

        var accountId = result.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var accountName = result.Principal.FindFirstValue(ClaimTypes.Name);
        _ = result.Properties.Items.TryGetValue(
            AuthenticationBuilderExtensions.GrantedScopesItem, out var scopes);

        await store.Connect(ServiceType.Spotify, refreshToken, accountId, accountName, scopes, UserName);

        return RedirectToAction(nameof(Index),
            new { message = $"Connected the Spotify account {accountName} ({accountId})." });
    }
}
