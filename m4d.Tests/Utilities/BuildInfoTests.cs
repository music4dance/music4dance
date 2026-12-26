using m4d.Utilities;

namespace m4d.Tests.Utilities;

[TestClass]
public class BuildInfoTests
{
    [TestMethod]
    [DataRow("1.0.0+0123456789abcdef0123456789abcdef01234567", "0123456789abcdef0123456789abcdef01234567")]
    [DataRow("1.0.0-preview+abc", "abc")]
    [DataRow("1.0.0", null)]
    [DataRow("1.0.0+", null)]
    [DataRow(null, null)]
    public void FromInformationalVersion_TakesTheRevisionAfterThePlus(string version, string expected) =>
        Assert.AreEqual(expected, BuildInfo.FromInformationalVersion(version));
}
