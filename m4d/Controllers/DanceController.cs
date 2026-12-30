using AutoMapper;

using DanceLibrary;

using m4d.Services;
using m4d.Services.ServiceHealth;
using m4d.ViewModels;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.FeatureManagement;

using System.Net;

namespace m4d.Controllers;

public class CompetitionGroupModel
{
    public string CurrentCategoryName { get; set; }
    public CompetitionGroup Group { get; set; }

    internal static CompetitionGroupModel Get(string group, string category)
    {
        var g = CompetitionGroup.Get(group);
        var cat = g.Categories.FirstOrDefault(c => string.Equals(c.CanonicalName, category));
        if (cat == null)
        {
            return null;
        }

        return new CompetitionGroupModel
        {
            CurrentCategoryName = cat.Name,
            Group = g
        };
    }
}

public class DanceController : ContentController
{
    public DanceController(
        DanceMusicContext context, UserManager<ApplicationUser> userManager,
        ISearchServiceManager searchService, IDanceStatsManager danceStatsManager,
        IConfiguration configuration, IFileProvider fileProvider, IBackgroundTaskQueue backroundTaskQueue,
        IFeatureManagerSnapshot featureManager, ILogger<DanceController> logger, LinkGenerator linkGenerator, IMapper mapper,
        ServiceHealthManager serviceHealth) :
        base(context, userManager, searchService, danceStatsManager,
            configuration, fileProvider, backroundTaskQueue, featureManager, logger,
            linkGenerator, mapper, serviceHealth)
    {
        UseVue = UseVue.V3;
    }

    // GET: Dances/{dance}
    [AllowAnonymous]
    public async Task<ActionResult> Index(string dance)
    {
        BuildEnvironment3(FileProvider, danceEnvironment: true);
        if (string.IsNullOrWhiteSpace(dance))
        {
            return Vue3(
                "Dance Style Index",
                "A list of partner dancing styles, including Ballroom, Salsa, Swing, and Tango.",
                "dance-index",
                helpPage: "dance-styles",
                danceEnvironment: true,
                preserveCase: true
            );
        }

        var stats = DanceStatsManager.Instance;
        if (string.Equals(
            dance, "ballroom-competition-categories",
            StringComparison.OrdinalIgnoreCase))
        {
            return Vue3(
                "Ballroom Competition Categories",
                "An overview of competitive ballroom categories along with tempo ranges and song lists.",
                "ballroom-index",
                CompetitionGroup.Get(CompetitionCategory.Ballroom),
                danceEnvironment: true
            );
        }

        if (string.Equals(
            dance, "country",
            StringComparison.OrdinalIgnoreCase))
        {
            return Vue3(
                "Country Western Competition",
                "An overview of Country Western competition dances along with tempo ranges and song lists.",
                "country",
                CompetitionGroup.Get("Country"),
                danceEnvironment: true
            );
        }

        if (string.Equals(dance, "wedding-music", StringComparison.OrdinalIgnoreCase))
        {
            return Vue3(
                "Wedding Dance Music",
                "Help finding wedding dance music: First Dance, Mother/Son, Father/Daughter - Foxtrot, Waltz, Swing and others.",
                "wedding-dance-music",
                BuildWeddingTagMatrix(stats),
                danceEnvironment: true,
                helpPage: "dance-styles"
            );
        }

        var category = CompetitionGroupModel.Get(CompetitionCategory.Ballroom, dance);
        if (category != null)
        {
            return Vue3(
                category.CurrentCategoryName,
                $"A description of the competition dance category {category.CurrentCategoryName} along with tempo ranges and song lists.",
                "competition-category",
                category,
                danceEnvironment: true,
                helpPage: "dance-category"
                );
        }

        HelpPage = "dance-details";

        var ds = stats.FromName(dance);

        // Check if dance exists in stats Map (cached data) to avoid database query
        // This allows the app to function when database is unavailable
        if (ds == null || !DanceStatsManager.Instance.Map.ContainsKey(ds.DanceId))
        {
            return ReturnError(
                HttpStatusCode.NotFound,
                $"The dance with the name = {dance} isn't defined.");
        }

        if (ds.SongCount == 0)
        {
            UseVue = UseVue.No;
            return View("emptydance", ds);
        }

        var model = new DanceModel(ds, DanceStatsManager.Instance, Mapper);
        if (model.Histories != null)
        {
            model.Histories = await ForListViewer(model.Histories);
        }

        return Vue3(
            $"music4dance catalog: {ds.DanceName} Page",
            $"{ds.DanceName} Information, Top Ten List, and Resources.",
            "dance-details",
            model
        );
    }

    // GET: GroupRedirect/group/dance
    [AllowAnonymous]
    public ActionResult GroupRedirect(string group, string dance)
    {
        return RedirectToActionPermanent("Index", new { dance });
    }

    private TagMatrix BuildWeddingTagMatrix(DanceStatsInstance stats)
    {
        var columns = new List<TagColumn>
        {
            new() { Title = "Wedding", Tag = "Wedding:Other" },
            new() { Title = "First Dance", Tag = "First Dance:Other" },
            new() { Title = "Mother/Son", Tag = "Mother Son:Other" },
            new() { Title = "Father/Daughter", Tag = "Father Daughter:Other" }
        };
        var rows = new List<TagRowGroup>();

        var emptyCounts = columns.Select(c => 0).ToList();
        foreach (var group in stats.Groups)
        {
            var row = BuildTagRow(columns, group);
            if (row != null)
            {
                var groupRow = new TagRowGroup
                {
                    Dance = row.Dance,
                    Counts = emptyCounts
                };
                rows.Add(groupRow);

                var rowsT = new List<TagRow>();
                foreach (var dance in group.Children)
                {
                    row = BuildTagRow(columns, dance);
                    if (row != null)
                    {
                        rowsT.Add(row);
                    }
                }

                groupRow.Children = rowsT;
            }
        }

        return new TagMatrix { Columns = columns, Groups = rows };
    }

    private TagRow BuildTagRow(List<TagColumn> columns, DanceStats dance)
    {
        var counts = new List<int>();
        foreach (var column in columns)
        {
            counts.Add(dance.SongTags?.TagCount(column.Tag) ?? 0);
        }

        return counts.Any(c => c > 0)
            ? new TagRow { Dance = dance.DanceId, Counts = counts }
            : null;
    }
}
