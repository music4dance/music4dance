using Azure.Core;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;

using m4d.Areas.Identity;
using m4d.PublicApi;
using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.Utilities;
using m4d.ViewModels;

using m4dApi;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.AzureAppServices;
using Microsoft.FeatureManagement;
using Microsoft.Data.SqlClient;

using Newtonsoft.Json.Serialization;
using System.Reflection;
using Vite.AspNetCore;

using AzureSearchExtensions = Microsoft.Extensions.Azure.SearchClientBuilderExtensions;

namespace m4d.Configuration;

/// <summary>
/// Controls which parts of the shared composition root a host configures itself vs. leaves for
/// the caller to replace. The no-external-service m4d.Sandbox host (see
/// architecture/dev-testing/contributor-test-environments.md) is the only caller that sets these to
/// false - it registers its own in-memory DanceMusicContext and LocalSearchServiceManager/
/// LocalDanceStatsFileManager afterward instead.
/// </summary>
public record M4dApplicationOptions
{
    /// <summary>
    /// When false, skips the UseSqlServer DbContext registration/migration and the
    /// post-migration seed-data call in UseM4dPipeline - the caller owns DbContext
    /// registration and seeding entirely.
    /// </summary>
    public bool ConfigureDatabase { get; init; } = true;

    /// <summary>
    /// When false, skips the Azure Search client wiring and the ISearchServiceManager /
    /// IDanceStatsManager singleton registrations - the caller supplies its own.
    /// </summary>
    public bool ConfigureSearch { get; init; } = true;
}

/// <summary>
/// The shared m4d composition root, factored out of Program.cs so both the real app and the
/// no-external-service m4d.Sandbox host (architecture/dev-testing/contributor-test-environments.md,
/// L1b) can build on the same DI wiring and middleware pipeline instead of maintaining two copies.
/// Ported mechanically from the original single-file Program.cs - preserve behavior over
/// restructuring when editing this file, since it's the production startup path.
/// </summary>
public static class M4dApplicationExtensions
{
    public static WebApplicationBuilder AddM4dApplication(
        this WebApplicationBuilder builder,
        string connectionString,
        M4dApplicationOptions appOptions = null)
    {
        appOptions ??= new M4dApplicationOptions();

        var startupTimer = System.Diagnostics.Stopwatch.StartNew();

        var services = builder.Services;
        var environment = builder.Environment;
        var configuration = builder.Configuration;

        Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] Configuring logging");

        AddM4dLogging(builder.Logging);

