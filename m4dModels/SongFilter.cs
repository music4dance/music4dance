using AutoMapper;

using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace m4dModels;

public class SongFilterProfile : Profile
{
    public SongFilterProfile()
    {
        _ = CreateMap<SongFilter, SongFilterSparse>();
        _ = CreateMap<SongFilterSparse, SongFilter>();
    }
}

public class SongFilterSparse
{
    public int Version { get; set; }
    public string Action { get; set; }
    public string SearchString { get; set; }
    public string Dances { get; set; }
    public string SortOrder { get; set; }
    public string Purchase { get; set; }
    public string User { get; set; }
    public decimal? TempoMin { get; set; }
    public decimal? TempoMax { get; set; }
    public int? LengthMin { get; set; }
    public int? LengthMax { get; set; }
    public int? Page { get; set; }
    public string Tags { get; set; }
    public int? Level { get; set; }
}

public class SongFilter
{
    internal const string CommaSeparator = ", ";

    protected static readonly List<PropertyInfo> PropertyInfo;

    private static readonly Dictionary<string, object> AltDefaults =
        new() { { "Action", "index" }, { "Dances", "all" }, { "Page", 1 } };

    private const int LatestVersion = 2;
    private const string NewerVersionDescription = "A search made with a newer version of music4dance";

    // A hyphen that isn't escaped as \-
    private static readonly Regex _cellSeparator = new(@"(?<!\\)-", RegexOptions.Compiled);
    private static readonly Regex _versionCell = new(@"^v([1-9][0-9]{0,3})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // The string as it was given, when IsNewerVersion
    private readonly string _newerVersion;
    private string _action;
    private decimal? _tempoMin;
    private decimal? _tempoMax;
    private int? _lengthMin;
    private int? _lengthMax;

    static SongFilter()
    {
        var info =
            typeof(SongFilter).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo = [.. info.Where(p => p.CanRead && p.CanWrite)];
    }

    public static SongFilter Create(bool nextVersion, string value = null)
    {
        return nextVersion ? new SongFilterNext(value) : new SongFilter(value);
    }

    public static SongFilter Create(bool nextVersion, RawSearch raw, string action = null)
    {
        return nextVersion ? new SongFilterNext(raw, action) : new SongFilter(raw, action);
    }

    // action-dances-sortorder-searchstring-purchase-user-tempomin-tempomax[-lengthmin-lengthmax]-page-tags-level
    protected SongFilter(string value = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Action = "Index";
            return;
        }

        var cells = SplitFilter(value);

        var idx = 0;

        var versionCell = _versionCell.Match(ReadCell(cells, 0) ?? "");
        Version = versionCell.Success ? int.Parse(versionCell.Groups[1].Value) : 1;
        if (Version > LatestVersion)
        {
            _newerVersion = value;
            return;
        }

        if (Version > 1)
        {
            idx += 1;
        }
        Action = ReadCell(cells, idx++);
        Dances = ReadCell(cells, idx++);
        SortOrder = ReadCell(cells, idx++);
        SearchString = ReadCell(cells, idx++);
        Purchase = ReadCell(cells, idx++);
        User = ReadCell(cells, idx++);
        TempoMin = ReadDecimal(cells, idx++);
        TempoMax = ReadDecimal(cells, idx++);
        if (TempoMin > TempoMax)
        {
            (TempoMin, TempoMax) = (TempoMax, TempoMin);
        }

        if (Version > 1)
        {
            LengthMin = ReadInt(cells, idx++);
            LengthMax = ReadInt(cells, idx++);
            if (LengthMin > LengthMax)
            {
                (LengthMin, LengthMax) = (LengthMax, LengthMin);
            }
        }

        Page = ReadInt(cells, idx++);
        Tags = ReadCell(cells, idx++);
        Level = ReadInt(cells, idx++);

        if (!IsRaw && Action.StartsWith("azure", StringComparison.OrdinalIgnoreCase))
        {
            Action = Action.Contains("advanced", StringComparison.OrdinalIgnoreCase)
                ? "Advanced"
                : "Index";
        }
    }

