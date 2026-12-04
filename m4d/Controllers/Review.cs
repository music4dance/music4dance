using m4dModels;

namespace m4d.Controllers;

/// <summary>
/// An uploaded catalog between its steps on the Upload Catalog page: the merge results the review
/// shows, and (after a preview) the songs ready to save.
/// </summary>
public class Review
{
    public string PlayList { get; set; }
    public IList<LocalMerger> Merge { get; set; }
    /// <summary>
    /// The username attributed to this upload (from the TSV USER column or the logged-in admin).
    /// Stored here so CommitPreview can set ViewBag.UserName without needing it as a form parameter.
    /// </summary>
    public string UserName { get; set; }
    /// <summary>
    /// Populated by Preview: the fully-merged songs ready to save.
    /// CommitPreview calls SaveSongs on this list directly, then clears it to free memory.
    /// </summary>
    public IList<Song> Songs { get; set; }
}
