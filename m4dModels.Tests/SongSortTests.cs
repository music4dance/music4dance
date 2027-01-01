namespace m4dModels.Tests;

[TestClass]
public class SongSortTests
{
    [TestMethod]
    public void ComplexSort()
    {
        var ss = new SongSort("Dances");
        Assert.AreEqual("Dances", ss.Id);
        Assert.IsFalse(ss.Descending);

        var ss2 = new SongSort("Tempo_desc");
        Assert.AreEqual("Tempo", ss2.Id);
        Assert.IsTrue(ss2.Descending);
    }

    [TestMethod]
    [DataRow("Edited", " Sorted by Last Edited from newest to oldest.")]
    [DataRow("Edited_desc", " Sorted by Last Edited from oldest to newest.")]
    [DataRow("Dances", " Sorted by Dance Rating from most popular to least popular.")]
    [DataRow("Dances_desc", " Sorted by Dance Rating from least popular to most popular.")]
    public void Description_SaysWhichWayRound(string sort, string expected) =>
        Assert.AreEqual(expected, new SongSort(sort).Description);
}
