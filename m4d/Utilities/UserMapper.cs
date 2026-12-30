using m4d.Services.ServiceHealth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace m4d.Utilities;

public static class UserMapper
{
    private static readonly Dictionary<string, UserInfo> s_cachedUsers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, UserInfo> s_cachedIds =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly SemaphoreSlim s_semaphore = new(1, 1);

    private static DateTime CacheTime { get; set; }

    public static async Task<IReadOnlyDictionary<string, UserInfo>> GetUserNameDictionary(
        UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null)
    {
        await BuildDictionaries(userManager, serviceHealth);
        return s_cachedUsers;
    }

    public static async Task<IReadOnlyDictionary<string, UserInfo>> GetUserIdDictionary(
        UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null)
    {
        await BuildDictionaries(userManager, serviceHealth);
        return s_cachedIds;
    }

    public static void Clear()
    {
        s_cachedUsers.Clear();
        s_cachedIds.Clear();
        CacheTime = DateTime.MinValue;
    }

    public static async Task<SongFilter> DeanonymizeFilter(
        SongFilter filter, UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null)
    {
        if (filter.UserFilter.IsEmpty)
        {
            return filter;
        }

        var dictionary = await GetUserIdDictionary(userManager, serviceHealth);
        return MapFilterUsers(filter, name => Deanonymize(name, dictionary));
    }

    /// <summary>
    /// The filter with each clause's user anonymized as the user's privacy asks, except
    /// <paramref name="keep"/> (the signed-in viewer, whose own names stay as they are).
    /// </summary>
    public static async Task<SongFilter> AnonymizeFilter(
        SongFilter filter, UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null,
        string keep = null)
    {
        if (filter.UserFilter.IsEmpty)
        {
            return filter;
        }

        var dictionary = await GetUserNameDictionary(userManager, serviceHealth);
        return MapFilterUsers(filter, name =>
            keep != null && string.Equals(name, keep, StringComparison.OrdinalIgnoreCase)
                ? name
                : Anonymize(name, dictionary));
    }

    // Clause by clause: replacing one name in the whole cell would also change a longer name
    // that contains it
    private static SongFilter MapFilterUsers(SongFilter filter, Func<string, string> map)
    {
        var userFilter = filter.UserFilter;
        var mapped = userFilter.MapUsers(name =>
            string.Equals(name, UserQuery.IdentityUser, StringComparison.OrdinalIgnoreCase) ? name : map(name));
        var value = mapped.ToString();
        if (string.Equals(value, userFilter.ToString(), StringComparison.Ordinal))
        {
            return filter;
        }

        filter = filter.Clone();
        filter.User = value;
        return filter;
    }

    // currentUser is the signed-in viewer, whose own entries are never anonymized: the client
    // matches history users against its own user name to find "your" tags and votes, so
    // anonymizing a private (Privacy == 0) viewer's own entries made them look like someone
    // else's - the user could re-add a tag they already had, and couldn't remove it.
    public static async Task<SongHistory> AnonymizeHistory(
        SongHistory history, UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null,
        bool isAuthenticated = true, string currentUser = null)
    {
        var cache = await GetUserNameDictionary(userManager, serviceHealth);

        return AnonymizeHistory(history, cache, isAuthenticated, currentUser);
    }

    public static SongHistory AnonymizeHistory(
        SongHistory history, IReadOnlyDictionary<string, UserInfo> dictionary,
        bool isAuthenticated = true, string currentUser = null)
    {
        return isAuthenticated
            ? ModifyHistory(history, p => Anonymize(p, dictionary, currentUser))
            : ModifyHistory(history, p => AnonymizeAll(p, dictionary));
    }

    public static async Task<SongHistory> DeanonymizeHistory(
        SongHistory history, UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null)
    {
        var cache = await GetUserIdDictionary(userManager, serviceHealth);

        return ModifyHistory(history, p => Deanonymize(p, cache));
    }

    public static SongHistory DeanonymizeHistory(
        SongHistory history, IReadOnlyDictionary<string, UserInfo> dictionary)
    {
        return ModifyHistory(history, p => Deanonymize(p, dictionary));
    }

    private static SongHistory ModifyHistory(SongHistory history,
        Func<string, string> transform)
    {
        return new()
        {
            Id = history.Id,
            Properties = [.. history.Properties.Select(
                p => IsUserProperty(p.Name)
                    ? new SongPropertySparse
                    {
                        Name = p.Name,
                        Value = transform(p.Value)
                    }
                    : p
            )],
        };
    }

    private static bool IsUserProperty(string name) => name is Song.UserField or Song.UserProxy;

    /// <summary>
    /// Dance stats (<see cref="DanceStatsInstance.SaveToJson"/>) with the users in the cached
    /// songs' histories anonymized as they are for a visitor who isn't signed in. For the snapshot
    /// in source control, which is public both there and under wwwroot/content.
    /// </summary>
    public static string AnonymizeDanceStats(string json, IReadOnlyDictionary<string, UserInfo> dictionary)
    {
        // Without the users every name, pseudo-users included, would become the same placeholder
        if (dictionary.Count == 0)
        {
            throw new InvalidOperationException("Can't anonymize the dance stats: no users are loaded");
        }

        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        var stats = JObject.Load(reader);
        if (stats["cachedSongs"] is JArray songs)
        {
            stats["cachedSongs"] = new JArray(songs.Select(s => AnonymizeSong((string)s, dictionary)));
        }

        return stats.ToString(Formatting.Indented);
    }