    public virtual SongFilter Clone()
    {
        return new SongFilter(ToString());
    }

    private static List<string> SplitFilter(string input)
    {
        return [.. _cellSeparator.Split(input).Select(s => s.Trim().Replace(@"\-", "-"))];
    }

    private static string ReadCell(List<string> cells, int index)
    {
        var ret = cells.Count > index ? cells[index] : null;
        return string.IsNullOrWhiteSpace(ret) || ret == "." ? null : ret;
    }

    private static decimal? ReadDecimal(List<string> cells, int index)
    {
        var s = ReadCell(cells, index);
        if (!string.IsNullOrWhiteSpace(s) && decimal.TryParse(s, out var d))
        {
            return d;
        }
        return null;
    }

    private static int? ReadInt(List<string> cells, int index)
    {
        var s = ReadCell(cells, index);
        if (!string.IsNullOrWhiteSpace(s) && int.TryParse(s, out var i))
        {
            return i;
        }
        return null;
    }

    protected SongFilter(RawSearch raw, string action = null)
    {
        Action = action ?? "azure+raw+" + (raw.IsLucene ? "lucene" : "");
        SearchString = raw.SearchText;
        Dances = raw.ODataFilter;
        SortOrder = raw.SortFields;
        Purchase = raw.Description;
        User = raw.SearchFields;
        Page = raw.Page;
        Tags = raw.Flags;
        Level = raw.CruftFilter == m4dModels.CruftFilter.NoCruft
            ? null
            : (int?)raw.CruftFilter;
    }

    public int Version { get; set; }

    /// <summary>
    /// True for a filter string in a version this build doesn't know: a search saved or shared by a
    /// later release that has since been rolled back. Nothing in it is parsed, <see cref="ToString"/>
    /// gives it back unchanged so it isn't lost, and compiling it throws
    /// <see cref="NewerFilterVersionException"/> rather than searching for everything.
    /// </summary>
    public bool IsNewerVersion => _newerVersion != null;

    public string Action
    {
        get => _action ?? "Index";
        set => _action = value;
    }

    public string Dances { get; set; }
    public string SortOrder { get; set; }
    public string SearchString { get; set; }
    public string Purchase { get; set; }
    public string User { get; set; }

    // A limit of 0 is no limit, as it is on the client
    public decimal? TempoMin
    {
        get => _tempoMin;
        set => _tempoMin = value == 0 ? null : value;
    }

    public decimal? TempoMax
    {
        get => _tempoMax;
        set => _tempoMax = value == 0 ? null : value;
    }

    public int? LengthMin
    {
        get => _lengthMin;
        set => _lengthMin = value == 0 ? null : value;
    }

    public int? LengthMax
    {
        get => _lengthMax;
        set => _lengthMax = value == 0 ? null : value;
    }

    public int? Page { get; set; }
    public string Tags { get; set; }
    public int? Level { get; set; }

    public string TargetAction => IsAzure ? "azuresearch" : Action;

    public bool TextSearch => !string.IsNullOrEmpty(SearchString);

    public string VueName
    {
        get
        {
            var action = Action.Equals("Advanced", StringComparison.OrdinalIgnoreCase)
                || Action.StartsWith("azure+raw", StringComparison.OrdinalIgnoreCase)
                    ? "index"
                    : Action.ToLowerInvariant();

            return action switch
            {
                "newmusic" => "new-music",
                _ => "song-index",
            };
        }
    }
    public bool DescriptionOverride => IsRaw && !string.IsNullOrWhiteSpace(Purchase);

    public virtual KeywordQuery KeywordQuery => new(SearchString);

