using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;

using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Configuration;

using System.Collections.Concurrent;
using System.Diagnostics;

namespace m4dModels;

public interface ISearchServiceManager
{
    SearchServiceInfo GetInfo(string id = null);
    string DefaultId { get; set; }
    IEnumerable<string> GetAvailableIds();
    string RawEnvironment { get; }
    int CodeVersion { get; }
    int ConfigVersion { get; set; }
    bool NextVersion { get; }
    bool HasNextVersion { get; }
    bool HasId(string id);
    SongFilter GetSongFilter(string filter = null);
    SongFilter GetSongFilter(RawSearch raw, string action = null);
    void RedirectToUpdate();
    string CurrentIndexName { get; }
    bool HasNextIndex { get; }
    string NextIndexName { get; }

    /// <summary>
    /// Called by SongIndex after a successful live Azure Search call, so a host tracking
    /// service health (e.g. m4d's ServiceHealthManager) can clear a prior "unavailable" mark as
    /// soon as the service actually responds again, without SongIndex/m4dModels needing to
    /// reference that layer directly. No-op by default - only SearchServiceManager wires it up.
    /// </summary>
    void ReportSearchSuccess() { }

    /// <summary>
    /// Called by SongIndex after it saves songs to the index, so a host caching search results
    /// (m4d's FilteredSearchService) can drop what the saves change, without m4dModels needing to
    /// reference that layer. No-op by default.
    /// </summary>
    void ReportSongsSaved(IReadOnlyCollection<Song> songs) { }

    /// <summary>Adds a handler <see cref="ReportSongsSaved"/> calls. No-op by default.</summary>
    void AddSongsSavedHandler(Action<IReadOnlyCollection<Song>> handler) { }
}

public class SearchServiceManager : ISearchServiceManager
{
    public static readonly string ExperimentalId = "SongIndexExperimental";
    public static readonly string ProductionId = "SongIndexProd";

    /// <summary>
    /// Set by the host's composition root to bridge search-success signals to its own service
    /// health tracking. Defaults to a no-op for hosts that don't track service health.
    /// </summary>
    public Action OnSearchSuccess { get; set; } = () => { };

    public void ReportSearchSuccess() => OnSearchSuccess();

    private event Action<IReadOnlyCollection<Song>> SongsSaved;

    public void AddSongsSavedHandler(Action<IReadOnlyCollection<Song>> handler) => SongsSaved += handler;

    public void ReportSongsSaved(IReadOnlyCollection<Song> songs) => SongsSaved?.Invoke(songs);

    public SearchServiceManager(IConfiguration configuration,
        IAzureClientFactory<SearchClient> searchFactory,
        IAzureClientFactory<SearchIndexClient> searchIndexFactory)
    {
        _info = [];

        foreach (var section in configuration.GetChildren()
            .Where(s => s.GetChildren().Any(
                child => child.Key.Equals("indexname", StringComparison.OrdinalIgnoreCase) &&
                child.Value.StartsWith("songs-"))))
        {
            var parts = section.Key.Split('-');
            var baseName = parts[0].Trim();
            var ver = parts.Length > 1 ? int.Parse(parts[1]) : CodeVersion + 1;
            var indexName = section["indexname"];

            if (_info.TryGetValue(baseName, out var existingInfo))
            {
                existingInfo.AddVersion(ver, indexName);
            }
            else
            {
                _info[baseName] = new SearchServiceInfo(
                    baseName, ver, indexName, searchFactory, searchIndexFactory, this);
            }

        }
        var env = configuration["SEARCHINDEX"];
        if (string.IsNullOrEmpty(env))
        {
            DefaultId = ProductionId;
        }
        else
        {
            DefaultId = env;
            RawEnvironment = env;
        }

        var versionString = configuration["SEARCHINDEXVERSION"];
        if (string.IsNullOrEmpty(env) || !int.TryParse(versionString, out var version))
        {
            ConfigVersion = CodeVersion;
        }
        else
        {
            // Never allow configuration to force a schema version older than this build.
            // This prevents deploy-time env drift from pinning active index routing to stale schemas.
            ConfigVersion = Math.Max(version, CodeVersion);
        }
        if (DefaultId == ExperimentalId)
        {
            ConfigVersion += 1;
        }
    }

    public SearchServiceInfo GetInfo(string id = null)
    {
        if (id is null or "default")
        {
            id = DefaultId;
        }

        return _info[id];
    }

    public IEnumerable<string> GetAvailableIds()
    {
        return [.. _info.Keys];
    }
    public bool HasId(string id)
    {
        return _info.ContainsKey(id);
    }

    public SongFilter GetSongFilter(string filter = null)
    {
        return SongFilter.Create(NextVersion, filter);
    }

    public SongFilter GetSongFilter(RawSearch raw, string action = null)
    {
        return SongFilter.Create(NextVersion, raw, action);
    }

