using Microsoft.AspNetCore.Identity;

using m4d.Utilities;
using m4dModels;

using Moq;

namespace m4d.Tests.Utilities;

[TestClass]
[DoNotParallelize] // Tests share UserMapper's process-wide static cache (cleared in TestCleanup).
public class UserMapperTests
{
    [TestCleanup]
    public void Cleanup()
    {
        // GetUserNameDictionary populates UserMapper's static cache - reset it so tests
        // that exercise the real build path don't leak state into other tests.
        UserMapper.Clear();
    }

    private static UserManager<ApplicationUser> MockUserManager(params ApplicationUser[] users)
    {
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type
        var userStoreMock = new Mock<IUserStore<ApplicationUser>>();
        var mockUserManager = new Mock<UserManager<ApplicationUser>>(
            userStoreMock.Object, null, null, null, null, null, null, null, null);
#pragma warning restore CS8625

        mockUserManager.Setup(m => m.Users).Returns(users.AsQueryable());
        mockUserManager.Setup(m => m.GetRolesAsync(It.IsAny<ApplicationUser>()))
            .ReturnsAsync([]);
        mockUserManager.Setup(m => m.GetLoginsAsync(It.IsAny<ApplicationUser>()))
            .ReturnsAsync([]);

        return mockUserManager.Object;
    }

    [TestMethod]
    public async Task GetUserNameDictionary_DuplicateUserName_SkipsBadRowAndKeepsBuilding()
    {
        // Two users sharing a UserName (case-insensitively) would throw on
        // Dictionary.Add for the second one - that single bad row must not
        // prevent "carol", enumerated after it, from being cached.
        var alice = new ApplicationUser("alice", false) { Id = Guid.NewGuid().ToString() };
        var aliceDuplicate = new ApplicationUser("Alice", false) { Id = Guid.NewGuid().ToString() };
        var carol = new ApplicationUser("carol", false) { Id = Guid.NewGuid().ToString() };

        var userManager = MockUserManager(alice, aliceDuplicate, carol);

        var dict = await UserMapper.GetUserNameDictionary(userManager);

        Assert.IsTrue(dict.ContainsKey("alice"));
        Assert.IsTrue(dict.ContainsKey("carol"));
    }

