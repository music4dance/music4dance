using m4d.Controllers;

namespace m4d.Tests.Controllers;

/// <summary>
/// An Upload Catalog review can be committed once: a second post of the Commit form (a
/// double-click, a refresh, or Back and resubmit) must not save the songs again.
/// </summary>
[TestClass]
public class ReviewCommitTests
{
    [TestMethod]
    public void ANewReviewCanBeCommitted()
    {
        var review = new Review();

        Assert.IsFalse(review.IsCommitted);
        Assert.IsTrue(review.TryBeginCommit());
    }

    [TestMethod]
    public void ASecondCommitIsRefusedWhileTheFirstIsRunning()
    {
        var review = new Review();
        _ = review.TryBeginCommit();

        Assert.IsFalse(review.TryBeginCommit());
        Assert.IsFalse(review.IsCommitted);
    }

    [TestMethod]
    public void ACommitThatSavedIsNotRepeated()
    {
        var review = new Review();
        _ = review.TryBeginCommit();
        review.EndCommit(saved: true);

        Assert.IsTrue(review.IsCommitted);
        Assert.IsFalse(review.TryBeginCommit());
    }

    [TestMethod]
    public void ACommitThatFailedCanBeRetried()
    {
        var review = new Review();
        _ = review.TryBeginCommit();
        review.EndCommit(saved: false);

        Assert.IsFalse(review.IsCommitted);
        Assert.IsTrue(review.TryBeginCommit());
    }

    [TestMethod]
    public void OnlyOneOfManyConcurrentCommitsWins()
    {
        var review = new Review();

        var winners = Enumerable.Range(0, 32)
            .AsParallel()
            .Count(_ => review.TryBeginCommit());

        Assert.AreEqual(1, winners);
    }
}