    /// <summary>
    /// The search text to send to Azure: the user's text escaped (KeywordQuery.AzureSearch), or a
    /// raw admin search exactly as typed.
    /// </summary>
    public string AzureSearchText => IsRaw ? SearchString : KeywordQuery.AzureSearch;
    public virtual DanceQuery DanceQuery => new(IsRaw ? null : Dances);
    public virtual RawDanceQuery RawDanceQuery => new(Dances, Tags);
    /// <summary>
    /// Every clause of the User cell (see <see cref="m4dModels.UserFilter"/>). A raw search keeps
    /// its search fields in that cell, so it has none.
    /// </summary>
    public virtual UserFilter UserFilter => IsRaw ? UserFilter.Empty : UserFilter.Parse(User);

    /// <summary>
    /// The first clause of the User cell, for the callers that only make sense for one user;
    /// <see cref="UserFilter"/> has them all.
    /// </summary>
    public virtual UserQuery UserQuery => UserFilter.First;
    public virtual TagQuery TagQuery => new(Tags);
    public virtual SongSort SongSort => new(SortOrder, TextSearch);

    // The dance whose rating/tempo fields should be used instead of the aggregate/song-level
    // ones - either because exactly one (non-group) dance is selected, or because one of
    // several selected dances is explicitly marked as the target (DanceQuery.PrimaryDanceId).
    protected string SingleDanceId => IsRaw
        ? null
        : IsSingleDance
            ? DanceQuery?.DanceIds.FirstOrDefault()
            : DanceQuery?.PrimaryDanceId;

    public CruftFilter CruftFilter =>
        Level.HasValue ? (CruftFilter)Level.Value : CruftFilter.NoCruft;

    public virtual IList<string> ODataSort
    {
        get
        {
            if (IsRaw)
            {
                return string.IsNullOrEmpty(SortOrder) ? new List<string>() : SortOrder.Split(',', StringSplitOptions.RemoveEmptyEntries);
            }
            var sort = SongSort;

            if (sort.Id == SongSort.Tempo && SingleDanceId != null)
            {
                var order = sort.Descending ? "desc" : "asc";
                return [$"dance_{SingleDanceId}/{SongIndex.DanceTempoSubField} {order}"];
            }

            return sort.Id switch
            {
                SongSort.Dances => GetDanceSort(sort.Descending ? "asc" : "desc"),
                SongSort.Comments => ["Modified " + (sort.Descending ? "asc" : "desc")],
                _ => sort.OData,
            };
        }
    }

    private IList<string> GetDanceSort(string order)
    {
        return IsRaw
            ? RawDanceQuery?.ODataSort(order) ?? []
            : DanceQuery?.ODataSort(order) ?? [];
    }

    public bool IsSimple => !IsAdvanced;

    public bool IsAdvanced => string.Equals(
            Action.ToLower().Replace(' ', '+'),
            "azure+advanced", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Action, "advanced", StringComparison.OrdinalIgnoreCase) ||
        IsRaw;

    public bool IsLucene => Action.ToLower().Replace(' ', '+')
        .EndsWith("+lucene", StringComparison.OrdinalIgnoreCase);

