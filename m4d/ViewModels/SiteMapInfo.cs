using System.Globalization;

using DanceLibrary;

using Microsoft.Extensions.FileProviders;

namespace m4d.ViewModels;

public class SiteMapEntry
{
    public virtual string Title { get; set; }
    public virtual string Reference { get; set; }
    public virtual string Description { get; set; }
    public virtual bool OneTime { get; set; }

    /// <summary>
    /// The page is content: the page indexer adds it to site search, and the error checker
    /// loads it.
    /// </summary>
    public virtual bool Crawl { get; set; }

    /// <summary>
    /// The error checker loads the page, but it stays out of site search: a tool, a form or a
    /// list, not something to read. <see cref="Crawl"/> already implies this.
    /// </summary>
    public virtual bool Check { get; set; }

    public virtual IEnumerable<SiteMapEntry> Children { get; set; }
    public virtual string Date { get; set; }

    public string FullPath => MakeFullPath(Reference);

    public string FormattedDate =>
        DateTime.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)
            : null;

    protected string MakeFullPath(string rel)
    {
        const string blogPrefix = "blog/";
        if (rel == null)
        {
            return string.Empty;
        }

        if (rel == "blog")
        {
            return "https://music4dance.blog/";
        }

        if (rel.StartsWith(blogPrefix))
        {
            return $"https://music4dance.blog/{rel[blogPrefix.Length..]}";
        }

        return $"https://www.music4dance.net/{rel}";
    }
}

public sealed class SiteMapDance(DanceObject dance) : SiteMapEntry
{
    public override string Title => dance.Name;
    public override string Reference => $"dances/{dance.CleanName}";

    public string CatalogReference => $"song/search?dances={dance.Id}";

    public string CatalogFullPath => MakeFullPath(CatalogReference);
}

// https://stackoverflow.com/questions/43992261/how-to-get-absolute-path-in-asp-net-core-alternative-way-for-server-mappath
public sealed class SiteMapFile : SiteMapEntry
{
    /// <param name="overrideDirectory">
    /// Where an uploaded {filename}.txt can stand in for the packaged one without a deploy
    /// (<see cref="m4d.Configuration.AppDataPaths.AppData"/>); see <see cref="ChoosePath"/>.
    /// </param>
    public SiteMapFile(string filename, IFileProvider fileProvider, string overrideDirectory = null,
        ILogger logger = null)
    {
        var packaged = fileProvider.GetFileInfo($"/wwwroot/content/{filename}.txt").PhysicalPath;
        var path = ChoosePath(
            packaged,
            overrideDirectory == null ? null : Path.Combine(overrideDirectory, $"{filename}.txt"),
            logger);
        var lines = File.ReadAllLines(path);
        var family = new Stack<List<SiteMapEntry>>();
        var depths = new Stack<int>();
        depths.Push(0);

        family.Push([]);
        // ReSharper disable once LoopCanBeConvertedToQuery
        foreach (var line in lines)
        {
            var parts = line.Split('\t').ToList();
            var curdepth = 0;

            while (parts.Count > 0 && string.IsNullOrWhiteSpace(parts[0]))
            {
                parts.RemoveAt(0);
                curdepth += 1;
            }

            var depth = depths.Peek();

            if (Math.Abs(curdepth - depth) > 1)
            {
                continue;
            }

            if (curdepth > depth)
            {
                family.Push([]);
                depths.Push(curdepth);
            }
            else if (curdepth < depth)
            {
                AddLevel(family);
                _ = depths.Pop();
            }

            family.Peek().Add(
                new SiteMapEntry
                {
                    Title = parts[0],
                    Reference = parts.Count > 1 ? parts[1] : null,
                    Description = parts.Count > 2 ? parts[2] : null,
                    OneTime = parts.Count > 3 && !string.IsNullOrWhiteSpace(parts[3]),
                    Date = parts.Count > 4 ? parts[4] : null
                });
        }

        if (family.Count > 1)
        {
            AddLevel(family);
        }
        Children = family.Pop();
    }

