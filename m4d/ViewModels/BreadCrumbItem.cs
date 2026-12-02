namespace m4d.ViewModels;

public class BreadCrumbItem
{
    public string Title { get; set; }
    public string Link { get; set; }
    public bool? Active { get; set; }

    public static BreadCrumbItem HomeItem =>
        new() { Title = "music4dance", Link = "/" };

    public static BreadCrumbItem InfoItem =>
        new() { Title = "Info", Link = "/home/info" };

    public static BreadCrumbItem SongLibraryItem =>
        new() { Title = "Song Library", Link = "/home/song" };

    public static BreadCrumbItem AdminItem =>
        new() { Title = "Administration", Link = "/admin" };

    public static BreadCrumbItem DanceItem =>
        new() { Title = "Dances", Link = "/dances" };

    public static BreadCrumbItem ContributeItem =>
        new() { Title = "Contribute", Link = "/Home/Contribute" };

    public static BreadCrumbItem UsersItem =>
        new() { Title = "Users", Link = "/ApplicationUsers" };

    public static List<BreadCrumbItem> BuildInfoTrail(string title)
    {
        return BuildTrail(title, HomeItem, InfoItem);
    }

    public static List<BreadCrumbItem> BuildSongLibraryTrail(string title)
    {
        return BuildTrail(title, HomeItem, SongLibraryItem);
    }

    public static BreadCrumbItem AdminSectionItem(AdminSection section) =>
        new() { Title = section.Title, Link = section.Link };

    /// <summary>Home > Admin > Section > title</summary>
    public static List<BreadCrumbItem> BuildAdminTrail(string title, AdminSection section)
    {
        return BuildTrail(title, HomeItem, AdminItem, AdminSectionItem(section));
    }

    /// <summary>
    /// Home > Admin > Section > Page > title, for a page reached from one of the section's pages
    /// </summary>
    public static List<BreadCrumbItem> BuildAdminTrail(
        string title, AdminSection section, string pageTitle, string pageLink)
    {
        return BuildTrail(
            title, HomeItem, AdminItem, AdminSectionItem(section),
            new BreadCrumbItem { Title = pageTitle, Link = pageLink });
    }

    public static List<BreadCrumbItem> BuildDanceTrail(string title)
    {
        return BuildTrail(title, HomeItem, DanceItem);
    }

    public static List<BreadCrumbItem> BuildContributeTrail(string title)
    {
        return BuildTrail(title, HomeItem, InfoItem, ContributeItem);
    }

    public static List<BreadCrumbItem> BuildUsersTrail(string title)
    {
        return BuildTrail(title, HomeItem, AdminItem, AdminSectionItem(AdminSection.Users), UsersItem);
    }

    private static List<BreadCrumbItem> BuildTrail(string title, params BreadCrumbItem[] items)
    {
        return [.. items, new BreadCrumbItem { Title = title, Active = true }];
    }
}