    public string DefaultId
    {
        get => _defaultId; set
        {
            if (_defaultId == ExperimentalId)
            {
                ConfigVersion -= 1;
            }
            _defaultId = value;
            if (value == ExperimentalId)
            {
                ConfigVersion += 1;
            }
        }
    }
    public int CodeVersion => 3;
    public bool HasNextVersion =>
      CodeVersion == ConfigVersion &&
      GetInfo().HasNextVersion;

    // True when appsettings has an explicit CodeVersion+1 entry for the current index id.
    public bool HasNextIndex => GetInfo().HasNextVersion;

    public int ConfigVersion { get; set; }

    public bool NextVersion => ConfigVersion > CodeVersion;

    public string CurrentIndexName => GetInfo().IndexName;
    public string NextIndexName => GetInfo().NextIndexName;

    public string RawEnvironment { get; }
    public void RedirectToUpdate()
    {
        ConfigVersion = CodeVersion + 1;
    }

    private readonly Dictionary<string, SearchServiceInfo> _info;
    private string _defaultId;
}

public class SearchServiceInfo(string id, int version, string name,
    IAzureClientFactory<SearchClient> clientFactory, IAzureClientFactory<SearchIndexClient> clientIndexFactory,
    ISearchServiceManager manager)
{
    public string Id { get; } = id;
    public string Abbr
    {
        get
        {
            if (string.IsNullOrEmpty(Id))
                return string.Empty;
            var lastUpper = Id.Reverse().FirstOrDefault(char.IsUpper);
            return lastUpper != default
                ? lastUpper.ToString().ToLowerInvariant()
                : Id[..1].ToLowerInvariant();
        }
    }

    public void AddVersion(int version, string name)
    {
        _versionedNames[version] = name;
    }

    public SearchClient GetSearchClient(bool isNext) =>
        clientFactory.CreateClient(GetVersionedId(isNext));

    private SearchIndexClient GetSearchIndexClient(bool isNext) =>
        clientIndexFactory.CreateClient("SongIndex");

    public async Task<SearchIndex> GetIndexAsync(bool isNext, CancellationToken cancellationToken = default)
    {
        return await GetSearchIndexClient(isNext)
            .GetIndexAsync(GetVersionedName(isNext), cancellationToken);
    }

    public SearchIndex BuildIndex(
        List<SearchField> fields,
        IList<SearchSuggester> suggesters = null,
        IList<ScoringProfile> scoringProfiles = null,
        string defaultScoringProfile = null,
        bool? isNext = null
        )
    {
        var index = new SearchIndex(GetVersionedName(isNext), fields);
        index.Suggesters.AddRange(suggesters ?? []);
        index.ScoringProfiles.AddRange(scoringProfiles ?? []);
        index.DefaultScoringProfile = defaultScoringProfile;
        return index;
    }

    /// <summary>
    /// How long a successfully read index schema is trusted. Short enough that every app instance
    /// notices a newly added field without a restart - see
    /// architecture/songs/individual-artists.md §5.2.
    /// </summary>
    public static TimeSpan SchemaCacheDuration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The longest one schema read may take, retries included. The read runs on page requests
    /// (the artist page asks whether the index has Artists), and the SearchIndexClient has no
    /// circuit breaker and keeps the SDK's 100 s attempts: in the 2026-12-25 Search outage, artist
    /// pages waited 405 s for it while every query failed fast.
    /// </summary>
    public static TimeSpan SchemaReadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after its last successful read a schema may still stand in for a failed read. Caps
    /// the staleness: a reset made elsewhere (another instance, the portal) never clears this
    /// instance's cache, so an outage mustn't keep a field alive indefinitely.
    /// </summary>
    public static TimeSpan MaxStaleSchemaAge { get; set; } = TimeSpan.FromMinutes(20);

    private static readonly TimeSpan SchemaFailureCacheDuration = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (HashSet<string> Fields, DateTime ExpiresAt, DateTime ReadAt)> _schemaCache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<HashSet<string>>>> _schemaReads = new();
    private readonly object _schemaLock = new();
    private int _schemaGeneration;

    /// <summary>
    /// True when the live index has a top-level field with this name. Lets code roll out additive
    /// fields incrementally instead of through a versioned index migration. Reports false when the
    /// schema can't be read - omitting a field is always safe, writing an unknown one fails the batch.
    /// </summary>
    public async Task<bool> HasFieldAsync(string fieldName, bool isNext)
    {
        var indexName = GetVersionedName(isNext);
        if (_schemaCache.TryGetValue(indexName, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
        {
            return cached.Fields.Contains(fieldName);
        }

        var generation = Volatile.Read(ref _schemaGeneration);
        try
        {
            var fields = await ReadSchemaAsync(indexName, isNext);
            var now = DateTime.UtcNow;
            _ = StoreSchema(indexName, generation, (fields, now + SchemaCacheDuration, now));
            return fields.Contains(fieldName);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"HasFieldAsync({indexName}, {fieldName}) failed: {ex.Message}");
            var now = DateTime.UtcNow;
            // The last schema actually read is a better answer than "no fields", for a while: a
            // field only goes away when the index is reset. Not after a 404 (the index is gone),
            // not past MaxStaleSchemaAge (a reset elsewhere doesn't clear this cache), and not if
            // this cache was cleared while the read ran (a reset here)
            if (cached.Fields is { Count: > 0 } && now < cached.ReadAt + MaxStaleSchemaAge
                && ex is not RequestFailedException { Status: 404 }
                && StoreSchema(indexName, generation, (cached.Fields, now + SchemaFailureCacheDuration, cached.ReadAt)))
            {
                return cached.Fields.Contains(fieldName);
            }
            // A throttled or timed-out read is transient, so the next caller asks again rather
            // than trusting "no fields" for a minute: an upload built from that drops fields the
            // index has
            if (ex is not (RequestFailedException { Status: 503 or 429 } or OperationCanceledException))
            {
                _ = StoreSchema(indexName, generation, ([], now + SchemaFailureCacheDuration, DateTime.MinValue));
            }
            return false;
        }
    }

    // One read per index at a time: callers that arrive while it runs share it, so an outage costs
    // each of them at most one SchemaReadTimeout, not a read of their own
    private async Task<HashSet<string>> ReadSchemaAsync(string indexName, bool isNext)
    {
        var read = _schemaReads.GetOrAdd(indexName, _ => new Lazy<Task<HashSet<string>>>(async () =>
        {
            using var timeout = new CancellationTokenSource(SchemaReadTimeout);
            var index = await GetIndexAsync(isNext, timeout.Token);
            return index.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        }));
        try
        {
            return await read.Value;
        }
        finally
        {
            _ = _schemaReads.TryRemove(new KeyValuePair<string, Lazy<Task<HashSet<string>>>>(indexName, read));
        }
    }

    // Writes only if nothing cleared the cache since the read began: a read that started before a
    // reset mustn't put the pre-reset schema back
    private bool StoreSchema(string indexName, int generation,
        (HashSet<string> Fields, DateTime ExpiresAt, DateTime ReadAt) entry)
    {
        lock (_schemaLock)
        {
            if (generation != _schemaGeneration)
            {
                return false;
            }
            _schemaCache[indexName] = entry;
            return true;
        }
    }

    public void InvalidateSchemaCache()
    {
        lock (_schemaLock)
        {
            _schemaGeneration++;
            _schemaCache.Clear();
            _schemaReads.Clear();
        }
    }

    /// <summary>
    /// When this instance will next re-read the live index schema, or null if it holds no cached
    /// view. Surfaced on Admin -> Search Index so the wait after adding a field (see
    /// architecture/runbooks/artist-index-operations.md) is something to read rather than guess at.
    /// </summary>
    public DateTime? SchemaCacheExpiry(bool isNext) =>
        _schemaCache.TryGetValue(GetVersionedName(isNext), out var cached) ? cached.ExpiresAt : null;

    // Every method below changes the live schema, so each drops the cached view of it. Without
    // this, resetting an index and immediately reloading it reads a pre-reset answer and uploads
    // documents that omit fields the new index actually has - see individual-artists.md §5.2.
    public async Task<Response> DeleteIndexAsync(bool isNext)
    {
        var client = GetSearchIndexClient(isNext);
        InvalidateSchemaCache();
        return await client.DeleteIndexAsync(GetVersionedName(isNext), CancellationToken.None);
    }

    public async Task<Response<SearchIndex>> CreateIndexAsync(SearchIndex index, bool isNext)
    {
        var client = GetSearchIndexClient(isNext);
        InvalidateSchemaCache();
        return await client.CreateIndexAsync(index);
    }

    public async Task<Response<SearchIndex>> CreateOrUpdateIndexAsync(SearchIndex index, bool isNext)
    {
        var client = GetSearchIndexClient(isNext);
        InvalidateSchemaCache();
        return await client.CreateOrUpdateIndexAsync(index);
    }
    public bool HasNextVersion => HasVersion(manager.CodeVersion + 1);

    public string IndexName => GetVersionedName();
    public string NextIndexName => GetVersionedName(isNext: true);

    private string GetVersionedId(bool? isNext = null) =>
        Id == SearchServiceManager.ExperimentalId
            ? Id
            : $"{Id}-{((isNext ?? manager.NextVersion) ? manager.CodeVersion + 1 : manager.ConfigVersion)}";

    public bool HasVersion(int version) => _versionedNames.ContainsKey(version);

    /// <summary>Whether this id has an index at the schema version the site is using now</summary>
    public bool HasCurrentVersion =>
        HasVersion(manager.NextVersion ? manager.CodeVersion + 1 : manager.ConfigVersion);

    private string GetVersionedName(bool? isNext = null)
    {
        var version = (isNext ?? manager.NextVersion) ? manager.CodeVersion + 1 : manager.ConfigVersion;
        if (_versionedNames.TryGetValue(version, out var name))
        {
            return name;
        }

        var configured = string.Join(", ", _versionedNames.Keys.OrderBy(v => v));
        throw new InvalidOperationException(
            $"Index version {version} is not configured for '{Id}'. Configured versions: [{configured}].");
    }

    private readonly Dictionary<int, string> _versionedNames = new()
    {
        { version, name }
    };
}
