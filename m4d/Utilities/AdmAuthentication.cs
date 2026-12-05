using Microsoft.AspNetCore.Authentication;

using Newtonsoft.Json;

using System.Collections.Concurrent;
using System.Runtime.Serialization;
using System.Security.Principal;
using System.Text;

namespace m4d.Utilities;

[DataContract]
public class AccessToken
{
    [DataMember]
    public string access_token { get; set; }

    [DataMember]
    public string token_type { get; set; }

    [DataMember]
    public string scope { get; set; }

    [DataMember]
    public int expires_in { get; set; }

    [DataMember]
    public string refresh_token { get; set; }

    [DataMember]
    public string error { get; set; }

    [DataMember]
    public string error_description { get; set; }

    public virtual TimeSpan ExpiresIn => TimeSpan.FromSeconds(int.Max(0, expires_in - 60));
}

public abstract class CoreAuthentication
{
    protected CoreAuthentication(IConfiguration configuration)
    {
        ClientId = configuration[$"Authentication:{Client}:ClientId"];
        ClientSecret = configuration[$"Authentication:{Client}:ClientSecret"];
    }

    protected abstract string Client { get; }
    public string ClientId { get; }
    public string ClientSecret { get; }
}

public abstract class AdmAuthentication(IConfiguration configuration) : CoreAuthentication(configuration), IDisposable
{
    protected abstract string RequestBody { get; }
    protected virtual string RequestExtra => string.Empty;
    protected abstract string RequestUrl { get; }

    protected Timer AccessTokenRenewer { get; set; }

    protected static readonly ILogger Logger = ApplicationLogging.CreateLogger<AdmAuthentication>();

    public async Task<AccessToken> GetAccessToken()
    {
        if (Token != null)
        {
            return Token;
        }

        Token = await CreateToken();
        Logger.LogInformation($"Creating TokenRenewer (1): {Token.ExpiresIn}");
        AccessTokenRenewer = new Timer(
            OnTokenExpiredCallback, this, Token.ExpiresIn, Timeout.InfiniteTimeSpan);

        return Token;
    }

    public async Task<string> GetAccessString()
    {
        var token = await GetAccessToken();
        return "Bearer " + token.access_token;
    }

    // Runs on a thread-pool timer, where an exception takes down the process. A token with
    // (almost) no time left starts a timer that can fire before the `new Timer(...)` result is
    // stored in AccessTokenRenewer, so the renewer may still be null here.
    protected void OnTokenExpiredCallback(object stateInfo)
    {
        Logger.LogInformation("Disposing Access Token");
        var renewer = AccessTokenRenewer;
        AccessTokenRenewer = null;
        Token = null;
        renewer?.Dispose();
    }

    // Forces the next GetAccessToken() call to fetch a fresh token, for use when the data API
    // (not the token endpoint) rejects a token we believed was still valid - e.g. Spotify
    // returning 401 "access token expired" earlier than our locally-tracked expiry. Cheaper than
    // discarding the whole AdmAuthentication instance since it preserves any RefreshToken.
    public void InvalidateToken()
    {
        Logger.LogInformation("Invalidating Access Token after data-API rejection");
        var renewer = AccessTokenRenewer;
        AccessTokenRenewer = null;
        Token = null;
        renewer?.Dispose();
    }

    protected AccessToken Token { get; set; }

    // Fetches a token from the service's OAuth endpoint. Overridden where the token is signed
    // locally instead (the Apple Music developer token).
    protected virtual async Task<AccessToken> CreateToken()
    {
        Logger.LogInformation("Creating Access Token");

        //Prepare OAuth request 
        using var webRequest = new HttpRequestMessage(HttpMethod.Post, RequestUrl);

        var svcCredentials =
            Convert.ToBase64String(Encoding.ASCII.GetBytes(ClientId + ":" + ClientSecret));
        webRequest.Headers.Add("Authorization", "Basic " + svcCredentials);

        var content = RequestBody + RequestExtra;
        webRequest.Content = new StringContent(content, Encoding.UTF8, "application/x-www-form-urlencoded");

        try
        {
            using var webResponse = await HttpClientHelper.Client.SendAsync(webRequest);
            var result = await webResponse.Content.ReadAsStringAsync();
            var token = JsonConvert.DeserializeObject<AccessToken>(result);
            if (string.IsNullOrWhiteSpace(token?.access_token))
            {
                Logger.LogError(
                    "Failed to create Token: {Error} {Description}", token?.error, token?.error_description);

                if (this is SpotUserAuthentication)
                {
                    // The user's refresh token was rejected (revoked or expired) - this is not
                    // recoverable by retrying, the user must reconnect their Spotify account.
                    throw new SpotifyAuthExpiredException(
                        $"Spotify refresh token rejected: {token?.error} {token?.error_description}");
                }
            }

            var refreshToken = token?.refresh_token;
            if (!string.IsNullOrEmpty(refreshToken) && RefreshToken != refreshToken)
            {
                Logger.LogInformation("Replacing refresh token");
                RefreshToken = refreshToken;
                await PersistRotatedRefreshToken(refreshToken);
            }

            return token;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to create Token");
            throw;
        }
    }

