using System.Globalization;

using Azure.Core;
using Azure.Storage.Blobs;

using m4d.Services;

namespace m4d.Configuration;

/// <summary>
/// Registers <see cref="UsageLogExportService"/>, the nightly copy of new UsageLog rows to blob
/// storage, when UsageLog:ExportContainer is set (production only). See
/// architecture/observability/usage-tracking.md (Export to blob storage).
/// </summary>
public static class UsageLogExportSetup
{
    /// <summary>Where the local Pull usage from production reads when UsageLog:PullContainer isn't set.</summary>
    public const string DefaultPullContainer = "https://m4dlogs.blob.core.windows.net/usage-logs";

    /// <summary>
    /// The export container, or null when it's off or misconfigured (then <paramref name="error"/>
    /// says why). A bad setting turns the export off rather than stopping the site.
    /// </summary>
    public static Uri Read(IConfiguration configuration, out string error)
    {
        error = null;
        var value = configuration["UsageLog:ExportContainer"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var container) || container.Scheme != Uri.UriSchemeHttps)
        {
            error = "UsageLog:ExportContainer must be an https container URL";
            return null;
        }
        return container;
    }

    /// <summary>How long the nightly export keeps rows in the table when UsageLog:RetentionMonths isn't set.</summary>
    public const int DefaultRetentionMonths = 13;

    /// <summary>
    /// UsageLog:RetentionMonths: <see cref="DefaultRetentionMonths"/> when it isn't set, and 0
    /// (keep everything) when it's 0 or isn't a whole number of months, when <paramref name="error"/>
    /// says why. A bad setting never deletes anything.
    /// </summary>
    public static int RetentionMonths(IConfiguration configuration, out string error)
    {
        error = null;
        var value = configuration["UsageLog:RetentionMonths"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultRetentionMonths;
        }
        if (!int.TryParse(value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var months))
        {
            error = "UsageLog:RetentionMonths must be a whole number of months (0 keeps every row)";
            return 0;
        }
        return months;
    }

    /// <summary>
    /// Registers the nightly export when UsageLog:ExportContainer is set, signing in with
    /// <paramref name="credential"/> (the app's managed identity in production).
    /// </summary>
    public static IServiceCollection AddM4dUsageLogExport(this IServiceCollection services,
        IConfiguration configuration, TokenCredential credential)
    {
        var container = Read(configuration, out var error);
        if (container == null)
        {
            if (error != null)
            {
                Console.WriteLine($"[UsageExport] WARNING: export disabled, {error}");
            }
            else if (AppConfigurationStartup.HasProvider(configuration)
                && !AppConfigurationStartup.HasLoaded(configuration))
            {
                // AppConfigurationRecoveryService says so again if it recovers with the export on.
                Console.WriteLine("[UsageExport] WARNING: export off, because App Configuration didn't load at startup. "
                    + "If UsageLog:ExportContainer is set there, restart once it's back to turn the export on");
            }
            return services;
        }

        var retention = RetentionMonths(configuration, out var retentionError);
        if (retentionError != null)
        {
            Console.WriteLine($"[UsageExport] WARNING: rows kept indefinitely, {retentionError}");
        }

        var store = new BlobUsageLogFileStore(new BlobContainerClient(container, credential));
        services.AddSingleton<IHostedService>(provider => new UsageLogExportService(
            store, provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<UsageLogExportService>>(), TimeProvider.System)
        {
            RetentionMonths = retention,
        });
        Console.WriteLine($"[UsageExport] New usage rows copied nightly to {container}; " +
            (retention > 0 ? $"rows older than {retention} months deleted once exported" : "rows kept indefinitely"));
        return services;
    }

    /// <summary>
    /// For AppConfigurationRecoveryService: what to tell the admins when App Configuration
    /// recovers after a failed startup load with the export turned on, or null.
    /// </summary>
    public static string RestartNote(IConfiguration configuration) =>
        Read(configuration, out _) != null
            ? "The usage log export (UsageLog:ExportContainer) only starts at startup: restart to turn it on."
            : null;
}
