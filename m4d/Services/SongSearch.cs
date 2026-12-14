using Azure.Search.Documents;
using DanceLibrary;

using m4d.Services.ServiceHealth;
using m4d.Utilities;

using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

using System.Diagnostics;

namespace m4d.Services;

public class SongSearch(SongFilter filter, string userName, bool isPremium, SongIndex songIndex,
    UserManager<ApplicationUser> userManager, IBackgroundTaskQueue backgroundTaskQueue,
    ServiceHealthManager serviceHealth = null, int? pageSize = null, bool isAdmin = false,
    FilteredSearchService filteredSearch = null)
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

    // Without the shared service (tests, a caller that has none) a list lives as long as this
    // SongSearch, so paging it still streams the search only once
    private FilteredSearchService FilteredSearch { get; } = filteredSearch ??
        new FilteredSearchService(Microsoft.Extensions.Logging.Abstractions.NullLogger<FilteredSearchService>.Instance);

    private bool IsAuthenticated => !string.IsNullOrWhiteSpace(UserName);

    // The filter with real user names, set by Search. Filter's user may be anonymized for display
    private SongFilter Deanonymized { get; set; }

    public async Task<SearchResults> Search()
    {
        if (Filter.Level != null && Filter.Level != 0 && !IsPremium)
        {
            throw new RedirectException("RequiresPremium");
        }

        var userQuery = Filter.UserQuery;
        var currentUser = UserName;
        if (!userQuery.IsEmpty)
        {
            if (userQuery.IsIdentity)
            {
                if (IsAuthenticated)
                {
                    Filter.User = new UserQuery(userQuery, currentUser).Query;
                }
                else
                {
                    throw new RedirectException("Login", Filter);
                }
            }
            else if (!string.Equals(currentUser, userQuery.UserName))
            {
                // In this case we want to intentionally overwrite the incoming filter,
                // unless the requesting user is an admin — admins can view any user's songs
                // regardless of that user's privacy setting.
                if (!IsAdmin)
                {
                    var temp = await UserMapper.AnonymizeFilter(Filter, UserManager, ServiceHealth);
                    Filter.User = temp.User;
                }
            }
        }

        var deanonymized = await UserMapper.DeanonymizeFilter(Filter, UserManager, ServiceHealth);
        Deanonymized = deanonymized;

        await LogSearch(Filter);

        if (userQuery.IsVoted && Filter.DanceQuery.Dances.Any())
        {
            var p = SongIndex.AzureParmsFromFilter(deanonymized, PageSize);
            return await VoteSearch(p);
        }

        try
        {
            // Routed through the SongFilter overload (rather than flattening to SearchOptions
            // here as before) so index implementations that want the structured, already-parsed
            // query objects - see SongIndexLocal.Search in the sandbox - can use them directly
            // instead of re-deriving them from OData filter text. SongIndex's base implementation
            // still just flattens via AzureParmsFromFilter internally, so Azure-backed behavior
            // is unchanged.
            return await SongIndex.Search(deanonymized, PageSize, Filter.CruftFilter);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Azure Search service is unavailable") ||
                                                   ex.Message.Contains("Client registration requires a TokenCredential"))
        {
            ServiceHealth?.MarkUnavailable("SearchService", $"Client error: {ex.Message}");
            return new SearchResults(Filter.SearchString ?? "", 0, 0, 1, PageSize ?? 25, [], new Dictionary<string, IList<Azure.Search.Documents.Models.FacetResult>>());
        }
    }

    /// <summary>
    /// Songs the filter's user voted for (or against) in any of the filter's dances, groups
    /// expanded to their members. The vote isn't in the index, so this runs through
    /// <see cref="FilteredSearchService"/>: <paramref name="options"/> (from the filter) narrows
    /// the stream and each song's own ratings decide.
    /// </summary>
    public async Task<SearchResults> VoteSearch(SearchOptions options)
    {
        // The real name: the predicate reads the song's history, and a save invalidates by it
        var userQuery = (Deanonymized ?? Filter).UserQuery;
        var vote = userQuery.IsUpVoted ? 1 : -1;
        var user = userQuery.IsIdentity ? UserName : userQuery.UserName;
        var voteDances = Dances.Instance
            .ExpandGroups(Filter.DanceQuery.Dances)
            .GroupBy(d => d.Id)
            .Select(g => g.First())
            .ToList();
        var danceIds = string.Join(",", voteDances.Select(d => d.Id).Order(StringComparer.Ordinal));
        return await PostFilteredSearch(options, $"vote:{user}|{vote}|{danceIds}", user,
            s => voteDances.Any(d => s.NormalizedUserDanceRating(user, d.Id) == vote));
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
            $"editedby:{editorUser}|{from:o}|{to:o}", editorUser,
            s => s.WasEditedBy(editorUser, from, to));
    }

    /// <summary>
    /// One page (from <paramref name="options"/>' Skip and Size) of the songs that match
    /// <paramref name="options"/> and pass <paramref name="predicate"/>, from a list that
    /// <see cref="FilteredSearchService"/> builds once and caches. <paramref name="predicateKey"/>
    /// names what the predicate tests; <paramref name="user"/> is the user whose edits change it.
    /// </summary>
    private async Task<SearchResults> PostFilteredSearch(SearchOptions options, string predicateKey,
        string user, Func<Song, bool> predicate)
    {
        var pageSize = options.Size ?? PageSize ?? 25;
        var searchText = Filter.AzureSearchText;

        // Everything that decides which songs stream, and in what order: not the page
        var key = string.Join("|",
            searchText ?? "", options.Filter ?? "", string.Join(",", options.OrderBy),
            options.QueryType?.ToString() ?? "", options.SearchMode?.ToString() ?? "",
            string.Join(",", options.SearchFields), options.ScoringProfile ?? "",
            string.Join(",", options.ScoringParameters), predicateKey);
        var request = new FilteredSearchRequest(key, searchText, options, Filter.CruftFilter, predicate,
            string.IsNullOrWhiteSpace(user) ? new HashSet<string>() : new HashSet<string> { user });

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
        if (filter.IsEmptyUser(UserName) || filter.Action == "customsearch")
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

                    var old = await context.Searches.FirstOrDefaultAsync(s => s.ApplicationUserId == userId && s.Query == filterString, cancellationToken: cancellationToken);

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