    // Overridden by auth whose refresh token is stored outside the auth cookie (the service
    // account), so a rotated token isn't lost on the next restart
    protected virtual Task OnRefreshTokenRotated(string refreshToken) => Task.CompletedTask;

    private async Task PersistRotatedRefreshToken(string refreshToken)
    {
        try
        {
            await OnRefreshTokenRotated(refreshToken);
        }
        catch (Exception e)
        {
            // The new token is already in use in memory; failing to store it only matters if
            // Spotify has also retired the old one, which shows up as a rejected refresh later
            Logger.LogError(e, "Failed to persist a rotated refresh token");
        }
    }

    protected virtual string GetServiceId(IPrincipal principal)
    {
        throw new NotImplementedException();
    }

    public void Dispose()
    {
        AccessTokenRenewer?.Dispose();
    }

    // Preflight check only (e.g. deciding whether to show the "connect Spotify" UI) - a dead
    // refresh token is reported as "no access" rather than propagated, since no API call is
    // being made here.
    public static async Task<bool> HasAccess(IConfiguration configuration,
        ServiceType serviceType, IPrincipal principal = null,
        AuthenticateResult authResult = null)
    {
        var (hasAccess, _) = await CheckAccess(configuration, serviceType, principal, authResult);
        return hasAccess;
    }

    // Same preflight check as HasAccess, but also reports whether the "no access" outcome was
    // specifically caused by Spotify rejecting a refresh (WasRejected) rather than the user
    // simply never having done the Spotify OAuth handshake this session - callers that want to
    // show a distinct "your connection expired, please reconnect" message need this distinction;
    // HasAccess alone can't provide it without a second (redundant) network round-trip.
    public static async Task<(bool HasAccess, bool WasRejected)> CheckAccess(IConfiguration configuration,
        ServiceType serviceType, IPrincipal principal = null,
        AuthenticateResult authResult = null)
    {
        try
        {
            var service = await SetupService(configuration, serviceType, principal, authResult);
            return (service is SpotUserAuthentication, false);
        }
        catch (SpotifyAuthExpiredException e)
        {
            await OnRejected(principal, e);
            return (false, true);
        }
    }

    public static async Task<string> GetServiceAuthorization(IConfiguration configuration,
        ServiceType serviceType, IPrincipal principal = null,
        AuthenticateResult authResult = null)
    {
        try
        {
            var service = await SetupService(configuration, serviceType, principal, authResult);
            return service == null ? null : await service.GetAccessString();
        }
        catch (SpotifyAuthExpiredException e)
        {
            // Evict so a subsequent reconnect (fresh tokens in the auth cookie) isn't
            // masked by the now-permanently-broken cached instance.
            await OnRejected(principal, e);
            throw;
        }
    }

    // Called by MusicServiceManager when a data-API call comes back 401 with a token that was
    // valid by our own bookkeeping - resolves to the same cached instance that produced the
    // rejected token (app-level singleton or per-user cache entry) and forces it to refresh on
    // the next GetAccessToken() call, rather than rethrowing until the internal expiry Timer
    // eventually catches up.
    public static async Task InvalidateServiceAuthorization(IConfiguration configuration,
        ServiceType serviceType, IPrincipal principal = null)
    {
        var service = await SetupService(configuration, serviceType, principal, null);
        service?.InvalidateToken();
    }

    private static async Task OnRejected(IPrincipal principal, SpotifyAuthExpiredException e)
    {
        if (principal is ServiceAccountPrincipal serviceAccount)
        {
            ClearServiceAccount(serviceAccount.Service);
            await serviceAccount.Store.MarkInvalid(serviceAccount.Service, e.Message);
            return;
        }

        EvictUser(principal);
    }