    private static void AddLevel(Stack<List<SiteMapEntry>> family)
    {
        var t = family.Pop();
        family.Peek()[^1].Children = t;
    }

    /// <summary>
    /// The override when it exists and is newer than the packaged copy, otherwise the packaged
    /// copy. The packaged copy's time is when the build checked it out, so an upload made since
    /// the last deploy wins, and the next deploy that ships a committed edit takes over again
    /// without anyone having to delete the upload.
    /// </summary>
    public static string ChoosePath(string packagedPath, string overridePath, ILogger logger = null)
    {
        if (overridePath == null || !File.Exists(overridePath) ||
            string.Equals(Path.GetFullPath(overridePath), Path.GetFullPath(packagedPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return packagedPath;
        }

        var overrideTime = File.GetLastWriteTimeUtc(overridePath);
        var packagedTime = File.GetLastWriteTimeUtc(packagedPath);
        var useOverride = overrideTime > packagedTime;
        logger?.LogInformation(
            "Site map: using {Chosen}; override {Override} written {OverrideTime:o}, packaged {Packaged} written {PackagedTime:o}",
            useOverride ? "override" : "packaged copy", overridePath, overrideTime, packagedPath, packagedTime);
        return useOverride ? overridePath : packagedPath;
    }
}


public class SiteMapCategory
{
    public virtual string Name { get; set; }
    public virtual string Type { get; set; }
    public virtual IEnumerable<SiteMapEntry> Entries { get; set; }
}

public class SiteMapDances : SiteMapCategory
{
    public override string Name => "Dances";
    public override string Type => "music";

    public override IEnumerable<SiteMapEntry> Entries => Dances.Instance.AllDances
        .Where(d => d is not DanceInstance).OrderBy(d => d.Name)
        .Select(d => new SiteMapDance(d));
}

public static class SiteMapInfo
{
    public static void ReloadCategories(IFileProvider fileProvider, string overrideDirectory = null,
        ILogger logger = null)
    {
        Categories = LoadCategories(fileProvider, overrideDirectory, logger);
    }

    public static IEnumerable<SiteMapCategory> GetCategories(IFileProvider fileProvider,
        string overrideDirectory = null, ILogger logger = null)
    {
        return Categories ??= LoadCategories(fileProvider, overrideDirectory, logger);
    }

    private static IEnumerable<SiteMapCategory> Categories { get; set; } = null;

    // Site-map pages that don't belong in sitemap.xml: sign-in pages, pages that need an
    // account, forms, and catalog views that crawlers only ever get the BotFilter stub for.
    private static readonly string[] NotForCrawlers =
    [
        "identity/", "searches/", "song/augment", "song/advancedsearchform", "song/newmusic",
    ];

    /// <summary>
    /// Absolute URLs for /sitemap.xml: every music4dance.net page in the HTML site map
    /// (categories, dance pages, info pages and tools), less <see cref="NotForCrawlers"/>, in
    /// site-map order without duplicates. Blog and help entries live on music4dance.blog and
    /// are left out. Song, album and artist pages aren't listed; crawlers reach them by links.
    /// </summary>
    public static IEnumerable<string> GetCrawlerUrls(IEnumerable<SiteMapCategory> categories)
    {
        const string site = "https://www.music4dance.net/";

        static IEnumerable<SiteMapEntry> Flatten(IEnumerable<SiteMapEntry> entries) =>
            entries.SelectMany(e => new[] { e }.Concat(
                e is SiteMapFile ? [] : Flatten(e.Children ?? [])));

        return categories
            .SelectMany(c => Flatten(c.Entries))
            .Where(e => e.Reference != null &&
                !NotForCrawlers.Any(p => e.Reference.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(e => e.FullPath)
            .Where(url => url.StartsWith(site, StringComparison.Ordinal))
            .Distinct();
    }

    private static IEnumerable<SiteMapCategory> LoadCategories(IFileProvider fileProvider,
        string overrideDirectory, ILogger logger)
    {
        return
        [
            new()
            {
                Name = "Music",
                Type = "music",
                Entries =
                [
                    new()
                    {
                        Title = "Song Library", Reference = "song", Check = true,
                        Children =
                        [
                            new()
                            {
                                Title = "Advanced Search", Reference = "song/advancedsearchform",
                                Check = true,
                            },
                            new() { Title = "Add Songs", Reference = "song/augment", Check = true },
                            new() { Title = "New Music", Reference = "song/newmusic", Check = true },
                            new() { Title = "Saved Searches", Reference = "searches/index" }
                        ]
                    },
                    new() { Title = "Artists", Reference = "song/artists", Check = true },
                    new() { Title = "Tags", Reference = "tag", Check = true },
                    new() { Title = "Dance Index", Reference = "dances", Check = true },
                    new()
                    {
                        Title = "Ballroom Competition Categories",
                        Reference = "dances/ballroom-competition-categories",
                        Crawl = true,
                        Children =
                        [
                            new()
                            {
                                Title = "International Standard",
                                Reference = "dances/international-standard",
                                Crawl = true,
                            },
                            new()
                            {
                                Title = "International Latin",
                                Reference = "dances/international-latin",
                                Crawl = true,
                            },
                            new()
                            {
                                Title = "American Smooth", Reference = "dances/american-smooth",
                                Crawl = true,
                            },
                            new()
                            {
                                Title = "American Rhythm", Reference = "dances/american-rhythm",
                                Crawl = true,
                            }
                        ]
                    },
                    new() { Title = "Country Western Dance Music", Reference = "dances/country", Crawl = true },
                    new() { Title = "Wedding Music", Reference = "dances/wedding-music", Crawl = true },
                    new() { Title = "Holiday Music", Reference = "customsearch?name=holiday", Crawl = true },
                    new() { Title = "Halloween Music", Reference = "customsearch?name=halloween", Crawl = true },
                    new() { Title = "Broadway Music", Reference = "customsearch?name=broadway", Crawl = true },
                ]
            },
            new SiteMapDances(),
            new()
            {
                Name = "Info",
                Type = "info",
                Entries =
                [
                    new() { Title = "Home Page", Reference = "", Crawl = true },
                    new() { Title = "Contribute", Reference = "home/contribute", Crawl = true },
                    new() { Title = "About", Reference = "home/about", Crawl = true },
                    new() { Title = "Resume", Reference = "home/resume", Crawl = true },
                    new() { Title = "FAQ", Reference = "home/faq", Crawl = true },
                    new() { Title = "Privacy Policy", Reference = "home/privacypolicy", Crawl = true },
                    new() { Title = "Terms of Service", Reference = "home/termsofservice", Crawl = true },
                    new() { Title = "Credits", Reference = "home/credits", Crawl = true },
                    new() { Title = "Reading List", Reference = "home/readinglist", Crawl = true },
                    new() { Title = "Technical Blog", Reference = "home/technicalblog", Crawl = true },
                    new SiteMapFile("helpmap", fileProvider, overrideDirectory, logger)
                        { Title = "Help", Reference = "blog/music4dance-help" },
                    new SiteMapFile("blogmap", fileProvider, overrideDirectory, logger)
                        { Title = "Blog", Reference = "blog" },
                ]
            },
            new()
            {
                Name = "Tools",
                Type = "tools",
                Entries =
                [
                    new()
                    {
                        Title = "Dance Counter", Reference = "home/counter", Check = true,
                        Description =
                            "Count out the tempo of a song and see a list of dance styles that can be danced at that tempo."
                    },
                    new()
                    {
                        Title = "Dance Tempi", Reference = "home/tempi", Check = true,
                        Description =
                            "A table of ballroom and social dances organized by tempo."
                    }
                ]
            },
            new()
            {
                Name = "Account",
                Type = "tools",
                Entries =
                [
                    new() { Title = "Profile", Reference = "identity/Account/Manage" },
                    new() { Title = "Log In", Reference = "identity/account/login", Check = true },
                    new() { Title = "Register", Reference = "identity/account/register", Check = true }
                ]
            }
        ];
    }
}
