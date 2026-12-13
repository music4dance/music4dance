using m4dModels;

namespace m4d.Controllers;

/// <summary>
/// An uploaded catalog between its steps on the Upload Catalog page: the merge results the review
/// shows, and (after a preview) the songs ready to save.
/// </summary>
public class Review
{
    private const int Open = 0;
    private const int Committing = 1;
    private const int Done = 2;

    private int _state = Open;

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

    /// <summary>True once a commit of this upload has saved its songs.</summary>
    public bool IsCommitted => Volatile.Read(ref _state) == Done;

    /// <summary>
    /// Claims this upload for a commit.  Only one request can hold the claim, so a double-clicked
    /// Commit or a resubmitted form can't save the songs twice.  Returns false when another request
    /// holds it or the upload is already committed; check <see cref="IsCommitted"/> to tell which.
    /// </summary>
    public bool TryBeginCommit() =>
        Interlocked.CompareExchange(ref _state, Committing, Open) == Open;

    /// <summary>
    /// Releases the claim from <see cref="TryBeginCommit"/>: marks the upload committed when the
    /// songs were saved, or reopens it (so the commit can be retried) when they weren't.
    /// </summary>
    public void EndCommit(bool saved) => Volatile.Write(ref _state, saved ? Done : Open);
}
