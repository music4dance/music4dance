namespace m4dModels;

/// <summary>
/// What each user did to a song's tags, replayed from its history in one pass: the tags each
/// user holds (on the song, and on any of its dances), and the tags whose last action by the user
/// was a removal. <c>Tag+</c> adds, <c>Tag-</c> removes, and <c>DeleteTag</c> takes a tag from
/// everyone at that level without counting as anyone's removal. Tags are resolved to their
/// primary through the <see cref="TagManager"/> when there is one. Both the user filter's
/// <c>t</c> and <c>r</c> clauses and <see cref="CustomSearch.Taggers"/> read this, so the filter
/// and the custom search rank agree on what "tagged" means. Votes aren't replayed here: vote
/// clauses read <see cref="Song.NormalizedUserDanceRating"/>, as the vote search always has.
/// </summary>
public sealed class UserActivity
{
    private readonly Dictionary<string, UserTagActivity> _users;

    private UserActivity(Dictionary<string, UserTagActivity> users)
    {
        _users = users;
    }

    /// <summary>Every user who has added or removed a tag, in the order they first did.</summary>
    public IEnumerable<UserTagActivity> Users => _users.Values.OrderBy(u => u.Order);

    /// <summary>What <paramref name="user"/> did; empty when they never tagged the song.</summary>
    public UserTagActivity For(string user) =>
        user != null && _users.TryGetValue(user, out var activity)
            ? activity
            : UserTagActivity.Empty;

    public static UserActivity Replay(Song song, TagManager tagManager = null)
    {
        var users = new Dictionary<string, UserTagActivity>(StringComparer.OrdinalIgnoreCase);
        string user = null;
        var sequence = 0;

        foreach (var prop in song.SongProperties)
        {
            switch (prop.BaseName)
            {
                case Song.UserField:
                case Song.UserProxy:
                    user = new ModifiedRecord(prop.Value).UserName;
                    break;
                case Song.AddedTags:
                case Song.RemovedTags:
                    {
                        if (string.IsNullOrEmpty(user))
                        {
                            break;
                        }

                        var tags = new TagList(prop.Value).Tags
                            .Where(t => !string.IsNullOrWhiteSpace(t))
                            .Select(t => Primary(t, tagManager))
                            .ToList();
                        if (tags.Count == 0)
                        {
                            break;
                        }

                        if (!users.TryGetValue(user, out var activity))
                        {
                            activity = new UserTagActivity(user, users.Count);
                            users[user] = activity;
                        }

                        var added = prop.BaseName == Song.AddedTags;
                        foreach (var tag in tags)
                        {
                            activity.Record(prop.DanceQualifier, tag, added, sequence++);
                        }
                    }
                    break;
                case Song.DeleteTagLabel:
                    {
                        // TagCount throws for a value with no parts or more than three
                        var parts = prop.Value?.Split(':', StringSplitOptions.RemoveEmptyEntries);
                        if (parts is not { Length: >= 1 and <= 3 })
                        {
                            break;
                        }

                        var deleted = Primary(new TagCount(prop.Value).Value, tagManager);
                        foreach (var activity in users.Values)
                        {
                            activity.Forget(prop.DanceQualifier, deleted);
                        }
                    }
                    break;
            }
        }

        return new UserActivity(users);
    }

    /// <summary>A tag as the index has it: normalized, and an alias mapped to its primary.</summary>
    public static string Primary(string tag, TagManager tagManager)
    {
        var normalized = TagList.NormalizeTag(tag);
        return tagManager?.TagMap.GetValueOrDefault(normalized)?.GetPrimary().Key ?? normalized;
    }
}

/// <summary>One user's tags on one song, from <see cref="UserActivity.Replay"/>.</summary>
public sealed class UserTagActivity
{
    internal static readonly UserTagActivity Empty = new(null, int.MaxValue);

    /// <summary>The level of the song itself; any other level is a dance id</summary>
    public const string SongLevel = "";