    private static void EvictUser(IPrincipal principal)
    {
        var userName = principal?.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(userName))
        {
            s_users.TryRemove(userName, out _);
        }
    }

    private static async Task<AdmAuthentication> SetupService(IConfiguration configuration,
        ServiceType serviceType, IPrincipal principal = null,
        AuthenticateResult authResult = null)
    {
        AdmAuthentication auth = null;

        // Apple Music has only the app-level developer token (no user tokens yet), so this comes
        // before the per-user cache, whose entries are Spotify tokens. Unconfigured means no token.
        if (serviceType == ServiceType.ITunes)
        {
            return AppleMusicAuthentication.IsConfigured(configuration)
                ? s_appleMusic ??= new AppleMusicAuthentication(configuration)
                : null;
        }

        if (principal is ServiceAccountPrincipal serviceAccount)
        {
            return await SetupServiceAccount(configuration, serviceAccount);
        }

        if (principal != null && principal.Identity.IsAuthenticated &&
            !string.IsNullOrWhiteSpace(principal.Identity.Name))
        {
            var userName = principal.Identity.Name;
            if (s_users.TryGetValue(userName, out auth))
            {
                return auth;
            }

            if (authResult?.Properties != null)
            {
                auth = await TryCreate(configuration, serviceType, authResult);
                if (auth != null)
                {
                    s_users[userName] = auth;
                    return auth;
                }
            }
        }

        switch (serviceType)
        {
            case ServiceType.Spotify:
                auth = s_spotify ??= new SpotAuthentication(configuration);
                break;
        }

        return auth;
    }

    // The service account never falls back to the app token: a write made with the app token
    // fails, so a missing or invalid connection is reported the same way as a rejected refresh
    private static async Task<AdmAuthentication> SetupServiceAccount(IConfiguration configuration,
        ServiceAccountPrincipal principal)
    {
        if (s_serviceAccounts.TryGetValue(principal.Service, out var auth))
        {
            return auth;
        }

        if (principal.Service != ServiceType.Spotify)
        {
            throw new NotImplementedException(
                $"Haven't implemented a service account for {principal.Service}");
        }

        var refreshToken = await principal.Store.GetRefreshToken(principal.Service)
            ?? throw new SpotifyAuthExpiredException(
                "The Spotify service account isn't connected; connect it from /Admin/SpotifyServiceAccount");

        auth = new SpotServiceAccountAuthentication(configuration, principal.Store)
        {
            RefreshToken = refreshToken
        };
        return s_serviceAccounts.GetOrAdd(principal.Service, auth);
    }

    public static void ClearServiceAccount(ServiceType serviceType)
    {
        if (s_serviceAccounts.TryRemove(serviceType, out var auth))
        {
            auth.Dispose();
        }
    }

    public static async Task<AdmAuthentication> TryCreate(IConfiguration configuration,
        ServiceType serviceType, AuthenticateResult authResult)
    {
        if (authResult == null || authResult.Properties == null)
        {
            Logger.LogWarning("Attempting to create auth without authResult.Properties");
            return null;
        }
        var accessToken = authResult.Properties.GetTokenValue("access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            // The usual case: a user who signed in with email or Google, not Spotify, so the
            // auth cookie has no Spotify token and the caller falls back to the app-level token.
            Logger.LogDebug("No {ServiceType} access token in the sign-in; using the app-level token",
                serviceType);
            return null;
        }

        var now = DateTime.Now;
        var expiresAt = authResult.Properties.GetTokenValue("expires_at");
        var expiresIn = DateTime.Parse(expiresAt) - now;
        AdmAuthentication auth;

        var refreshToken = authResult.Properties.GetTokenValue("refresh_token");

        if (refreshToken == null)
        {
            Logger.LogWarning("Failed to fetch a refresh token");
            return null;
        }

        if (serviceType == ServiceType.Spotify)
        {
            Logger.LogInformation("Creating Spotify User Token");
            auth = new SpotUserAuthentication(configuration)
            {
                RefreshToken = refreshToken
            };
        }
        else
        {
            Logger.LogInformation($"Haven't implemented creating user token for {serviceType}");
            return null;
        }

        if (expiresIn.TotalSeconds < 0)
        {
            Logger.LogWarning("Refresh token expired during create");
            _ = await auth.GetAccessToken();
        }
        else
        {
            auth.Token = new AccessToken
            {
                access_token = accessToken,
                expires_in = (int)expiresIn.TotalSeconds
            };

            Logger.LogInformation($"Creating TokenRenewer (2): {expiresIn}");
            auth.AccessTokenRenewer =
                new Timer(auth.OnTokenExpiredCallback, auth, expiresIn, Timeout.InfiniteTimeSpan);
        }

        return auth;
    }

    public static void Clear()
    {
        s_spotify = null;
        s_appleMusic = null;
        s_users.Clear();
        s_serviceAccounts.Clear();
    }

    protected string RefreshToken;

    private static AdmAuthentication s_spotify;
    private static AdmAuthentication s_appleMusic;

    // ConcurrentDictionary: SetupService/EvictUser/Clear are all hit concurrently by different
    // requests, and a plain Dictionary isn't safe for concurrent read/write.
    private static readonly ConcurrentDictionary<string, AdmAuthentication> s_users = new();

    private static readonly ConcurrentDictionary<ServiceType, AdmAuthentication> s_serviceAccounts = new();
}
