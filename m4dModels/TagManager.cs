using Azure.Search.Documents.Models;

using System.Collections.Concurrent;
using System.Diagnostics;

namespace m4dModels;

public class TagManager
{
    public static List<string> Duplicates { get; } = [];

    public TagManager(IEnumerable<TagGroup> tagGroups)
    {
        SetTagMap(CleanTagGroups([.. tagGroups]));
    }

    public ConcurrentDictionary<string, TagGroup> TagMap { get; private set; }

    private int _version;

    /// <summary>
    /// Changes whenever a tag is added, removed, made an alias or used for the first time, so
    /// that a cache of the vocabulary can tell it is stale. Other count changes don't move it.
    /// </summary>
    public int Version => Volatile.Read(ref _version);

    private void Changed() => Interlocked.Increment(ref _version);

    private static List<TagGroup> CleanTagGroups(List<TagGroup> tagGroups)
    {
        var groups = tagGroups
            .DistinctBy(g => g.Key.ToLower())
            .OrderBy(g => g.Key.ToLower())
            .ToList();

        if (groups.Count != tagGroups.Count)
        {
            //if (Debugger.IsAttached)
            //{
            //    Debugger.Break();
            //}

            var dups = tagGroups
                .GroupBy(g => g.Key.ToLower())
                .Where(g => g.Count() > 1).ToList();

            Duplicates.Clear();

            Trace.WriteLine($"{dups.Count} duplicate tags");
            foreach (var group in dups)
            {
                foreach (var tag in group)
                {
                    Duplicates.Add(tag.Key);
                    Trace.WriteLine(tag.Key);
                }
            }
        }

        return groups;
    }

    public static async Task<TagManager> BuildTagManager(
        DanceMusicCoreService dms,
        IEnumerable<string> facetIds,
        string source = "default")
    {
        var tagManager =
            new TagManager(
                [.. dms.TagGroups.OrderBy(t => t.Key)]);

        var facets = await dms.GetSongIndex(source).GetTagFacets(
            string.Join(',', facetIds), 10000);

        foreach (var facet in facets)
        {
            var id = TagQuery.TagFromFacetId(facet.Key);
            tagManager.IndexFacet(facet.Value, id);
        }

        return tagManager;
    }

    public void SetTagMap(IList<TagGroup> tagGroups)
    {
        TagMap = new ConcurrentDictionary<string, TagGroup>(
            tagGroups.Select(t => KeyValuePair.Create(t.Key, t)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var tt in tagGroups.Where(tt => !string.IsNullOrEmpty(tt.PrimaryId)))
        {
            tt.Primary = TagMap[tt.PrimaryId];
            tt.Primary.Children ??= [];

            tt.Primary.Children.Add(tt);
        }
    }

    public TagGroup FindOrCreateTagGroup(string tag)
    {
        var t = TagList.NormalizeTag(tag);
        var tt = TagMap.GetValueOrDefault(t);

        if (tt != null)
        {
            return tt;
        }

        tt = new TagGroup(t);
        AddTagGroup(tt);
        return tt;
    }

    public void AddTagGroup(TagGroup tt)
    {
        if (TagMap.TryAdd(tt.Key, tt))
        {
            Changed();
        }
    }

    public void AddUse(string tag)
    {
        var tt = FindOrCreateTagGroup(tag);
        tt.Count += 1;

        // The Tag Cloud hides unused tags, so a first use has to reach the cached vocabulary
        if (tt.Count == 1)
        {
            Changed();
        }
    }

    public void DeleteTagGroup(string key)
    {
        if (TagMap.TryRemove(key, out _))
        {
            Changed();
        }
    }

    public void ChangeTagName(string oldKey, string newKey)
    {
        var tag = TagMap.GetValueOrDefault(oldKey);
        if (tag == null)
        {
            return;
        }

        DeleteTagGroup(oldKey);

        tag.Key = newKey;
        AddTagGroup(tag);
    }

    /// <returns>
    /// The tag that is now an alias, or null if either tag is unknown or the change would make
    /// a loop of aliases.
    /// </returns>
    public TagGroup SetPrimary(string key, string primaryKey)
    {
        var tag = TagMap.GetValueOrDefault(key);
        var primary = TagMap.GetValueOrDefault(primaryKey);
        if (tag == null || primary == null)
        {
            return null;
        }

        // GetPrimary follows the chain to its end, so the chain must not come back to this tag
        for (var p = primary; p != null; p = p.Primary)
        {
            if (p == tag)
            {
                return null;
            }
        }

        tag.PrimaryId = primaryKey;
        tag.Primary = primary;

        primary.AddChild(tag);
        primary.Count += tag.Count;
        tag.Count = 0;
        Changed();
        return tag;
    }

    private void IndexFacet(IEnumerable<FacetResult> facets, string category)
    {
        foreach (var facet in facets)
        {
            if (!facet.Count.HasValue)
            {
                continue;
            }

            var key = $"{facet.Value}:{category}";
            var tt = FindOrCreateTagGroup(key);

            tt.Count = (int)facet.Count.Value;
        }
    }
}