    // A serialized song is name=value properties separated by tabs
    private static string AnonymizeSong(string song, IReadOnlyDictionary<string, UserInfo> dictionary)
    {
        return string.Join('\t', song.Split('\t').Select(property =>
        {
            var split = property.IndexOf('=');
            return split > 0 && IsUserProperty(property[..split])
                ? $"{property[..split]}={AnonymizeAll(property[(split + 1)..], dictionary)}"
                : property;
        }));
    }

    // Anonymizes real users to their ID for unauthenticated visitors.
    // Pseudo/proxy users (service accounts stored as "username|P") are exempt and pass through
    // unchanged, since they are not personal data and are informative in song history.
    private static string AnonymizeAll(string userName,
        IReadOnlyDictionary<string, UserInfo> dictionary)
    {
        if (dictionary.TryGetValue(userName, out var user))
        {
            return user.User.Id;
        }

        // Pseudo/proxy users are stored in history with a decorated name (e.g., "batch-a|P").
        // The dictionary is keyed by plain UserName, so look up the base and re-decorate to confirm.
        var pipeIndex = userName.LastIndexOf('|');
        if (pipeIndex >= 0)
        {
            var baseName = userName[..pipeIndex];
            if (dictionary.TryGetValue(baseName, out var pseudoUser)
                && string.Equals(pseudoUser.User.DecoratedName, userName, StringComparison.OrdinalIgnoreCase))
            {
                // Confirmed pseudo user — let the decorated name pass through unchanged.
                return userName;
            }
        }

        if (dictionary.Count == 0)
        {
            return "*UNAVAILABLE*";
        }

        // Return unchanged only if it already looks like a GUID (i.e., was previously anonymized).
        // Otherwise the user wasn't found in a populated dictionary — don't leak the username.
        if (userName.Length == 36 && userName.Contains('-'))
        {
            return userName;
        }

        return "*UNAVAILABLE*";
    }

    private static string Anonymize(string userName,
        IReadOnlyDictionary<string, UserInfo> dictionary, string currentUser = null)
    {
        if (currentUser != null && string.Equals(userName, currentUser, StringComparison.OrdinalIgnoreCase))
        {
            return userName;
        }

        if (dictionary.TryGetValue(userName, out var user))
        {
            // Privacy == 0 means maximum privacy requested (anonymize to user ID)
            // Privacy > 0 means public (keep username visible)
            if (user.User.Privacy == 0)
            {
                return user.User.Id;
            }
            return userName;
        }

        // User not in dictionary - could be because DB is unavailable or user doesn't exist
        // When dictionary is empty (DB down with no cache), anonymize by returning placeholder
        // When dictionary has data but user not found, it's likely already an anonymized ID
        if (dictionary.Count == 0)
        {
            // DB unavailable with no cache - hide username for privacy
            return "*UNAVAILABLE*";
        }

        // User not in dictionary but dictionary has data - keep current value
        // (it may already be an anonymized user ID from previous operations)
        return userName;
    }

    private static string Deanonymize(string id,
        IReadOnlyDictionary<string, UserInfo> dictionary)
    {
        if (dictionary.TryGetValue(id, out var user))
        {
            // Always return the real username for backend operations (search, history editing).
            // Anonymization for public display is handled separately by Anonymize().
            return user.User.UserName;
        }

        // User not in dictionary (database unavailable) - keep current value
        return id;
    }


    // TODO:  implment AsyncLock class https://www.hanselman.com/blog/comparing-two-techniques-in-net-asynchronous-coordination-primitives
    private static async Task BuildDictionaries(UserManager<ApplicationUser> userManager, ServiceHealthManager serviceHealth = null)
    {
        await s_semaphore.WaitAsync();
        try
        {
            // Check if database is available
            if (serviceHealth != null)
            {
                var isDatabaseAvailable = serviceHealth.IsServiceHealthy("Database");

                if (!isDatabaseAvailable)
                {
                    // Keep stale cache if we have it, otherwise users will show as IDs
                    Console.WriteLine("Database unavailable - using stale user cache if available");
                    return;
                }
            }

            // Only rebuild if cache is empty
            if (s_cachedUsers.Count == 0)
            {
                await InternalBuildDictionaries(userManager);
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            // Fallback for when serviceHealth wasn't provided but database is actually down
            Console.WriteLine($"WARNING: Unable to load user information (database unavailable): {ex.Message}");
            Console.WriteLine("Using stale user cache if available, otherwise users will appear as IDs");
            // Keep whatever cache we have (might be empty, might be stale)
        }
        finally
        {
            _ = s_semaphore.Release();
        }
    }

    private static async Task InternalBuildDictionaries(UserManager<ApplicationUser> userManager)
    {
        foreach (var user in userManager.Users)
        {
            try
            {
                var roles = await userManager.GetRolesAsync(user);
                var logins = await userManager.GetLoginsAsync(user);

                var userInfo = new UserInfo
                {
                    User = user,
                    Roles = [.. roles],
                    Logins = [.. logins.Select(l => l.LoginProvider)]
                };

                s_cachedUsers.Add(user.UserName, userInfo);
                s_cachedIds.Add(user.Id, userInfo);
            }
            catch (OperationCanceledException)
            {
                // Request abort/shutdown - not a data problem, let it propagate.
                throw;
            }
            catch (Exception ex)
            {
                // A single malformed row (null/duplicate UserName or Id, orphaned
                // role/login record, etc.) must not abort the whole build - that
                // would permanently truncate the cache, since a rebuild is only
                // attempted while the cache is empty.
                Console.WriteLine(
                    $"WARNING: Skipping user {user.Id} ({user.UserName}) while building user cache: {ex}");
            }
        }

        CacheTime = DateTime.Now;
    }
}