    // By level. Tag -> true when held, false when the last action removed it
    private readonly Dictionary<string, Dictionary<string, bool>> _state =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _firstSongAction = new(StringComparer.OrdinalIgnoreCase);

    internal UserTagActivity(string user, int order)
    {
        User = user;
        Order = order;
    }

    public string User { get; }
    internal int Order { get; }

    /// <summary>The tags the user holds on the song itself</summary>
    public IReadOnlySet<string> SongTags => Held(song => song);

    /// <summary>The tags the user holds on any of the song's dances</summary>
    public IReadOnlySet<string> DanceTags => Held(song => !song);

    /// <summary>The tags the user holds anywhere on the song</summary>
    public IReadOnlySet<string> Tags => Held(_ => true);

    /// <summary>
    /// The tags whose last action by the user, at every level they acted on it, was a removal
    /// </summary>
    public IReadOnlySet<string> RemovedTags
    {
        get
        {
            var held = Tags;
            return _state.Values
                .SelectMany(tags => tags.Where(kv => !kv.Value).Select(kv => kv.Key))
                .Where(t => !held.Contains(t))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// True when the user holds <paramref name="tag"/> (a primary) where the search index has
    /// that tag's class: a Music tag on the song, a Style tag on a dance, anything else on either.
    /// <paramref name="levels"/> narrows that to some of them (<see cref="SongLevel"/> or dance
    /// ids); null for the whole song.
    /// </summary>
    public bool Holds(string tag, IReadOnlyCollection<string> levels = null) =>
        States(tag, levels).Any(held => held);

    /// <summary>A tag's value and category; a tag with no category is Other.</summary>
    public static (string Value, string Category) Split(string tag)
    {
        var colon = tag.IndexOf(':');
        if (colon < 0)
        {
            return (tag, "Other");
        }

        var rest = tag[(colon + 1)..];
        var next = rest.IndexOf(':');
        return (tag[..colon], next < 0 ? rest : rest[..next]);
    }

    /// <summary>
    /// True when the user's last action on <paramref name="tag"/> removed it. With
    /// <paramref name="levels"/>: they removed it at one of those levels and hold it at none.
    /// </summary>
    public bool Removed(string tag, IReadOnlyCollection<string> levels = null)
    {
        if (levels == null)
        {
            return RemovedTags.Contains(tag);
        }

        var states = States(tag, levels).ToList();
        return states.Count > 0 && !states.Any(held => held);
    }

    // Held or removed, at each of the levels that can hold the tag's class and has seen it
    private IEnumerable<bool> States(string tag, IReadOnlyCollection<string> levels)
    {
        var (_, tagClass) = Split(tag);
        foreach (var (level, tags) in _state)
        {
            var song = level.Length == 0;
            var holdsClass = tagClass switch
            {
                "Music" => song,
                "Style" => !song,
                _ => true,
            };
            if (holdsClass
                && (levels == null || levels.Contains(level, StringComparer.OrdinalIgnoreCase))
                && tags.TryGetValue(tag, out var held))
            {
                yield return held;
            }
        }
    }

    /// <summary>
    /// When the user first added or removed <paramref name="tag"/> on the song itself, as a
    /// position in the history; null when they never did.
    /// </summary>
    public int? FirstSongAction(string tag) =>
        _firstSongAction.TryGetValue(tag, out var first) ? first : null;

    internal void Record(string level, string tag, bool added, int sequence)
    {
        level ??= string.Empty;
        if (!_state.TryGetValue(level, out var tags))
        {
            tags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            _state[level] = tags;
        }

        tags[tag] = added;
        if (level.Length == 0)
        {
            _ = _firstSongAction.TryAdd(tag, sequence);
        }
    }

    internal void Forget(string level, string tag)
    {
        if (_state.TryGetValue(level ?? string.Empty, out var tags))
        {
            _ = tags.Remove(tag);
        }
    }

    private HashSet<string> Held(Func<bool, bool> songLevel) =>
        _state
            .Where(level => songLevel(level.Key.Length == 0))
            .SelectMany(level => level.Value.Where(kv => kv.Value).Select(kv => kv.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