    public bool IsRaw
    {
        get
        {
            var action = Action.ToLower().Replace(' ', '+');
            return action.StartsWith("azure+raw", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(action, "customsearch", StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsAzure =>
        Action.ToLower().StartsWith("azure", StringComparison.OrdinalIgnoreCase);

    // Purchase packs two independent service selections into one field: services the song
    // must be available on, and services it must NOT be available on. 'N' (unused by any
    // MusicService CID) separates them — "IS" means available on ITunes or Spotify, "NIS"
    // means available on neither, "SNR" means available on Spotify but not ISRC.
    private const char ExcludeSplit = 'N';

    public (string Include, string Exclude) SplitPurchase()
    {
        if (string.IsNullOrWhiteSpace(Purchase))
        {
            return (null, null);
        }

        var idx = Purchase.IndexOf(ExcludeSplit);
        return idx < 0
            ? (Purchase, null)
            : (idx == 0 ? null : Purchase[..idx], Purchase[(idx + 1)..]);
    }

    /// <summary>The other way: service letters to be on any of, and to be on none of</summary>
    public static string JoinPurchase(string include, string exclude)
    {
        var purchase = include + (string.IsNullOrEmpty(exclude) ? "" : $"{ExcludeSplit}{exclude}");
        return string.IsNullOrEmpty(purchase) ? null : purchase;
    }

    private static string BuildServiceClause(string services)
    {
        if (string.IsNullOrWhiteSpace(services))
        {
            return null;
        }

        var names = services.ToCharArray()
            .Where(c => MusicService.GetService(c) != null)
            .Select(c => MusicService.GetService(c).Name)
            .ToList();

        return names.Count == 0 ? null : string.Join(" or ", names.Select(n => $"Purchase/any(t: t eq '{n}')"));
    }

    public string ODataPurchase
    {
        get
        {
            var (include, exclude) = SplitPurchase();

            var includeClause = BuildServiceClause(include);
            var excludeClause = BuildServiceClause(exclude);

            var includeFilter = includeClause == null ? null : $"({includeClause})";
            var excludeFilter = excludeClause == null ? null : $"not ({excludeClause})";

            return CombineFilter(includeFilter, excludeFilter);
        }
    }

    public bool IsEmpty => EmptyExcept(["SortOrder"]);

    public bool IsEmptyPaged => EmptyExcept(["Page", "Action", "SortOrder"]);
    public bool IsEmptyBot => EmptyExcept(["Page", "Action"]);

    public bool IsEmptyDance =>
        EmptyExcept(["Page", "Action", "SortOrder", "Dances"]) &&
        GetDanceCount() < 2;

    public bool IsEmptyUser(string user) =>
        EmptyExcept(["Page", "Action", "SortOrder", "Dances", "User"]) &&
        !GetDanceIsComplex() &&
        UserFilter.IsDefault(user);

    public bool IsSingleDance
    {
        get
        {
            if (IsRaw) return false;
            var dances = DanceQuery?.Dances.ToList();
            return dances?.Count == 1 && dances[0] is not DanceLibrary.DanceGroup;
        }
    }
    public bool HasDances => GetDanceCount() > 0;

    private int GetDanceCount()
    {
        return IsRaw
            ? RawDanceQuery?.Dances.Count() ?? 0
            : DanceQuery?.Dances.Count() ?? 0;
    }

    private bool GetDanceIsComplex()
    {
        return IsRaw
            ? RawDanceQuery?.IsComplex ?? false
            : DanceQuery?.IsComplex ?? false;
    }

    public bool IsUserOnly =>
        EmptyExcept(["Page", "Action", "User"]);

    public bool IsDefault => EmptyExcept(["User"]);

    public string Description
    {
        get
        {
            // All [dance] songs [including the text "<SearchString>] [Available on [Amazon|ITunes|Spotify]
            //   [Including tags TI] [Excluding tags TX] [between Tempo Range] [between Length]
            //   [(liked|disliked|edited) by user] sorted by [Sort Order] from [High|low] to [low|high]
            // TOOD: If we pass in context, we can have user name + we can do better stuff with the tags...

            if (IsNewerVersion)
            {
                return NewerVersionDescription;
            }

            if (IsRaw)
            {
                return string.IsNullOrWhiteSpace(Purchase)
                    ? new RawSearch(this).ToString()
                    : Purchase;
            }

            var separator = " ";

            var danceQuery = DanceQuery;
            var prefix = "All " + danceQuery;

            var sb = new StringBuilder(prefix);

            if (!string.IsNullOrWhiteSpace(SearchString))
            {
                _ = sb.AppendFormat(" {0}", KeywordQuery.Description);
                separator = CommaSeparator;
            }

            var (purchaseInclude, purchaseExclude) = SplitPurchase();

            if (!string.IsNullOrWhiteSpace(purchaseInclude))
            {
                _ = sb.AppendFormat(
                    "{0}available on {1}", separator,
                    MusicService.FormatPurchaseFilter(purchaseInclude, " or "));
                separator = CommaSeparator;
            }

            if (!string.IsNullOrWhiteSpace(purchaseExclude))
            {
                _ = sb.AppendFormat(
                    "{0}not available on {1}", separator,
                    MusicService.FormatPurchaseFilter(purchaseExclude, " or "));
                separator = CommaSeparator;
            }

            _ = sb.Append(TagQuery.Description(ref separator));

            var tempoDanceName = SingleDanceId != null
                ? DanceLibrary.Dances.Instance.DanceFromId(SingleDanceId)?.Name
                : null;

            if (TempoMin.HasValue && TempoMax.HasValue)
            {
                var danceQualifier = tempoDanceName != null ? $"for {tempoDanceName} " : "";
                _ = sb.AppendFormat(
                    "{0}having {1}tempo between {2} and {3} beats per minute",
                    separator, danceQualifier, TempoMin.Value, TempoMax.Value);
            }
            else if (TempoMin.HasValue)
            {
                var danceQualifier = tempoDanceName != null ? $"for {tempoDanceName} " : "";
                _ = sb.AppendFormat(
                    "{0}having {1}tempo greater than {2} beats per minute", separator,
                    danceQualifier, TempoMin.Value);
            }
            else if (TempoMax.HasValue)
            {
                var danceQualifier = tempoDanceName != null ? $"for {tempoDanceName} " : "";
                _ = sb.AppendFormat(
                    "{0}having {1}tempo less than {2} beats per minute", separator,
                    danceQualifier, TempoMax.Value);
            }

            if (LengthMin.HasValue && LengthMax.HasValue)
            {
                _ = sb.AppendFormat(
                    "{0}having length between {1} and {2} seconds",
                    separator, LengthMin.Value, LengthMax.Value);
            }
            else if (LengthMin.HasValue)
            {
                _ = sb.AppendFormat(
                    "{0}having length greater than {1} seconds", separator,
                    LengthMin.Value);
            }
            else if (LengthMax.HasValue)
            {
                _ = sb.AppendFormat(
                    "{0}having length less than {1} seconds", separator,
                    LengthMax.Value);
            }

            var noUserFilter = Clone();
            noUserFilter.Action = null;
            noUserFilter.User = null;
            noUserFilter.Dances = null;
            var trivialUser = noUserFilter.IsEmpty;

            _ = sb.Append(UserFilter.Description(trivialUser));
            _ = sb.Append('.');

            _ = sb.Append(SongSort.Description);

            // Only called out when a scope dance is explicitly picked among several selected
            // dances - the implicit single-dance case is already obvious from the "All X songs"
            // prefix above (guarded by !IsSingleDance), and the tempo qualifier above already
            // names it when a tempo range is set (guarded by !TempoMin/!TempoMax), so this only
            // fills the gap for an unscoped rating/tempo sort with 2+ dances selected.
            var scopeDanceId = !IsSingleDance ? DanceQuery?.PrimaryDanceId : null;
            if (scopeDanceId != null && !TempoMin.HasValue && !TempoMax.HasValue &&
                SongSort.Id is SongSort.Dances or SongSort.Tempo)
            {
                var scopeDanceName = DanceLibrary.Dances.Instance.DanceFromId(scopeDanceId)?.Name;
                if (scopeDanceName != null)
                {
                    _ = sb.AppendFormat(" Using {0} for rating and tempo.", scopeDanceName);
                }
            }

            return sb.ToString().Trim();
        }
    }

    public string ShortDescription
    {
        get
        {
            if (IsNewerVersion)
            {
                return NewerVersionDescription;
            }

            if (IsRaw)
            {
                return string.IsNullOrWhiteSpace(Purchase)
                    ? new RawSearch(this).ToString()
                    : Purchase;
            }

            var sb = new StringBuilder();
            var dances = GetDanceShortDescription();
            if (!string.IsNullOrWhiteSpace(dances))
            {
                _ = sb.AppendFormat("{0}: ", dances);
            }

            if (TextSearch)
            {
                _ = sb.AppendFormat("{0} ", KeywordQuery.ShortDescription);
            }

            if (TempoMin.HasValue && TempoMax.HasValue)
            {
                _ = sb.AppendFormat(
                    "Between {0} and {1} beats per minute", TempoMin.Value,
                    TempoMax.Value);
            }
            else if (TempoMin.HasValue)
            {
                _ = sb.AppendFormat("Tempo > {0} beats per minute", TempoMin.Value);
            }
            else if (TempoMax.HasValue)
            {
                _ = sb.AppendFormat("Tempo < {0} beats per minute", TempoMax.Value);
            }

            if (LengthMax.HasValue && LengthMin.HasValue)
            {
                _ = sb.AppendFormat(
                    "Between {0} and {1} seconds", LengthMin.Value,
                    LengthMax.Value);
            }
            else if (LengthMin.HasValue)
            {
                _ = sb.AppendFormat("Length > {0} seconds", LengthMin.Value);
            }
            else if (LengthMax.HasValue)
            {
                _ = sb.AppendFormat("Length < {0} seconds", LengthMax.Value);
            }

            if (SongSort.Id == SongSort.Comments)
            {
                _ = sb.Append("only including songs with comments");
            }
            var endsWithDancePrefix = sb.Length >= 2 && sb[^2] == ':' && sb[^1] == ' ';
            if (sb.Length > 0)
            {
                if (!endsWithDancePrefix)
                {
                    _ = sb.Append(". ");
                }
            }

            var sortDescription = endsWithDancePrefix
                ? SongSort.Description.TrimStart()
                : SongSort.Description;

            _ = sb.Append(sortDescription);

            return sb.ToString().Trim();
        }
    }

    public string Filename => ShortDescription.Replace(".", "").Replace(":", "-");

    private string GetDanceShortDescription()
    {
        return IsRaw
            ? RawDanceQuery?.ShortDescription ?? string.Empty
            : DanceQuery?.ShortDescription ?? string.Empty;
    }

    public SongFilter Normalize(string userName)
    {
        var clone = Clone();

        // One spelling, so a logged search reads the same however the filter in the URL cased its
        // action. Matching doesn't need it: the Searches lookup ignores case (#504)
        if (string.Equals(clone.Action, "index", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clone.Action, "advanced", StringComparison.OrdinalIgnoreCase))
        {
            clone.Action = "Advanced";
        }

        var userFilter = clone.UserFilter;
        if (userFilter.IsDefault(userName))
        {
            clone.User = null;
        }
        else if (!userFilter.IsEmpty)
        {
            clone.User = userFilter.ToString();
        }
        clone.Page = null;

        return clone;
    }

    public static SongFilter GetDefault(string userName)
    {
        return userName == null
            ? new SongFilter()
            : new SongFilter($"Index-----\\-{userName}|h");
    }

    /// <summary>
    /// True for the names CreateCustomSearchFilter knows; it throws for anything else.
    /// </summary>
    public static bool IsCustomSearchName(string name) => CustomSearch.Find(name) != null;

    /// <summary>
    /// True for no dance or a dance name (any case) CreateCustomSearchFilter knows; it throws for
    /// anything else.
    /// </summary>
    public static bool IsCustomSearchDance(string dance) =>
        string.IsNullOrWhiteSpace(dance) || DanceLibrary.Dances.Instance.DanceFromName(dance) != null;

    /// <summary>
    /// The raw filter for a custom search page. Its sort is dance votes, which is what Azure can
    /// do; the page itself is ranked by how many users tagged each song (RankedSearchService),
    /// so this filter's sort only shows when something runs it directly.
    /// </summary>
    public virtual SongFilter CreateCustomSearchFilter(string name = "holiday", string dance = null, int page = 1)
    {
        name = string.IsNullOrWhiteSpace(name) ? "holiday" : name;
        var search = CustomSearch.Find(name) ?? throw new Exception($"Unknown holiday: {name}");

        DanceLibrary.DanceObject d = null;
        if (!string.IsNullOrWhiteSpace(dance))
        {
            // DanceTags holds the canonical name and eq is case-sensitive, so ?dance=quickstep
            // has to filter on "Quickstep"
            d = DanceLibrary.Dances.Instance.DanceFromName(dance)
                ?? throw new ArgumentOutOfRangeException(nameof(dance), dance, "Unknown dance");
        }

        return new SongFilter(
            new RawSearch
            {
                ODataFilter = search.ODataFilterFor(d),
                SortFields = $"dance_{d?.Id ?? "ALL"}/Votes desc",
                Page = page,
                Flags = d == null ? "" : "singleDance"
            },
            "customsearch"
        );
    }

    public string GetCommentsFilter()
    {
        return SongSort.Id == SongIndex.CommentsField ? "Comments/any()" : null;
    }

    public bool Anonymize(string user)
    {
        return SwapUser(UserQuery.IdentityUser, user);
    }

    public bool Deanonymize(string user)
    {
        return SwapUser(user, UserQuery.IdentityUser);
    }

    /// <summary>
    /// The filter as OData. <paramref name="read"/> says which optional index fields the user
    /// filter can be read for (null: none); a caller that gets a non-null
    /// <see cref="PostPredicate"/> for the same <paramref name="read"/> has to apply it, since the
    /// OData then only narrows the search to a superset.
    /// </summary>
    public virtual string GetOdataFilter(DanceMusicCoreService dms, IndexCapabilities read = null)
    {
        if (IsNewerVersion)
        {
            throw new NewerFilterVersionException(Version);
        }

        var usingSingleDanceTempo = SingleDanceId != null &&
            (TempoMin.HasValue || TempoMax.HasValue || SongSort.Id == SongSort.Tempo);

        var tempoFieldPath = usingSingleDanceTempo
            ? $"dance_{SingleDanceId}/{SongIndex.DanceTempoSubField}"
            : Song.TempoField;

        return BuildOdataFilter(dms, tempoFieldPath, read);
    }

    /// <summary>
    /// The user clauses OData can't decide, as an in-memory test; null when there are none. Read
    /// with the same <paramref name="read"/> as <see cref="GetOdataFilter"/>. Names must be real
    /// (deanonymized, <c>me</c> resolved).
    /// </summary>
    public UserFilterPredicate PostPredicate(DanceMusicCoreService dms, IndexCapabilities read = null) =>
        IsRaw ? null : UserFilter.PostPredicate(m4dModels.UserFilter.SafeTagManager(dms), DanceQuery.Dances, read);

    /// <summary>
    /// A copy with every <c>me</c> in the User cell resolved to <paramref name="userName"/>; this
    /// filter itself when there is none, or no user to resolve it to (a <c>me</c> clause then
    /// filters nothing).
    /// </summary>
    public SongFilter WithIdentity(string userName)
    {
        var userFilter = UserFilter;
        if (string.IsNullOrWhiteSpace(userName) || !userFilter.HasIdentity)
        {
            return this;
        }

        var clone = Clone();
        clone.User = userFilter.MapUsers(u =>
            string.Equals(u, UserQuery.IdentityUser, StringComparison.OrdinalIgnoreCase) ? userName : u).ToString();
        return clone;
    }

    /// <summary>True when <see cref="PostPredicate"/> isn't null.</summary>
    public bool NeedsPredicate(IndexCapabilities read = null) =>
        !IsRaw && UserFilter.NeedsPredicate(DanceQuery.Dances, read);

    protected string BuildOdataFilter(DanceMusicCoreService dms, string tempoFieldPath,
        IndexCapabilities read = null)
    {
        if (string.IsNullOrWhiteSpace(tempoFieldPath))
        {
            throw new ArgumentException("tempoFieldPath must be provided", nameof(tempoFieldPath));
        }

        var numericSortFieldPath = SongSort.Id == SongSort.Tempo
            ? tempoFieldPath
            : SongSort.Id;

        var odata = SongSort.Numeric
            ? $"({numericSortFieldPath} ne null) and ({numericSortFieldPath} ne 0)"
            : null;

        odata = CombineFilter(odata, GetDanceODataFilter(dms));
        odata = CombineFilter(odata, IsRaw ? null : UserFilter.GetODataFilter(dms, DanceQuery.Dances, read));

        if (TempoMin.HasValue)
        {
            var tempoMin = TempoMin.Value % 1M < (decimal).0001 ? TempoMin - .5M : TempoMin;
            odata = (odata == null ? "" : odata + " and ") + $"({tempoFieldPath} ge {tempoMin})";
        }

        if (TempoMax.HasValue)
        {
            var tempoMax = TempoMax.Value % 1M < (decimal).0001 ? TempoMax + .5M : TempoMax;
            odata = (odata == null ? "" : odata + " and ") + $"({tempoFieldPath} le {tempoMax})";
        }

        if (LengthMin.HasValue)
        {
            odata = (odata == null ? "" : odata + " and ") + $"(Length ge {LengthMin})";
        }

        if (LengthMax.HasValue)
        {
            odata = (odata == null ? "" : odata + " and ") + $"(Length le {LengthMax})";
        }

        odata = CombineFilter(odata, ODataPurchase);
        odata = CombineFilter(odata, TagQuery.GetODataFilter(dms));
        odata = CombineFilter(odata, GetCommentsFilter());

        return odata;
    }

    private string GetDanceODataFilter(DanceMusicCoreService dms)
    {
        return IsRaw
            ? RawDanceQuery?.GetODataFilter(dms)
            : DanceQuery?.GetODataFilter(dms, CruftFilter.HasFlag(CruftFilter.UnconfirmedDances));
    }

    private static string CombineFilter(string existing, string newData)
    {
        if (newData == null) return existing;

        return (existing == null ? "" : existing + " and ") + newData;
    }

    public override string ToString()
    {
        if (IsNewerVersion)
        {
            return _newerVersion;
        }

        var version = Version == 2 ? "v2-" : "";
        var length = Version == 2 ? $"{Format(LengthMin.ToString())}-{Format(LengthMax.ToString())}-" : "";
        var ret = $"{version}{Action}-{Format(Dances)}-{Format(SortOrder)}-{Format(SearchString)}-{Format(Purchase)}-{Format(User)}-" +
            $"{Format(TempoMin.ToString())}-{Format(TempoMax.ToString())}-{length}{Format(Page.ToString())}-{Format(Tags)}-{Format(Level.ToString())}";
        var clean = ret.TrimEnd(['.', '-']);
        return string.Equals(clean, "index", StringComparison.OrdinalIgnoreCase) ? "" : clean;
    }

    private string Format(string s) => string.IsNullOrWhiteSpace(s)
            ? "."
            : s.Contains('-') ? s.Replace("-", @"\-") : s;

    public string ToJson()
    {
        using var stream = new MemoryStream();
        var serializer = new DataContractJsonSerializer(typeof(SongFilter));
        serializer.WriteObject(stream, this);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private bool EmptyExcept(IEnumerable<string> properties)
    {
        if (IsNewerVersion)
        {
            return false;
        }

        var props = new List<string>(properties)
        {
            "Version"
        };
        return !PropertyInfo
            .Where(pi => !props.Contains(pi.Name)).Select(t => new { n = t.Name, v = t.GetValue(this) })
            .Any(o => o.v != null && !IsAltDefault(o.v, o.n));
    }

    // Clause by clause, matching whole names, so a name that contains oldUser is left alone
    private bool SwapUser(string newUser, string oldUser)
    {
        if (string.IsNullOrWhiteSpace(User) || string.IsNullOrWhiteSpace(oldUser) || IsRaw)
        {
            return false;
        }

        var userFilter = UserFilter;
        if (!userFilter.Clauses.Any(c => string.Equals(c.UserName, oldUser, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        User = userFilter.MapUsers(
            u => string.Equals(u, oldUser, StringComparison.OrdinalIgnoreCase) ? newUser : u).ToString();
        return true;
    }

    private static bool IsAltDefault(object o, string name)
    {

        return AltDefaults.TryGetValue(name, out var value) && (value is string s
            ? string.Equals(o as string, s, StringComparison.InvariantCultureIgnoreCase)
            : Equals(o, value));
    }
}
