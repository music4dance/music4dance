using Azure.Search.Documents;

using m4d.Services.ServiceHealth;
using m4d.Utilities;

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

using System.Diagnostics;
using System.Security.Claims;

namespace m4d.Services;

public class SongSearch(SongFilter filter, string userName, bool isPremium, SongIndex songIndex,
    UserManager<ApplicationUser> userManager, IBackgroundTaskQueue backgroundTaskQueue,
    ServiceHealthManager serviceHealth = null, int? pageSize = null, bool isAdmin = false,
    FilteredSearchService filteredSearch = null, IndexCapabilities read = null,
    bool isCrawler = false)
{
    private SongFilter Filter { get; } = songIndex.DanceMusicService.SearchService.GetSongFilter(filter.ToString());
    private string UserName { get; } = userName;
    private bool IsPremium { get; } = isPremium;
    private bool IsAdmin { get; } = isAdmin;
    private UserManager<ApplicationUser> UserManager { get; } = userManager;
    private SongIndex SongIndex { get; } = songIndex;
    private IBackgroundTaskQueue BackgroundTaskQueue { get; } = backgroundTaskQueue;
    private ServiceHealthManager ServiceHealth { get; } = serviceHealth;
    private int? PageSize { get; } = pageSize;

    // The request's user agent is a crawler's (SpiderManager.IsCrawler): an anonymous request's
    // searches aren't logged
    private bool IsCrawler { get; } = isCrawler;

    // Which optional index fields the user filter reads (the UserVotesFilter flag)
    private IndexCapabilities Read { get; } = read ?? IndexCapabilities.None;

    // Without the shared service (tests, a caller that has none) a list lives as long as this
    // SongSearch, so paging it still streams the search only once
    private FilteredSearchService FilteredSearch { get; } = filteredSearch ??
        new FilteredSearchService(Microsoft.Extensions.Logging.Abstractions.NullLogger<FilteredSearchService>.Instance);

    private bool IsAuthenticated => !string.IsNullOrWhiteSpace(UserName);

    // The filter with real user names, set by Search. Filter's user may be anonymized for display
    private SongFilter Deanonymized { get; set; }

    /// <summary>Who may use the premium parts of a search: see <see cref="AccessProblem"/>.</summary>
    public static bool HasPremium(ClaimsPrincipal user) =>
        user.IsInRole(DanceMusicCoreService.PremiumRole) ||
        user.IsInRole(DanceMusicCoreService.TrialRole) ||
        user.IsInRole(DanceMusicCoreService.SiteAdminRole);

    /// <summary>
    /// What stops this caller from running <paramref name="filter"/> (the sign-in or premium page to
    /// send them to), or null. Anything that runs a visitor's filter has to ask this, so that no way
    /// of searching gets around another: <see cref="Search"/> throws it, and the API turns it into a
    /// 401 or 403. Ask before <c>WithIdentity</c>, which hides a <c>me</c> clause.
    /// </summary>
    public static RedirectException AccessProblem(
        SongFilter filter, bool isAuthenticated, bool isPremium, IndexCapabilities read = null)
    {
        if (filter.Level != null && filter.Level != 0 && !isPremium)
        {
            return new RedirectException("RequiresPremium", PremiumRedirect.BonusContent());
        }

        // Sign-in: to resolve "me", and for any search that has to test songs in memory
        // (crawlers never start one of those builds)
        if (!isAuthenticated && (filter.UserFilter.HasIdentity || filter.NeedsPredicate(read)))
        {
            return new RedirectException("Login", filter);
        }

        return filter.UserFilter.ActivityCount > 1 && !isPremium
            ? new RedirectException("RequiresPremium", PremiumRedirect.ExtraActivity())
            : null;
    }

    public async Task<SearchResults> Search()
    {
        var problem = AccessProblem(Filter, IsAuthenticated, IsPremium, Read);
        if (problem != null)
        {
            throw problem;
        }

        var userFilter = Filter.UserFilter;
        if (!userFilter.IsEmpty)
        {
            if (userFilter.Ignored.Count > 0)
            {
                Trace.WriteLine($"SongSearch: ignored user clauses past the limits: " +
                    string.Join(";", userFilter.Ignored.Select(c => c.Query)));
            }

            var currentUser = UserName;
            Filter.User = Filter.WithIdentity(currentUser).User;

            // Other users' names are shown as their privacy asks, unless the requesting user is
            // an admin, who can view any user's songs regardless of that user's privacy setting
            if (!IsAdmin)
            {
                var temp = await UserMapper.AnonymizeFilter(Filter, UserManager, ServiceHealth, keep: currentUser);
                Filter.User = temp.User;
            }
        }

        var deanonymized = await UserMapper.DeanonymizeFilter(Filter, UserManager, ServiceHealth);
        Deanonymized = deanonymized;

        await LogSearch(Filter);

        try
        {
            // An index that doesn't run OData (the sandbox's SongIndexLocal) evaluates every user
            // clause itself
            if (SongIndex.AppliesODataFilters && deanonymized.NeedsPredicate(Read))
            {
                return await PredicateSearch(
                    SongIndex.AzureParmsFromFilter(deanonymized, PageSize, Read, appliesPredicate: true));
            }

            // Routed through the SongFilter overload (rather than flattening to SearchOptions
            // here as before) so index implementations that want the structured, already-parsed
            // query objects - see SongIndexLocal.Search in the sandbox - can use them directly
            // instead of re-deriving them from OData filter text. SongIndex's base implementation
            // still just flattens via AzureParmsFromFilter internally, so Azure-backed behavior
            // is unchanged.
            return await SongIndex.Search(deanonymized, PageSize, Filter.CruftFilter, Read);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Azure Search service is unavailable") ||
                                                   ex.Message.Contains("Client registration requires a TokenCredential"))
        {
            ServiceHealth?.MarkUnavailable("SearchService", $"Client error: {ex.Message}");
            return new SearchResults(Filter.SearchString ?? "", 0, 0, 1, PageSize ?? 25, [], new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
        }
    }

    /// <summary>
    /// The songs that match the filter's user clauses that OData can't decide (a vote without the
    /// UserVotes field, a tag held or removed). The clauses aren't in the index, so this runs
    /// through <see cref="FilteredSearchService"/>: <paramref name="options"/> (from the filter,
    /// with the push-down) narrows the stream and each song's own history decides.
    /// </summary>
    public async Task<SearchResults> PredicateSearch(SearchOptions options)
    {
        // The real names: the predicate reads the song's history, and a save invalidates by them
        var filter = (Deanonymized ?? Filter).WithIdentity(UserName);

        var predicate = filter.PostPredicate(SongIndex.DanceMusicService, Read);
        if (predicate == null)
        {
            return await SongIndex.Search(filter.AzureSearchText, options, Filter.CruftFilter);
        }

        return await PostFilteredSearch(options, predicate.Key, predicate.Users, predicate.Test);
    }

    /// <summary>
    /// Returns songs where at least one edit block is attributed to <paramref name="editorUser"/>
    /// and whose timestamp falls within [<paramref name="from"/>, <paramref name="to"/>], through
    /// <see cref="FilteredSearchService"/>.
    /// </summary>
    public async Task<SearchResults> EditedBySearch(SearchOptions options, string editorUser,
        DateTime from, DateTime to)
    {
        return await PostFilteredSearch(options,
            $"editedby:{editorUser}|{from:o}|{to:o}",
            string.IsNullOrWhiteSpace(editorUser) ? new HashSet<string>() : new HashSet<string> { editorUser },
            s => s.WasEditedBy(editorUser, from, to));
    }

    /// <summary>
    /// One page (from <paramref name="options"/>' Skip and Size) of the songs that match
    /// <paramref name="options"/> and pass <paramref name="predicate"/>, from a list that
    /// <see cref="FilteredSearchService"/> builds once and caches. <paramref name="predicateKey"/>
    /// names what the predicate tests; <paramref name="users"/> are the users whose edits change it.
    /// </summary>
    private async Task<SearchResults> PostFilteredSearch(SearchOptions options, string predicateKey,
        IReadOnlySet<string> users, Func<Song, bool> predicate)
    {
        var pageSize = options.Size ?? PageSize ?? 25;
        var searchText = Filter.AzureSearchText;

        var request = FilteredSearchRequest.Create(searchText, options, Filter.CruftFilter, predicateKey,
            predicate, users);

        try
        {
            return await FilteredSearch.SearchFrom(SongIndex, request, options.Skip ?? 0, pageSize,
                Filter.SearchString ?? "");
        }
        catch (Exception ex) when (IsUnavailable(ex) ||
                                   ex is SongListUnavailableException && IsUnavailable(ex.InnerException))
        {
            ServiceHealth?.MarkUnavailable("SearchService", $"Client error: {ex.Message}");
            return new SearchResults(Filter.SearchString ?? "", 0, 0, 1, pageSize, [], new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
        }
    }

    private static bool IsUnavailable(Exception ex) =>
        ex is InvalidOperationException &&
        (ex.Message.Contains("Azure Search service is unavailable") ||
         ex.Message.Contains("Client registration requires a TokenCredential"));

    public void Page()
    {
        if (Filter.Page.HasValue)
        {
            Filter.Page += 1;
        }
        else
        {
            Filter.Page = 2;
        }
    }

    internal async Task LogSearch(SongFilter filter)
    {
        // Crawler searches have no place in "My Searches" or search analytics, and every logged
        // search costs a Searches lookup (#504). Crawlers don't sign in, and the crawler lists
        // can match a real browser (a Chrome build named in CrawlerThrottle:AgentLimits), so a
        // signed-in user's searches are always logged
        if ((IsCrawler && !IsAuthenticated) || filter.IsEmptyUser(UserName) ||
            filter.Action == "customsearch")
        {
            return;
        }

        var filterString = filter.Normalize(UserName).ToString();

        var user = IsAuthenticated
            ? await UserManager.FindByNameAsync(UserName)
            : null;
        var userId = user?.Id;

        var now = DateTime.Now;

        var mostRecentPage = (filter.Page.HasValue && filter.Page.Value > 1) ? filter.Page : null;

        // Skip logging if database is unavailable
        if (ServiceHealth?.IsServiceHealthy("Database") == false)
        {
            return;
        }

        BackgroundTaskQueue.EnqueueTask(
            async (serviceScopeFactory, cancellationToken) =>
            {
                try
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<DanceMusicContext>();

                    // Seeks IX_Searches_QueryHash_ApplicationUserId rather than scanning the
                    // table, which every logged search did before (#504)
                    var old = await context.Searches.FirstOrDefaultAsync(
                        m4dModels.Search.SameSearch(userId, filterString), cancellationToken);

                    if (old != null)
                    {
                        old.Modified = now;
                        old.Count += 1;
                        if (userId != null)
                        {
                            old.MostRecentPage = mostRecentPage;
                        }
                    }
                    else
                    {
                        _ = await context.Searches.AddAsync(
                            new()
                            {
                                ApplicationUserId = userId,
                                Query = filterString,
                                // SQL Server computes it and ignores this; the in-memory
                                // provider the tests use doesn't, and stores it as given
                                QueryHash = m4dModels.Search.QueryKey(filterString),
                                Count = 1,
                                Created = now,
                                Modified = now,
                                MostRecentPage = userId != null ? mostRecentPage : null,
                            }, cancellationToken);
                    }

                    _ = await context.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(ex.Message);
                }
            });
    }

}