    private static IReadOnlyDictionary<string, UserInfo> BuildDictionary(params ApplicationUser[] users)
    {
        var dict = new Dictionary<string, UserInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users)
        {
            dict[user.UserName!] = new UserInfo { User = user, Roles = [], Logins = [] };
        }
        return dict;
    }

    private static SongHistory BuildHistory(params string[] userValues)
    {
        return new SongHistory
        {
            Id = Guid.NewGuid(),
            Properties = userValues.Select(v => new SongPropertySparse
            {
                Name = Song.UserField,
                Value = v
            }).ToList()
        };
    }

    // AnonymizeAll is exercised by calling AnonymizeHistory with isAuthenticated: false.

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_PseudoUserPassesThroughUnchanged()
    {
        var pseudo = new ApplicationUser("batch-a", pseudo: true) { Id = Guid.NewGuid().ToString() };
        var dict = BuildDictionary(pseudo);
        var history = BuildHistory("batch-a|P");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.AreEqual("batch-a|P", result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_PseudoUserCaseDifferencePasses()
    {
        // UserName is stored with capital B but history has lowercase b — should still pass through.
        var pseudo = new ApplicationUser("Batch-A", pseudo: true) { Id = Guid.NewGuid().ToString() };
        var dict = BuildDictionary(pseudo);
        var history = BuildHistory("batch-a|P");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.AreEqual("batch-a|P", result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_PipeValueForNonPseudoUserIsTheirId()
    {
        // A pipe-formatted value where the base name IS in the dictionary but is NOT pseudo
        // should not bypass anonymization.
        var realUser = new ApplicationUser("alice", pseudo: false) { Id = Guid.NewGuid().ToString() };
        var dict = BuildDictionary(realUser);
        var history = BuildHistory("alice|P");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.AreEqual(realUser.Id, result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_UnknownPipeValueGetsAnId()
    {
        // A pipe-formatted value whose base name is not in the dictionary at all.
        var dict = BuildDictionary(new ApplicationUser("other", pseudo: false) { Id = Guid.NewGuid().ToString() });
        var history = BuildHistory("unknown-bot|P");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.IsTrue(Guid.TryParse(result.Properties[0].Value, out _));
    }

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_RegularUserAnonymizedToId()
    {
        var userId = Guid.NewGuid().ToString();
        var user = new ApplicationUser("bob", pseudo: false) { Id = userId };
        var dict = BuildDictionary(user);
        var history = BuildHistory("bob");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.AreEqual(userId, result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Unauthenticated_PublicUserAlsoAnonymizedToId()
    {
        // Even a user with Privacy=255 (fully public) should be anonymized for unauthenticated visitors.
        var userId = Guid.NewGuid().ToString();
        var user = new ApplicationUser("carol", pseudo: false) { Id = userId, Privacy = 255 };
        var dict = BuildDictionary(user);
        var history = BuildHistory("carol");

        var result = UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false);

        Assert.AreEqual(userId, result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Authenticated_PrivateUserAnonymizedForOthers()
    {
        var userId = Guid.NewGuid().ToString();
        var user = new ApplicationUser("dave", pseudo: false) { Id = userId, Privacy = 0 };
        var dict = BuildDictionary(user);
        var history = BuildHistory("dave");

        var result = UserMapper.AnonymizeHistory(history, dict, currentUser: "erin");

        Assert.AreEqual(userId, result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_Authenticated_PrivateUserSeesOwnName()
    {
        // The client matches history users against its own user name to find the viewer's own
        // tags and votes - anonymizing those made a private user's own tags look like others'.
        var userId = Guid.NewGuid().ToString();
        var user = new ApplicationUser("dave", pseudo: false) { Id = userId, Privacy = 0 };
        var dict = BuildDictionary(user);
        var history = BuildHistory("dave");

        var result = UserMapper.AnonymizeHistory(history, dict, currentUser: "Dave");

        Assert.AreEqual("dave", result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_AnonymizesTheProxyUserToo()
    {
        var user = new ApplicationUser("bob", pseudo: false) { Id = Guid.NewGuid().ToString() };
        var dict = BuildDictionary(user);
        var history = new SongHistory
        {
            Id = Guid.NewGuid(),
            Properties = [new SongPropertySparse { Name = Song.UserProxy, Value = "bob" }]
        };

        Assert.AreEqual(user.Id,
            UserMapper.AnonymizeHistory(history, dict, isAuthenticated: false).Properties[0].Value);
        Assert.AreEqual(user.Id,
            UserMapper.AnonymizeHistory(history, dict, currentUser: "erin").Properties[0].Value);
    }

    [TestMethod]
    public void DeanonymizeHistory_RestoresTheProxyUserToo()
    {
        var user = new ApplicationUser("bob", pseudo: false) { Id = Guid.NewGuid().ToString() };
        var ids = new Dictionary<string, UserInfo> { [user.Id] = new() { User = user, Roles = [], Logins = [] } };
        var history = new SongHistory
        {
            Id = Guid.NewGuid(),
            Properties = [new SongPropertySparse { Name = Song.UserProxy, Value = user.Id }]
        };

        Assert.AreEqual("bob", UserMapper.DeanonymizeHistory(history, ids).Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeDanceStats_ChangesOnlyTheUsersOfCachedSongs()
    {
        var bob = new ApplicationUser("bob", pseudo: false) { Id = Guid.NewGuid().ToString(), Privacy = 255 };
        var batch = new ApplicationUser("batch-a", pseudo: true) { Id = Guid.NewGuid().ToString() };
        const string json = """
            {
              "dances": [ { "danceId": "SWZ", "description": "bob User=bob", "maxWeight": 0.1, "modified": "2014-03-19T12:35:23" } ],
              "cachedSongs": [
                "SongId={b8021347-433d-4607-99b5-33fe2184e655}\t.Create=\tUser=bob\tTime=3/19/2014 12:35:23 PM\tTitle=User=bob\tArtist=bob\t.Edit=\tUser=batch-a|P\tUserProxy=Bob\t.Edit=\tUser=stranger"
              ]
            }
            """;

        var result = UserMapper.AnonymizeDanceStats(json, BuildDictionary(bob, batch));

        var expected = json
            .Replace("\\tUser=bob", $"\\tUser={bob.Id}")
            .Replace("UserProxy=Bob", $"UserProxy={bob.Id}")
            .Replace("User=stranger", $"User={StrangerId(result)}");
        Assert.IsTrue(Newtonsoft.Json.Linq.JToken.DeepEquals(
            Newtonsoft.Json.Linq.JToken.Parse(expected), Newtonsoft.Json.Linq.JToken.Parse(result)), result);
        Assert.Contains("\"2014-03-19T12:35:23\"", result);
    }

    private static string StrangerId(string stats)
    {
        var id = System.Text.RegularExpressions.Regex.Match(stats, @"\\tUser=([^\\""]*)""").Groups[1].Value;
        Assert.IsTrue(Guid.TryParse(id, out _), $"'{id}' isn't an id");
        return id;
    }

    [TestMethod]
    [DataRow(true, false, DisplayName = "No such users")]
    [DataRow(false, false, DisplayName = "Database down")]
    [DataRow(false, true, DisplayName = "Database down, signed in")]
    public void AnonymizeHistory_UnmatchedUsersStayDistinct(bool usersLoaded, bool isAuthenticated)
    {
        // Votes are counted per user, so one name for everybody would merge them
        var dict = usersLoaded
            ? BuildDictionary(new ApplicationUser("other", pseudo: false) { Id = Guid.NewGuid().ToString() })
            : BuildDictionary();

        var values = UserMapper.AnonymizeHistory(
                BuildHistory("ann", "ben", "Ann"), dict, isAuthenticated)
            .Properties.Select(p => p.Value).ToList();

        Assert.IsTrue(values.All(v => Guid.TryParse(v, out _)), string.Join(", ", values));
        Assert.AreEqual(values[0], values[2]);
        Assert.AreNotEqual(values[0], values[1]);
    }

    [TestMethod]
    public void AnonymizeHistory_KeepsAnIdWhenTheDatabaseIsDown()
    {
        // The fallback snapshot's users are ids already
        var id = Guid.NewGuid().ToString();

        var result = UserMapper.AnonymizeHistory(BuildHistory(id), BuildDictionary(), isAuthenticated: false);

        Assert.AreEqual(id, result.Properties[0].Value);
    }

    [TestMethod]
    public void AnonymizeHistory_FindsEncodedAndPaddedNames()
    {
        var dancer = new ApplicationUser("Rock'n'Roll", pseudo: false) { Id = Guid.NewGuid().ToString() };
        var pseudo = new ApplicationUser("batch-a", pseudo: true) { Id = Guid.NewGuid().ToString() };

        var result = UserMapper.AnonymizeHistory(
            BuildHistory("Rock&#x27;n&#x27;Roll", "batch-a |P"), BuildDictionary(dancer, pseudo),
            isAuthenticated: false);

        Assert.AreEqual(dancer.Id, result.Properties[0].Value);
        Assert.AreEqual("batch-a |P", result.Properties[1].Value);
    }

    [TestMethod]
    public void AnonymizeDanceStats_WithNoUsersLoaded_Throws()
    {
        _ = Assert.ThrowsExactly<InvalidOperationException>(
            () => UserMapper.AnonymizeDanceStats("{}", BuildDictionary()));
    }

    /// <summary>
    /// The snapshot is public, in source control and on the site, so its songs may only name
    /// pseudo-users. Export it with /Admin/Operations/ExportFallbacks, which anonymizes the rest.
    /// </summary>
    [TestMethod]
    public void FallbackSnapshot_NamesNoRealUsers()
    {
        var songs = Newtonsoft.Json.Linq.JObject.Parse(ReadFallbackSnapshot())["cachedSongs"]!;
        var users = songs
            .SelectMany(s => ((string)s)!.Split('\t'))
            .Where(p => p.StartsWith("User=") || p.StartsWith("UserProxy="))
            .Select(p => p[(p.IndexOf('=') + 1)..])
            .ToList();
        Assert.IsTrue(users.Count > 1000, "Found too few users in the snapshot's songs");

        var named = users
            .Where(u => !u.EndsWith("|P") && !Guid.TryParse(u, out _))
            .Distinct()
            .Count();
        Assert.AreEqual(0, named, "The snapshot's songs name real users");
    }

    private static string ReadFallbackSnapshot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "m4d", "ClientApp", "src", "assets", "content",
                "dance-environment-fallback.json");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }
        Assert.Fail("Couldn't find dance-environment-fallback.json above the test directory");
        return null;
    }
}
