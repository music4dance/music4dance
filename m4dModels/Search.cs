using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;

namespace m4dModels;

public sealed class Search
{
    public void Update(ApplicationUser user, string name, string query, bool favorite,
        int count, DateTime created,
        DateTime modified, int? mostRecentPage = null)
    {
        ApplicationUser = user;
        Name = name;
        Query = query;
        Favorite = favorite;
        Count = count;
        Created = created;
        Modified = modified;
        MostRecentPage = mostRecentPage;
    }

    public long Id { get; set; }
    public string ApplicationUserId { get; set; }
    public ApplicationUser ApplicationUser { get; set; }

    public string Name { get; set; }
    public string Query { get; set; }
    public bool Favorite { get; set; }
    public int Count { get; set; }
    public DateTime Created { get; set; }
    public DateTime Modified { get; set; }
    public int? MostRecentPage { get; set; }

    /// <summary>
    /// SHA-256 of <see cref="Query"/> uppercased (<see cref="QueryKeySql"/>), a non-persisted
    /// computed column the database fills in. <c>Query</c> is <c>nvarchar(max)</c> and can't be
    /// an index key, so the lookup in <c>SongSearch.LogSearch</c> seeks
    /// <c>IX_Searches_QueryHash_ApplicationUserId</c> instead of scanning the table (#504).
    /// </summary>
    public byte[] QueryHash { get; set; }

    /// <summary>
    /// The computed column's definition. Uppercased so that, like the case-insensitive collation
    /// the lookup matched on before the hash, two queries that differ only in case are one search.
    /// </summary>
    public const string QueryKeySql = "CAST(HASHBYTES('SHA2_256', UPPER([Query])) AS binary(32))";

    /// <summary>
    /// <see cref="QueryHash"/> for <paramref name="query"/>. In a query against SQL Server the
    /// database computes it (DanceMusicContext maps this as a function translated to the same SQL
    /// as <see cref="QueryKeySql"/>), because .NET's <c>ToUpperInvariant</c> and SQL Server's
    /// <c>UPPER</c> disagree on hundreds of characters (<c>ș</c>, <c>ı</c>, <c>µ</c> among them).
    /// This body runs only outside such a query: in the in-memory provider the tests use, and for
    /// the value <c>LogSearch</c> sets on a new row, which SQL Server ignores.
    /// </summary>
    public static byte[] QueryKey(string query) =>
        SHA256.HashData(Encoding.Unicode.GetBytes(query.ToUpperInvariant()));

    /// <summary>
    /// The row for <paramref name="query"/>, in any case, owned by
    /// <paramref name="applicationUserId"/> (null: the anonymous row), found by seeking the hash.
    /// The hash is the identity: SHA-256 doesn't collide in practice, and comparing <c>Query</c>
    /// as well would compare case-sensitively in the in-memory provider.
    /// </summary>
    public static Expression<Func<Search, bool>> SameSearch(string applicationUserId, string query) =>
        s => s.QueryHash == QueryKey(query) && s.ApplicationUserId == applicationUserId;

    [NotMapped]
    public SongFilter Filter => SongFilter.Create(false, Query);

    [NotMapped]
    public string Spotify { get; set; }
}