        // Log level filters should be set via configuration (see appsettings.json / appsettings.Production.json)

        Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] Environment: {environment.EnvironmentName}");

        // Determine if running in development
        var isDevelopment = environment.IsDevelopment();
        _ = configuration.UseVite();

        // Configure Kestrel for Azure Linux deployments (both self-contained and framework-dependent)
        // Note: SELF_CONTAINED_DEPLOYMENT is automatically set by the deployment pipeline
        // based on the deploymentMode parameter (self-contained vs framework-dependent)
        var isSelfContained = configuration.GetValue<bool>("SELF_CONTAINED_DEPLOYMENT");
        Console.WriteLine($"SELF_CONTAINED_DEPLOYMENT flag: {isSelfContained}");

        services.AddHttpLogging(o => { });
        builder.Services.AddFeatureManagement();

        // Initialize ServiceHealthManager early to track service registration health
        var serviceHealthLogger = LoggerFactory.Create(builder => builder.AddConsole())
            .CreateLogger<ServiceHealthManager>();
        var serviceHealth = new ServiceHealthManager(serviceHealthLogger);
        services.AddSingleton(serviceHealth);
        Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] ServiceHealthManager initialized");
        Console.WriteLine("Note: Email notifications will be initialized only if startup failures are detected");

        // Create optimized DefaultAzureCredential once for reuse across all Azure services
        // Excludes slower credential types (VisualStudio, AzureCLI, AzurePowerShell) for faster startup
        TokenCredential azureCredential;
        if (!isDevelopment)
        {
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [Azure] Creating DefaultAzureCredential with optimized chain...");
            azureCredential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                ExcludeVisualStudioCredential = true,
                ExcludeVisualStudioCodeCredential = true,
                ExcludeAzureCliCredential = true,
                ExcludeAzurePowerShellCredential = true,
                ExcludeInteractiveBrowserCredential = true
                // Only try ManagedIdentityCredential and EnvironmentCredential in Azure
            });
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [Azure] DefaultAzureCredential created successfully (optimized)");
        }
        else if (!string.IsNullOrEmpty(configuration["AZURE_TENANT_ID"]) &&
                 !string.IsNullOrEmpty(configuration["AZURE_CLIENT_ID"]) &&
                 !string.IsNullOrEmpty(configuration["AZURE_CLIENT_SECRET"]))
        {
            // Development mode with a service principal: EnvironmentCredential only reads real environment
            // variables, so read the same AZURE_* keys from configuration to also allow them in user secrets
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [Azure] Creating ClientSecretCredential from AZURE_* configuration for development...");
            azureCredential = new ClientSecretCredential(
                configuration["AZURE_TENANT_ID"],
                configuration["AZURE_CLIENT_ID"],
                configuration["AZURE_CLIENT_SECRET"]);
        }
        else
        {
            // Development mode: Use full credential chain for local authentication
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [Azure] Creating DefaultAzureCredential with full chain for development...");
            azureCredential = new DefaultAzureCredential();
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [Azure] DefaultAzureCredential created (will try: VS Code, Azure CLI, Azure PowerShell, etc.)");
        }

        // Log each new token and any slow token call, to test whether the ~13-hourly Search stalls
        // are a managed-identity token refresh (see TimedTokenCredential)
        azureCredential = new TimedTokenCredential(azureCredential);

        if (!isDevelopment)
        {
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] Production environment detected. Deployment mode: {(isSelfContained ? "self-contained" : "framework-dependent")}");

            var appConfigEndpoint = configuration["AppConfig:Endpoint"];

            // See AppConfigurationStartup: the load blocks startup for at most 100s, and a failed
            // load recovers in place in the background.
            if (!string.IsNullOrEmpty(appConfigEndpoint))
            {
                Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] [AppConfig] Endpoint configured: {appConfigEndpoint}");
                _ = configuration.AddM4dAppConfiguration(
                    services, new Uri(appConfigEndpoint), azureCredential!,
                    environment.EnvironmentName, serviceHealth);
            }
            else
            {
                serviceHealth.MarkUnavailable("AppConfiguration", "Endpoint not configured");
                Console.WriteLine("[AppConfig] Not configured - using local configuration only");
            }
        }

        // App request log: one line per request with the visitor's IP (App Service's own HTTP log
        // only sees Cloudflare's), via the built-in W3C logger, copied hourly to blob storage when
        // RequestLog:UploadContainer is set. Off unless RequestLog:Enabled.
        services.AddM4dRequestLog(configuration, azureCredential);

        // App log (LogFiles/Application/diagnostics-*.txt, Warning and above): copied hourly to
        // blob storage when AppLog:UploadContainer is set, so it outlives the file logger's
        // retention on /home.
        services.AddM4dAppLogUpload(configuration, azureCredential);

        // Usage log: new rows copied nightly to blob storage when UsageLog:ExportContainer is set
        // (production), for the local Pull usage from production and the archive.
        services.AddM4dUsageLogExport(configuration, azureCredential);

        // Manual-testing escape hatch: write the Azure Search Properties field uncompressed.
        // Reads always handle both formats (see SongPropertyCompression.IsCompressed), so this only
        // affects what gets written going forward. Default on; flip off via a launch profile
        // (FeatureManagement__SongPropertyCompression=false) to compare against pre-compression behavior.
        m4dModels.SongPropertyCompression.Enabled =
            configuration.GetValue($"FeatureManagement:{FeatureFlags.SongPropertyCompression}", true);
        Console.WriteLine($"[Config] SongPropertyCompression.Enabled = {m4dModels.SongPropertyCompression.Enabled}");

        if (appOptions.ConfigureSearch)
        {
            // Dynamically add all configuration sections with an "indexname" field
            var indexSections = configuration.GetChildren()
                .Where(s => s.GetChildren().Any(child => child.Key.Equals("indexname", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            Console.WriteLine($"[{startupTimer.Elapsed.TotalSeconds:F2}s] Found {indexSections.Count} search index configuration sections");

            Console.WriteLine("[Search] Configuring Azure Search with managed identity");
            try
            {
                // Fast registration - skip validation, Azure SDK will handle invalid endpoints
                Console.WriteLine($"[Search] Registering {indexSections.Count} search index clients (fast startup mode)");

                // One breaker per Search service, shared by its query clients since they share its
                // capacity. The SearchIndexClient (schema reads, index create/delete) has none and
                // keeps the SDK's retries
                services.AddSingleton<SearchCircuitBreakers>();
                var breakerNames = SearchCircuitBreakers.AssignServiceNames(
                    indexSections.Select(s => (s.Key, s["endpoint"])));
                Action<ClientOptions, IServiceProvider> AddSearchCircuitBreaker(string sectionKey) =>
                    (options, provider) => options.AddPolicy(
                        provider.GetRequiredService<SearchCircuitBreakers>().For(breakerNames[sectionKey]),
                        HttpPipelinePosition.PerRetry);

                services.AddAzureClients(clientBuilder =>
                {
                    Console.WriteLine("[Search] Using shared DefaultAzureCredential");
                    _ = clientBuilder.UseCredential(azureCredential!);

                    foreach (var section in indexSections)
                    {
                        var endpoint = section["endpoint"];
                        Console.WriteLine($"[Search] Registering: {section.Key} -> {endpoint}");
                        _ = AzureSearchExtensions.AddSearchClient(clientBuilder, section).WithName(section.Key)
                            .ConfigureOptions(AddSearchCircuitBreaker(section.Key));
                    }

                    // Add a single SearchIndexClient named "SongIndex"
                    var songIndexSections = indexSections
                        .Where(s => s.Key.StartsWith("SongIndex", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (songIndexSections.Any())
                    {
                        var firstSongIndexSection = songIndexSections.First();
                        var endpoint = firstSongIndexSection["endpoint"];

                        Console.WriteLine($"[Search] Registering SearchIndexClient: SongIndex -> {endpoint}");
                        _ = AzureSearchExtensions.AddSearchIndexClient(clientBuilder, firstSongIndexSection).WithName("SongIndex");
                    }
                    Console.WriteLine("[Search] All search clients registered");
                });
                // NOTE: Don't mark SearchService as healthy here - we can't validate credentials until first use
                // The service will be marked unavailable automatically on first error, then all subsequent requests fail fast
                Console.WriteLine("[Search] ✓ Clients registered (connections will be lazy-loaded, health checked on first use)");
            }
            catch (Exception ex)
            {
                serviceHealth.MarkUnavailable("SearchService", $"{ex.GetType().Name}: {ex.Message}");
                Console.WriteLine($"ERROR configuring Azure Search: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("WARNING: Continuing without Azure Search - search features will be unavailable");

                // Register null/fallback clients to prevent dependency injection failures
                // This allows the app to start even if search service configuration is invalid
                services.AddSingleton<IAzureClientFactory<SearchClient>>(sp =>
                {
                    return new NullSearchClientFactory();
                });
                services.AddSingleton<IAzureClientFactory<SearchIndexClient>>(sp =>
                {
                    return new NullSearchIndexClientFactory();
                });
                Console.WriteLine("Registered fallback search client factories");
            }
        }

        if (appOptions.ConfigureDatabase)
        {
            Console.WriteLine("Configuring SQL Server database context");
            if (string.IsNullOrEmpty(connectionString))
            {
                serviceHealth.MarkUnavailable("Database", "Connection string not configured");
                Console.WriteLine("WARNING: Database unavailable - no connection string configured");
                Console.WriteLine("App will continue without database - using cached/static content where available");

                // Register a placeholder DbContext to prevent dependency injection failures
                services.AddDbContext<DanceMusicContext>(options =>
                    options.UseSqlServer("Server=(placeholder);Database=placeholder;", sqlOptions =>
                        sqlOptions.EnableRetryOnFailure(maxRetryCount: 0)));
            }
            else
            {
                try
                {
                    services.AddDbContext<DanceMusicContext>((sp, options) =>
                    {
                        // Re-read the connection string from IConfiguration on every context
                        // resolution so that mid-run appsettings changes (e.g. the database
                        // recovery scenario where the connection string is updated while the
                        // app is running) are picked up by new scoped contexts automatically.
                        var cfg = sp.GetRequiredService<IConfiguration>();
                        var liveConnStr = cfg["AZURE_SQL_CONNECTIONSTRING"]
                            ?? (cfg.GetValue<bool>("PROD_DB") ? cfg["ProdConnectionString"] : null)
                            ?? (cfg.GetValue<bool>("TEST_DB") ? cfg["TestConnectionString"] : null)
                            ?? cfg.GetConnectionString("DanceMusicContextConnection");
                        options.UseSqlServer(liveConnStr, sqlOptions =>
                        {
                            sqlOptions.EnableRetryOnFailure(
                                maxRetryCount: 5,
                                maxRetryDelay: TimeSpan.FromSeconds(30),
                                errorNumbersToAdd: null);
                            // Set command timeout to 60 seconds to handle Azure SQL cold starts
                            // Default is 30s which can timeout when database is warming up
                            sqlOptions.CommandTimeout(60);
                        });
                    });
                    // Note: Database health is marked healthy after migrations run synchronously
                    // later in startup (or after the first successful FixupStats DB access).
                    // It is intentionally not marked healthy here at registration time.
                    Console.WriteLine("Database context configured successfully (CommandTimeout: 60s, health pending connection)");
                }
                catch (Exception ex)
                {
                    serviceHealth.MarkUnavailable("Database", $"{ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine($"ERROR configuring database: {ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine("WARNING: Continuing without database - using cached content where available");

                    // Register a placeholder DbContext to prevent dependency injection failures
                    services.AddDbContext<DanceMusicContext>(options =>
                        options.UseSqlServer("Server=(placeholder);Database=placeholder;", sqlOptions =>
                            sqlOptions.EnableRetryOnFailure(maxRetryCount: 0)));
                }
            }
        }

        // Configure data protection for self-contained deployments
        if (isSelfContained)
        {
            var dataProtectionPath = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(dataProtectionPath))
            {
                var keyPath = Path.Combine(dataProtectionPath, "site", "keys");
                Directory.CreateDirectory(keyPath);

                services.AddDataProtection()
                    .PersistKeysToFileSystem(new DirectoryInfo(keyPath))
                    .SetApplicationName("music4dance");

                Console.WriteLine($"Data protection keys stored at: {keyPath}");
            }
            else
            {
                Console.WriteLine("Warning: HOME environment variable not set, using default data protection");
            }
        }

        services.AddDefaultIdentity<ApplicationUser>(
                options =>
                {
                    options.SignIn.RequireConfirmedAccount = true;
                    options.User.RequireUniqueEmail = true;
                    options.User.AllowedUserNameCharacters = string.Empty;
                    options.Stores.MaxLengthForKeys = 128;

                    // Explicit lockout configuration - Phase 1 security hardening
                    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                    options.Lockout.MaxFailedAccessAttempts = 3;
                    options.Lockout.AllowedForNewUsers = true;
                })
            .AddUserValidator<UsernameValidator<ApplicationUser>>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<DanceMusicContext>()
            .AddSignInManager<m4d.Areas.Identity.M4dSignInManager>();

        // Add services to the container.
        // Lets the client tell an antiforgery 400 from any other and retry with a fresh token
        services.AddControllersWithViews(m4d.Utilities.AntiforgeryFailure.AddHeaderFilter);

        // Default antiforgery cookie has no explicit Expiration, so it's a session cookie -
        // cleared when the browser closes. Page HTML that embeds the matching token
        // (menuContext.xsrfToken, _head.cshtml; signed-in pages only since 2026-10-29) can be
        // replayed by the browser (session restore, back/forward) after the session cookie is
        // gone (browser restart, etc.), producing a token with no matching cookie. That's the
        // dominant failure mode behind the recurring, previously-silent 400s tracked in
        // architecture/observability/usage-tracking.md (History) and
        // the 4xx triage log in architecture/runbooks/triage-4xx.md - confirmed from
        // production logs: 20 of 24 sampled antiforgery failures were
        // "required antiforgery cookie ... is not present" with the request token present.
        // Giving the cookie a lifetime removes that particular mismatch window.
        //
        // The lifetime is long and fixed, not a day: antiforgery sets its cookie only when it
        // mints a new cookie token, so unlike the sliding identity cookie it never renews, and
        // a one-day cookie expired 24 hours after it was set however active the visitor was.
        // Every page loaded before that moment then failed its next post (2026-12-06: an admin
        // form post, after a song page reissued the cookie). A year matches Django's CSRF
        // cookie default. It doesn't weaken CSRF protection: the cookie validates nothing
        // without the request token, which another site can't read, and the token is bound to
        // the signed-in user, so signing out still invalidates a signed-in page's forms.
        services.AddAntiforgery(options => options.Cookie.Expiration = TimeSpan.FromDays(365));

        services.Configure<KestrelServerOptions>(options =>
        {
            options.Limits.MaxRequestBodySize = 1000000000; // 1GB
        });

        services.Configure<CookiePolicyOptions>(
            options =>
            {
                // This lambda determines whether user consent for non-essential cookies is needed for a given request.
                options.CheckConsentNeeded = context => true;
                options.MinimumSameSitePolicy = SameSiteMode.Strict;
            });

        services.ConfigureApplicationCookie(
            options =>
            {
                options.AccessDeniedPath = "/Identity/Account/AccessDenied";
                options.Cookie.Name = "music4dance";
                options.Cookie.HttpOnly = true;
                options.ExpireTimeSpan = TimeSpan.FromDays(1);
                options.LoginPath = "/Identity/Account/Login";
                options.ReturnUrlParameter = CookieAuthenticationDefaults.ReturnUrlParameter;
                options.SlidingExpiration = true;
            });

        // Wrap SecurityStampValidator to prevent DB exceptions from crashing the error-handler pipeline.
        // When DB is unavailable, AuthenticationMiddleware hits the DB to validate the security stamp
        // on EVERY request including the /Error path - causing a double-fault that prevents the
        // "Database Unavailable" page from rendering. Skip stamp validation instead of throwing.
        static bool ContainsSqlException(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if (e is SqlException) return true;
            return false;
        }

        services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options =>
        {
            var originalHandler = options.Events.OnValidatePrincipal;
            options.Events.OnValidatePrincipal = async context =>
            {
                if (originalHandler == null)
                    return;
                try
                {
                    await originalHandler(context);
                }
                catch (Exception ex) when (ContainsSqlException(ex))
                {
                    // DB unavailable: skip security stamp validation so the error page can render.
                    // The user stays authenticated until the DB recovers and validation succeeds.
                }
            };
        });

        services.Configure<PasswordHasherOptions>(
            option =>
                option.CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2);

        services.AddResponseCaching();

        // Dynamic responses (HTML, JSON) aren't compressed by Linux App Service, and static
        // assets already go out precompressed by MapStaticAssets. EnableForHttps stays false:
        // AnonymousCompressionMiddleware opts anonymous requests in, so authenticated pages are
        // never compressed (BREACH). Both providers default to CompressionLevel.Fastest.
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = false;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });

        GlobalState.SetMarketing(configuration.GetSection("Configuration:Marketing"));
        // Re-read on every reload, so marketing settings that arrive late (App Configuration
        // recovering after a failed startup load) or change at runtime take effect.
        _ = Microsoft.Extensions.Primitives.ChangeToken.OnChange(
            ((IConfiguration)configuration).GetReloadToken,
            () => GlobalState.SetMarketing(configuration.GetSection("Configuration:Marketing")));

        var physicalProvider = environment.ContentRootFileProvider;
        var embeddedProvider = new EmbeddedFileProvider(Assembly.GetEntryAssembly());
        var compositeProvider = new CompositeFileProvider(physicalProvider, embeddedProvider);
        services.AddSingleton<IFileProvider>(compositeProvider);

        // Email Service
        services.AddEmailSenderWithResilience(configuration);

        services.Configure<AuthorizationOptions>(
            options =>
            {
                options.AddPolicy(
                    "TokenAuthorization",
                    policy => policy.AddRequirements(new TokenRequirement(configuration)));
            });

        var authBuilder = services.AddAuthentication();

        // Google OAuth
        authBuilder.AddGoogleWithResilience(configuration);

        // Facebook OAuth
        authBuilder.AddFacebookWithResilience(configuration);

        // Spotify OAuth
        authBuilder.AddSpotifyWithResilience(configuration);

        services.AddPublicApiFoundation(configuration, environment);

        // Partner API keys (m4d-api): hashes and client limits go to the partner-keys vault the
        // API reads. Without PartnerApi:KeyVaultUri, keys are still issued and the page shows the
        // vault command to run by hand.
        // A value that isn't an absolute URI is treated as unset, with a warning, rather than
        // crashing startup (a Staging UsageTableUri of "true" took m4d-test down, 2026-11-24)
        Uri PartnerUri(string key)
        {
            var value = configuration[key];
            if (string.IsNullOrEmpty(value))
            {
                return null;
            }
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                return uri;
            }
            Console.WriteLine($"WARNING: {key} is not an absolute URI ('{value}'); treating it as unset");
            return null;
        }

        var partnerVaultUri = PartnerUri("PartnerApi:KeyVaultUri");
        if (partnerVaultUri != null)
        {
            services.AddSingleton<IPartnerKeyVault>(new PartnerKeyVault(
                new Azure.Security.KeyVault.Secrets.SecretClient(partnerVaultUri, azureCredential)));
        }
        else
        {
            var live = string.Equals(configuration["PartnerApi:Environment"], "live", StringComparison.OrdinalIgnoreCase);
            services.AddSingleton<IPartnerKeyVault>(
                new UnconnectedPartnerKeyVault(live ? "m4d-api-keys" : "m4d-api-keys-test"));
        }

        services.AddScoped<PartnerKeyService>();

        // Offers: partner codes and perks for subscribers (architecture/users-admin/offers-and-codes.md)
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<m4d.Services.IOfferNotifier, m4d.Services.OfferNotifier>();
        services.AddScoped<m4d.Services.OfferService>();

        // The API's usage table, read by the usage pages; the web app's identity needs Storage
        // Table Data Reader on the API's storage account (m4d-api/infra/main.bicep)
        var partnerUsageUri = PartnerUri("PartnerApi:UsageTableUri");
        services.AddSingleton<IPartnerUsageReader>(partnerUsageUri == null
            ? new UnconnectedPartnerUsageReader()
            : new PartnerUsageReader(new Azure.Data.Tables.TableClient(
                partnerUsageUri, UsageColumns.TableName, azureCredential)));

        // The API's unmatched queue, drained into the partner review table and the shared-id queue
        // every 15 minutes and when the review page opens; the web app's identity needs Storage
        // Queue Data Message Processor on the API's storage account (m4d-api/infra/main.bicep)
        var partnerQueueUri = PartnerUri("PartnerApi:UnmatchedQueueUri");
        services.AddSingleton<IPartnerUnmatchedQueue>(partnerQueueUri == null
            ? new UnconnectedPartnerUnmatchedQueue()
            : new PartnerUnmatchedQueue(new Azure.Storage.Queues.QueueClient(
                new Uri(partnerQueueUri, UnmatchedTracks.QueueName), azureCredential,
                new Azure.Storage.Queues.QueueClientOptions
                {
                    MessageEncoding = Azure.Storage.Queues.QueueMessageEncoding.Base64
                })));
        if (partnerQueueUri != null)
        {
            services.AddHostedService<PartnerUnmatchedDrainService>();
        }

        // reCAPTCHA
        services.AddReCaptchaWithResilience(configuration);

        // Startup health for the services above, which all read their credentials at use time
        _ = SecretBackedServices.UpdateHealth(configuration, serviceHealth, markMissing: true);

        // Runtime writes (backups, caches, sitemap overrides) go here rather than into wwwroot, which
        // is read-only when the deployed package is mounted (WEBSITE_RUN_FROM_PACKAGE)
        var appDataPaths = AppDataPaths.Resolve(configuration, environment.WebRootPath).EnsureCreated();
        services.AddSingleton(appDataPaths);
        Console.WriteLine($"App data root: {appDataPaths.Root}");

        // Keeps recent builds' hashed bundles on persistent storage, so HTML cached before a
        // deploy can still load them once Run From Package has replaced wwwroot
        var assetArchiveOptions =
            configuration.GetSection("AssetArchive").Get<AssetArchiveOptions>() ?? new AssetArchiveOptions();
        if (assetArchiveOptions.Enabled && string.IsNullOrEmpty(environment.WebRootPath))
        {
            // No wwwroot (a host without static files): nothing to archive or to fall back from
            Console.WriteLine("Asset archive off: no web root");
        }
        else if (assetArchiveOptions.Enabled)
        {
            services.AddSingleton(sp => new AssetArchive(
                Path.Combine(appDataPaths.AppData, AssetArchive.FolderName),
                Path.Combine(environment.WebRootPath, "vclient", "assets"),
                assetArchiveOptions,
                TimeProvider.System,
                sp.GetRequiredService<ILogger<AssetArchive>>()));
            services.AddHostedService<AssetArchiveHostedService>();
        }

        if (appOptions.ConfigureSearch)
        {
            var appRoot = environment.WebRootPath;
            services.AddSingleton<ISearchServiceManager>(sp =>
            {
                var manager = ActivatorUtilities.CreateInstance<SearchServiceManager>(sp);
                // Bridges SongIndex's post-success signal (ISearchServiceManager.ReportSearchSuccess)
                // to ServiceHealthManager, so a service marked Unavailable by a transient search
                // failure clears immediately the next time a live search actually succeeds,
                // instead of only via ServiceHealthManager's cooldown-based inference. While the
                // circuit breaker is open, a success can only be a request sent before it opened,
                // so it's ignored; the breaker marks Search healthy when its probe succeeds.
                var breakers = sp.GetService<SearchCircuitBreakers>();
                manager.OnSearchSuccess = () =>
                {
                    if (breakers?.IsOpen(SearchCircuitBreaker.ServiceName) != true)
                    {
                        serviceHealth.MarkHealthy("SearchService");
                    }
                };
                return manager;
            });
            services.AddSingleton<IDanceStatsManager>(new DanceStatsManager(
                new DanceStatsFileManager(appRoot, dataRoot: appDataPaths.Root)));
        }

        services.AddScoped<m4d.Services.SpotifyAuthService>();
        services.AddSingleton<m4d.Services.IServiceAccountTokenStore, m4d.Services.ServiceAccountTokenStore>();
        services.AddSingleton<m4d.Services.ServiceAccountMonitor>();

        // Credentials that have to be renewed by hand; CredentialExpiryMonitor emails the admins
        // as each one nears expiry
        services.AddSingleton<m4d.Services.IExpiringCredential>(
            sp => sp.GetRequiredService<m4d.Services.ServiceAccountMonitor>());
        services.AddSingleton<m4d.Services.IExpiringCredential>(sp => new m4d.Services.LicenseKeyCredential(
            "AutoMapper license key", "Authentication:AutoMapper:Key",
            "Buy a renewal from Lucky Penny Software (luckypennysoftware.com), put the new key in " +
            "the Key Vault secret that App Configuration's Authentication:AutoMapper:Key references, " +
            "and restart the App Service: AutoMapper reads the key only at startup.",
            configuration, sp.GetRequiredService<ServiceHealthManager>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<m4d.Services.LicenseKeyCredential>()));
        services.AddSingleton<m4d.Services.CredentialExpiryMonitor>();

        // Security trackers for Phase 1 - singletons for in-memory tracking
        services.AddSingleton<m4d.Security.AuthenticationTracker>();
        services.AddSingleton<m4d.Security.RateLimitingTracker>();
        services.AddSingleton<m4d.Security.Http4xxTracker>();
        services.AddSingleton<m4d.Security.CrawlerThrottleTracker>();
        services.AddSingleton<m4d.Utilities.UsageLogCap>();

        // The snapshot is persisted beside dance-environment.json so a restart doesn't cost the
        // first visitor a full streaming pass. Gated on ConfigureSearch, like the dance stats file
        // manager above: the sandbox builds its index from seeded songs in memory, and its data
        // root falls back to m4d/wwwroot, so persisting would have it trade snapshots with the real
        // dev app - each one reading back the other's catalog on its next start.
        services.AddSingleton(sp => new m4d.Services.ArtistIndexCache(
            sp.GetRequiredService<ILogger<m4d.Services.ArtistIndexCache>>(),
            appOptions.ConfigureSearch && !string.IsNullOrEmpty(environment.WebRootPath)
                ? new ArtistIndexFileManager(environment.WebRootPath, dataRoot: appDataPaths.Root)
                : null));

        // Persisted beside dance-environment.json so the banner survives a restart and is shared
        // by every instance on the /home volume. Gated on ConfigureSearch for the same reason as
        // the artist index cache above: the sandbox shares m4d/wwwroot with the real dev app.
        services.AddSingleton(sp => new m4d.Services.UpdateMessageService(
            sp.GetRequiredService<ILogger<m4d.Services.UpdateMessageService>>(),
            appOptions.ConfigureSearch
                ? new m4d.Services.UpdateMessageFileManager(appDataPaths.Root)
                : null,
            GlobalState.StartTime));

        // The custom search pages' ranked lists (architecture/search/custom-search-ranking.md)
        services.AddSingleton<m4d.Services.RankedSearchService>();

        // Searches with an in-memory test (vote searches), in a pool of their own
        services.AddSingleton<m4d.Services.FilteredSearchService>();

        // The shared-id review's last merge-all preview, which orders the review page
        services.AddSingleton<m4d.Services.SharedIdPreviewStore>();

        services.AddSingleton<IBackgroundTaskQueue, BackgroundTaskQueue>();
        services.AddHostedService<BackgroundQueueHostedService>();

        services.AddControllers().AddNewtonsoftJson()
            .AddNewtonsoftJson(
                options =>
                {
                    options.SerializerSettings.ContractResolver =
                        new DefaultContractResolver();
                });

        services.AddAutoMapper(
            cfg =>
            {
                cfg.LicenseKey = configuration["Authentication:AutoMapper:Key"];
            },
            typeof(SongFilterProfile),
            typeof(SongPropertyProfile),
            typeof(TagProfile));

        // wwwroot/vclient is gitignored (Vite build output) and won't exist on a fresh
        // checkout without a client build. Vite.AspNetCore's IViteManifest constructs a
        // PhysicalFileProvider over this path eagerly, throwing DirectoryNotFoundException
        // on the first rendered request if it's missing - create it so the no-client-build
        // path (documented as ".NET SDK only") actually works. On a deployed (read-only)
        // package it fails with a message saying the client build is missing.
        ClientBuildFolder.Ensure(
            Path.Combine(environment.WebRootPath, configuration["Vite:Base"] ?? "vclient"));

        services.AddViteServices();

        services.AddSingleton<DatabaseRecoveryService>();

        services.AddHostedService<DanceStatsHostedService>();
        services.AddHostedService<StartupInitializationService>();

        return builder;
    }

    /// <summary>
    /// The most the App Service file logger writes to one day's
    /// <c>LogFiles/Application/diagnostics-YYYYMMDD.txt</c>. Past it, the provider silently drops
    /// every message until the next UTC day. Its 10 MB default filled in about 8 minutes of a
    /// Search throttling burst on 2026-11-18 (Azure.Core logs each 503 with its headers), which
    /// hid the rest of that day's warnings and errors.
    /// </summary>
    internal const int AzureFileLogSizeLimitBytes = 50 * 1024 * 1024;

    /// <summary>
    /// How many day files the App Service file logger keeps; it deletes the oldest past this.
    /// Its default of 2 left about a day and a half on <c>/home</c> (2026-11-23: 11-19 to 11-22
    /// were gone). AppLogUploadSetup copies the files to blob storage hourly, so this is the
    /// buffer while uploads fail. A normal day is under 1 MB; at worst 7 x 50 MB of /home.
    /// </summary>
    internal const int AzureFileLogRetainedFiles = 7;

    internal static void AddM4dLogging(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.AddConsole();
        logging.AddAzureWebAppDiagnostics();
        _ = logging.Services.Configure<AzureFileLoggerOptions>(
            options =>
            {
                options.FileSizeLimit = AzureFileLogSizeLimitBytes;
                options.RetainedFileCountLimit = AzureFileLogRetainedFiles;
            });
    }

    public static async Task<WebApplication> UseM4dPipeline(
        this WebApplication app,
        string connectionString,
        bool useProdDb,
        bool useTestDb,
        M4dApplicationOptions appOptions = null)
    {
        appOptions ??= new M4dApplicationOptions();

        var configuration = app.Configuration;
        var environment = app.Environment;
        var isDevelopment = environment.IsDevelopment();
        var isSelfContained = configuration.GetValue<bool>("SELF_CONTAINED_DEPLOYMENT");
        var useVite = configuration.UseVite();
        var serviceHealth = app.Services.GetRequiredService<ServiceHealthManager>();

        // Hot reload (dotnet watch, VS) loads BrowserRefreshMiddleware as a hosting startup
        // assembly; it injects its script into HTML and can't once the body is compressed, so it
        // logs a warning on every page. Leave compression off while it's attached.
        var compressResponses = !(isDevelopment &&
            (Environment.GetEnvironmentVariable("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES") ?? "")
                .Contains("BrowserRefresh", StringComparison.OrdinalIgnoreCase));

        // Set ApplicationLogging.LoggerFactory early so static loggers in services can initialize
        ApplicationLogging.LoggerFactory = app.Services.GetRequiredService<ILoggerFactory>();

        // Add lightweight health check endpoint BEFORE any middleware for fast Azure health probes
        // This endpoint responds immediately, even if App Configuration or other services are still loading
        app.MapGet("/health/startup", () => Results.Json(new
        {
            status = "healthy",
            timestamp = DateTime.UtcNow,
            message = "Application is accepting requests"
        })).AllowAnonymous();

        // Readiness endpoint - unlike /health/startup (always healthy once the process is listening),
        // this reflects live Database health via ServiceHealthManager. Mapped directly on the pipeline
        // (like /health/startup) rather than reusing HealthController's /api/health, so Azure's probe
        // doesn't depend on MVC routing/DI being intact. Azure's Health check path should point here,
        // so the platform stops routing traffic to an instance whose database is unavailable - whether
        // that's during startup migration or a later outage - rather than letting requests hit a
        // not-ready dependency and fail.
        app.MapGet("/health/ready", () =>
        {
            var isReady = serviceHealth.IsServiceHealthy("Database");

            return Results.Json(new
            {
                status = isReady ? "ready" : "unavailable",
                database = serviceHealth.GetServiceStatus("Database").Status.ToString(),
                timestamp = DateTime.UtcNow
            }, statusCode: isReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        // Behind Cloudflare: replace the edge server's address with CF-Connecting-IP, but only
        // for requests relayed from Cloudflare's published ranges. First in the pipeline, so
        // everything after it (the request log, authentication, rate limiting) sees the
        // visitor; it also records the resolved addresses as the ClientAddresses feature.
        app.UseMiddleware<m4d.Middleware.CloudflareClientIpMiddleware>();

        // Next, so it sees every request (static files included) and the final status. Only
        // when RequestLog:Enabled.
        app.UseM4dRequestLog();

        if (!isDevelopment)
        {
            // Add custom exception logging middleware BEFORE UseExceptionHandler
            _ = app.Use(async (context, next) =>
            {
                try
                {
                    await next();
                }
                catch (Exception ex)
                {
                    var logger = context.RequestServices.GetRequiredService<ILogger<global::Program>>();
                    var url = $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}";
                    logger.LogError(ex, "Unhandled exception for request: {Url}", url);
                    throw; // Let UseExceptionHandler handle the exception as usual
                }
            });

            // Enabled whenever a provider is in the chain, even one whose startup load failed:
            // its per-request refresh also retries that failed load
            if (AppConfigurationStartup.HasProvider(configuration))
            {
                _ = app.UseAzureAppConfiguration();
                Console.WriteLine("Azure App Configuration middleware enabled");
            }
            else
            {
                Console.WriteLine("Azure App Configuration middleware disabled - no provider");
            }
        }

        app.Logger.LogInformation("Builder Built");
        app.Logger.LogInformation($"Environment = {environment.EnvironmentName}");
        var sentinel = configuration["Configuration:Sentinel"];
        app.Logger.LogInformation($"Sentinel (local/startup) = {sentinel}");

        // App Configuration and database migrations will run in background after app starts accepting requests
        // This reduces startup time and allows health checks to pass sooner

        // Generate and log startup health report AFTER database migrations
        Console.WriteLine();
        Console.WriteLine(serviceHealth.GenerateStartupReport());
        Console.WriteLine();

        var summary = serviceHealth.GetHealthSummary();
        if (summary.UnavailableCount > 0 || summary.DegradedCount > 0)
        {
            Console.WriteLine($"WARNING: {summary.UnavailableCount} service(s) unavailable, {summary.DegradedCount} degraded");
        }

        // Attach the admin email notifier on every startup, so a failure at runtime is reported
        // even after a clean start. It resolves its settings and the email sender at send time,
        // so it works once App Configuration recovers from a failed startup load.
        var notifier = new ServiceHealthNotifier(
            configuration,
            () => app.Services.GetService<IEmailSender>(),
            app.Services.GetRequiredService<ILogger<ServiceHealthNotifier>>());
        serviceHealth.SetNotifier(notifier);

        // Once the instance is serving (after migrations and the hosted services' StartAsync, so
        // it shows the real state of the database and dance stats), log the notification
        // settings and, when ServiceHealth:AdminNotifications:StartupStatus is set, email a status
        // report. If App Configuration didn't load, the email settings are missing and nothing
        // goes out; AppConfigurationRecoveryService reports the startup instead when it recovers.
        _ = app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
        {
            try
            {
                await serviceHealth.SendStartupStatusNotificationAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to send startup status notification: {ex.Message}");
            }
        }));

        // Configure the HTTP request pipeline.
        app.Logger.LogInformation(@"Configuring request pipeline");

        if (isDevelopment)
        {
            _ = app.UseDeveloperExceptionPage();
            if (useVite)
            {
                _ = app.UseViteDevelopmentServer(true);
            }
        }
        else
        {
            _ = app.UseExceptionHandler("/Error");
            _ = app.UseStatusCodePagesWithReExecute("/Error/{0}");
            _ = app.UseHsts();
        }

        // Conditionally disable HTTPS redirection for Spotify OAuth testing (Spotify rejects https://localhost)
        var disableHttpsRedirect = configuration.GetValue<bool>("DISABLE_HTTPS_REDIRECT");
        if (!disableHttpsRedirect)
        {
            app.UseHttpsRedirection();
            var options = new RewriteOptions();
            options.AddRedirectToHttps();
            options.AddRedirectToWwwPermanent("music4dance.net");
            app.UseRewriter(options);
        }
        else
        {
            app.Logger.LogWarning("HTTPS redirection is DISABLED for Spotify OAuth testing. Do not use in production!");
        }

        // Wraps the response body so anything below can be compressed. Over HTTPS (production,
        // once forwarded headers have run) it compresses only requests that
        // AnonymousCompressionMiddleware opts in; responses that already carry Content-Encoding
        // (precompressed static assets) pass through untouched.
        if (compressResponses)
        {
            app.UseResponseCompression();
        }

        // wwwroot/AppData holds admin backups (with password hashes) and runtime caches whenever
        // M4D_DATA_ROOT is unset (see AppDataPaths); never serve it as static content.
        app.UseMiddleware<m4d.Middleware.BlockAppDataMiddleware>();

        // Long-lived Cache-Control for static files (hashed Vite bundles immutable, the rest a
        // day). Without it they go out no-cache and Cloudflare revalidates every one.
        app.UseMiddleware<m4d.Middleware.StaticAssetCacheMiddleware>();

        // Bundles from earlier builds that the current package doesn't have (see AssetArchive)
        if (app.Services.GetService<AssetArchive>() != null)
        {
            app.UseMiddleware<m4d.Middleware.ArchivedAssetMiddleware>();
        }

        // MapStaticAssets() requires a manifest file that doesn't get properly included
        // in single-file (PublishSingleFile=true) self-contained deployments.
        // Use UseStaticFiles() instead for self-contained mode.
        if (isSelfContained)
        {
            app.UseStaticFiles();
            Console.WriteLine("Using UseStaticFiles() for self-contained deployment");
        }
        else
        {
            app.MapStaticAssets();
            Console.WriteLine("Using MapStaticAssets() for framework-dependent deployment");
        }

        app.UseHttpLogging();
        app.UseRouting();

        // Track 4xx responses (by URL + status code) for the admin diagnostics page. Placed right
        // after routing so it sees the final status code for every request, including ones that
        // never match a route (404s) — default ASP.NET Core logging doesn't surface the URL for these.
        app.UseMiddleware<m4d.Middleware.Http4xxTrackingMiddleware>();

        // Database recovery: when the DB was unavailable at startup (e.g., Azure on-demand SQL still
        // waking up), attempt a reconnection on user requests.  The attempt is fire-and-forget and
        // throttled by ServiceHealth:DatabaseRetryInterval so it never delays the caller.
        var dbRecoveryService = app.Services.GetRequiredService<DatabaseRecoveryService>();
        app.Use(async (context, next) =>
        {
            dbRecoveryService.TriggerRecoveryIfNeeded();
            await next();
        });

        // Forwarded headers. These must come before authentication and rate limiting so that
        // RemoteIpAddress is the visitor's. With default KnownProxies (loopback only) this call
        // applies X-Forwarded-For only for a local proxy. On App Service, the front end's
        // X-Forwarded-For is applied before this (when ASPNETCORE_FORWARDEDHEADERS_ENABLED is
        // set) or not at all; CloudflareClientIpMiddleware (first in the pipeline) copes with
        // either, and by the time this runs it has already replaced a Cloudflare edge address
        // with the visitor's, which isn't loopback, so this call leaves it alone.
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        });

        // Authentication middleware: Populates context.User from authentication cookies
        // This MUST come before any middleware that checks context.User.Identity.IsAuthenticated
        // Note that this call is currently redundant, since asp.net core identity already
        // configured this earlier. But it is essential that this happen, so having the explicit
        // call here prevents it being lost in changes to or removal of the default identity configuration
        app.UseAuthentication();

        // Compress anonymous responses only; needs context.User from UseAuthentication().
        if (compressResponses)
        {
            app.UseMiddleware<m4d.Middleware.AnonymousCompressionMiddleware>();
        }

        // Rate limiting middleware: Protect Identity endpoints from bot attacks
        app.UseMiddleware<m4d.Middleware.RateLimitingMiddleware>();

        // Crawler throttle: caps each crawler user agent on catalog pages (429 + Retry-After).
        // Search engines and signed-in users are exempt; needs context.User.
        app.UseMiddleware<m4d.Middleware.CrawlerThrottleMiddleware>();

        // Cache-Control for HTML pages, and the Cloudflare-only header that lets the edge keep
        // anonymous pages (EdgeCache:Enabled). Needs context.User from UseAuthentication() above.
        app.UseMiddleware<m4d.Middleware.CacheControlMiddleware>();

        app.UseAuthorization();
        app.UseResponseCaching();

        app.Use(
            async (cxt, next) =>
            {
                var url = cxt.Request.Path.Value;
                var blog = "/blog";
                if (url != null)
                {
                    var idx = url?.IndexOf(blog) ?? -1;
                    if (idx != -1)
                    {
                        var path = url[(idx + blog.Length)..];
                        cxt.Response.Redirect($"https://music4dance.blog{path}");
                        return;
                    }
                }

                await next();
            });

        app.Logger.LogInformation(@"Mapping Routes");

        app.MapControllerRoute(
            "Dances",
            "dances/{group}/{dance}",
            new { controller = "dance", action = "GroupRedirect" });
        app.MapControllerRoute(
            "DanceEdit",
            "dances/edit",
            new { controller = "dance", action = "edit" });
        app.MapControllerRoute(
            "DanceGroup",
            "dances/{dance?}",
            new { controller = "dance", action = "index" });
        // The Admin area (Areas/Admin): /Admin, /Admin/Memory, /Admin/Memory/CreateDump
        app.MapControllerRoute(
            "areas",
            "{area:exists}/{controller=Home}/{action=Index}/{id?}");
        app.MapControllerRoute(
            "default",
            "{controller=Home}/{action=Index}/{id?}");
        app.MapRazorPages();

        GlobalState.UseTestKeys = isDevelopment;

        if (appOptions.ConfigureDatabase)
        {
            // Run database migrations synchronously before starting the app, so the DB is
            // guaranteed to exist before DanceStatsHostedService or any other hosted service runs.
            if (serviceHealth.GetServiceStatus("Database").Status != ServiceStatus.Unavailable
                && !useProdDb && !useTestDb)
            {
                Console.WriteLine("Running database migrations...");
                try
                {
                    // Use a context without EnableRetryOnFailure so that Migrate() can reach its
                    // CREATE DATABASE path when the local DB has been deleted, rather than retrying
                    // the failed connection attempt and giving up before the DB is created.
                    var migrationOptions = new DbContextOptionsBuilder<DanceMusicContext>()
                        .UseSqlServer(connectionString, sqlOptions => sqlOptions.CommandTimeout(60))
                        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                        .Options;

                    using var migrationContext = new DanceMusicContext(migrationOptions);
                    Console.WriteLine($"[Migration] Connecting to: {migrationContext.Database.GetConnectionString()}");
                    Console.WriteLine("[Migration] Calling MigrateAsync...");
                    await migrationContext.Database.MigrateAsync();
                    Console.WriteLine("[Migration] MigrateAsync completed successfully");
                    serviceHealth.MarkHealthy("Database");
                    Console.WriteLine("Database migrations completed successfully");

                    // Every environment, not just Development: production's admins hold the
                    // retired roles until this converts them. It retries in the background on
                    // failure and never throws, so it can't mark the database unavailable.
                    await UserManagerHelpers.ConvertAdminRolesOrRetry(
                        app.Services, app.Logger, app.Lifetime.ApplicationStopping);

                    if (isDevelopment)
                    {
                        using var scope = app.Services.CreateScope();
                        var sp = scope.ServiceProvider;
                        var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
                        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
                        await UserManagerHelpers.SeedData(userManager, roleManager, configuration);
                        Console.WriteLine("Development seed data applied successfully");
                    }
                }
                catch (Exception ex)
                {
                    serviceHealth.MarkUnavailable("Database", $"Migration failed: {ex.GetType().Name}: {ex.Message}");
                    // Usually an on-demand database that's still waking up: retry the migration
                    // when DatabaseRecoveryService reconnects, rather than serving the old schema.
                    app.Services.GetRequiredService<DatabaseRecoveryService>().DeferMigrations();
                    Console.WriteLine($"ERROR: Database migration failed: {ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine("WARNING: Continuing without database - migrations will run when it reconnects");
                }
            }
            else if (!useProdDb && !useTestDb)
            {
                // The startup health check already found the database unavailable.
                app.Services.GetRequiredService<DatabaseRecoveryService>().DeferMigrations();
                Console.WriteLine("Database unavailable - migrations will run when it reconnects");
            }
            else
            {
                Console.WriteLine("Skipping database migrations - PROD_DB or TEST_DB is set");
            }
        }

        return app;
    }
}
