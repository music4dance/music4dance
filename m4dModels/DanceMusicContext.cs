using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.InMemory.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

using System.Data;
using System.Diagnostics;
using System.Linq.Expressions;

namespace m4dModels;

public class DanceMusicContext(DbContextOptions<DanceMusicContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public bool AutoDetectChangesEnabled
    {
        get => ChangeTracker.AutoDetectChangesEnabled;
        set => ChangeTracker.AutoDetectChangesEnabled = value;
    }

    // RelationalOptionsExtension is the public base of every relational provider's options
    // extension, so this reads the configured connection string without touching the
    // provider-specific internal types that FindExtension<SqlServerOptionsExtension> needs.
    // Extensions is keyed by concrete type, hence OfType rather than FindExtension.
    private string ConnectionString { get; } =
        options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault()?.ConnectionString;

    // Lets the no-external-service sandbox host (m4d.Sandbox, see
    // architecture/dev-testing/contributor-test-environments.md) share an in-memory database across
    // transient contexts the same way the real app shares a SQL Server connection string -
    // without this, playlist creation (PlayListController.Update) silently breaks under
    // UseInMemoryDatabase.
    // EF Core exposes no public API for reading back an in-memory store name, so this is the
    // one place we accept the internal options extension (EF1001).
#pragma warning disable EF1001
    private string InMemoryStoreName { get; } = options.FindExtension<InMemoryOptionsExtension>()?.StoreName;
#pragma warning restore EF1001

    public DanceMusicContext CreateTransientContext()
    {
        var builder = new DbContextOptionsBuilder<DanceMusicContext>();

        if (ConnectionString != null)
        {
            _ = builder.UseSqlServer(ConnectionString);
            _ = builder.EnableSensitiveDataLogging();
        }
        else if (InMemoryStoreName != null)
        {
            _ = builder.UseInMemoryDatabase(InMemoryStoreName);
        }
        else
        {
            throw new Exception("Cannot create a new dbcontext from a test context");
        }

        return new DanceMusicContext(builder.Options);
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        _ = builder.UseOpenIddict();

        _ = builder.Entity<Dance>().ToTable("Dances");
        _ = builder.Entity<DanceLink>().ToTable("DanceLink");
        _ = builder.Entity<PlayList>().ToTable("PlayLists");
        _ = builder.Entity<Search>().ToTable("Searches");
        _ = builder.Entity<TagGroup>().ToTable("TagGroups");
        _ = builder.Entity<ActivityLog>().ToTable("ActivityLog");
        _ = builder.Entity<UsageLog>().ToTable("UsageLog");
        _ = builder.Entity<CheckoutSession>().ToTable("CheckoutSessions");
        _ = builder.Entity<ServiceAccountToken>().ToTable("ServiceAccountTokens");
        _ = builder.Entity<SharedIdCandidate>().ToTable("SharedIdCandidates");

        _ = builder.Entity<Dance>().Property(dance => dance.Id).HasMaxLength(5);
        _ = builder.Entity<Dance>().Ignore(dance => dance.Info);

        _ = builder.Entity<TagGroup>().HasKey(tt => tt.Key);
        _ = builder.Entity<TagGroup>().Ignore(tt => tt.Count);
        _ = builder.Entity<TagGroup>().Ignore(tt => tt.Value);
        _ = builder.Entity<TagGroup>().Ignore(tt => tt.Category);
        _ = builder.Entity<TagGroup>().Ignore(tt => tt.Children);

        _ = builder.Entity<DanceLink>().HasKey(dl => dl.Id);
        _ = builder.Entity<DanceLink>().Property(dl => dl.Id).ValueGeneratedNever();

        _ = builder.Entity<ApplicationUser>().Property(u => u.Region).HasMaxLength(2);
        _ = builder.Entity<ApplicationUser>().Property(u => u.ServicePreference).HasMaxLength(10);
        _ = builder.Entity<ApplicationUser>().Property(u => u.LifetimePurchased).HasPrecision(18, 2);
        _ = builder.Entity<ApplicationUser>().Property(u => u.HitCount).HasDefaultValue(0);

        _ = builder.Entity<Search>().Property(u => u.Query).IsRequired();
        _ = builder.Entity<Search>().Ignore(u => u.Filter);
        // Non-persisted, so adding it rewrites no rows; HASHBYTES and UPPER are deterministic, so
        // the index can still key on it (#504). The SearchesQueryHash migration creates both by
        // hand (an online index build where the edition allows it), so the index isn't
        // IsCreatedOnline here
        _ = builder.Entity<Search>().Property(s => s.QueryHash)
            .HasColumnType("binary(32)")
            .HasComputedColumnSql(Search.QueryKeySql, stored: false);
        _ = builder.Entity<Search>().HasIndex(s => new { s.QueryHash, s.ApplicationUserId });
        // Search.QueryKey(@query) runs in the database, as Search.QueryKeySql does over the column,
        // so both sides of the lookup uppercase the same way. A function of the parameter only,
        // so the lookup still seeks the index.
        _ = builder.HasDbFunction(typeof(Search).GetMethod(nameof(Search.QueryKey), [typeof(string)]))
            .HasTranslation(args => new SqlUnaryExpression(
                ExpressionType.Convert,
                new SqlFunctionExpression(
                    "HASHBYTES",
                    [
                        new SqlFragmentExpression("'SHA2_256'"),
                        new SqlFunctionExpression("UPPER", [args[0]], nullable: true,
                            argumentsPropagateNullability: [true], typeof(string), args[0].TypeMapping),
                    ],
                    nullable: true, argumentsPropagateNullability: [false, true], typeof(byte[]),
                    new ByteArrayTypeMapping("varbinary(8000)", DbType.Binary, size: 8000)),
                typeof(byte[]),
                new ByteArrayTypeMapping("binary(32)", DbType.Binary, size: 32)));

        _ = builder.Entity<UsageLog>().Property(u => u.UsageId).IsRequired();
        _ = builder.Entity<UsageLog>().Property(u => u.UsageId).HasMaxLength(m4dModels.UsageLog.UsageIdLength);
        _ = builder.Entity<UsageLog>().Property(u => u.UserName);
        _ = builder.Entity<UsageLog>().Property(u => u.Page).HasMaxLength(m4dModels.UsageLog.PageLength);
        _ = builder.Entity<UsageLog>().Property(u => u.Query).HasMaxLength(m4dModels.UsageLog.QueryLength);
        _ = builder.Entity<UsageLog>().Property(u => u.Filter).HasMaxLength(m4dModels.UsageLog.FilterLength);
        _ = builder.Entity<UsageLog>().Property(u => u.Referrer).HasMaxLength(m4dModels.UsageLog.ReferrerLength);
        _ = builder.Entity<UsageLog>().Property(u => u.UserAgent).HasMaxLength(m4dModels.UsageLog.UserAgentLength);

        _ = builder.Entity<UsageLog>().HasIndex(u => u.UserName);
        _ = builder.Entity<UsageLog>().HasIndex(u => u.UsageId);
        // Built by hand in production before the deploy; see the UsageLogDate migration
        _ = builder.Entity<UsageLog>().HasIndex(u => u.Date);

        _ = builder.Entity<CheckoutSession>().HasKey(c => c.SessionId);
        _ = builder.Entity<CheckoutSession>().Property(c => c.SessionId).HasMaxLength(255);
        _ = builder.Entity<CheckoutSession>().Property(c => c.ApplicationUserId).HasMaxLength(450);

        _ = builder.Entity<ServiceAccountToken>().HasKey(t => t.Service);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.Service).HasMaxLength(32);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.AccountId).HasMaxLength(255);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.AccountName).HasMaxLength(255);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.Scopes).HasMaxLength(1024);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.AuthorizedBy).HasMaxLength(256);
        _ = builder.Entity<ServiceAccountToken>().Property(t => t.InvalidReason).HasMaxLength(1024);
        _ = builder.Entity<ServiceAccountToken>().Ignore(t => t.ExpiresAt);
        _ = builder.Entity<ServiceAccountToken>().Ignore(t => t.IsValid);

        _ = builder.Entity<SharedIdCandidate>().HasIndex(c => new { c.SongA, c.SongB }).IsUnique();
        _ = builder.Entity<SharedIdCandidate>().HasIndex(c => c.Status);
        _ = builder.Entity<SharedIdCandidate>().Property(c => c.ServiceIds).HasMaxLength(1024);
        _ = builder.Entity<SharedIdCandidate>().Property(c => c.Source).HasMaxLength(64);
        _ = builder.Entity<SharedIdCandidate>().Property(c => c.Detail).HasMaxLength(1024);
        _ = builder.Entity<SharedIdCandidate>().Property(c => c.ResolvedBy).HasMaxLength(256);

        // Partner API clients and key metadata; the key hashes live only in the partner-keys vault
        _ = builder.Entity<PartnerClient>().ToTable("PartnerClients");
        _ = builder.Entity<PartnerClient>().Property(c => c.Id).HasMaxLength(40);
        _ = builder.Entity<PartnerClient>().Property(c => c.Name).HasMaxLength(100).IsRequired();

        _ = builder.Entity<PartnerDeveloper>().ToTable("PartnerDevelopers");
        _ = builder.Entity<PartnerDeveloper>().HasKey(d => new { d.ClientId, d.UserId });
        _ = builder.Entity<PartnerDeveloper>().HasOne(d => d.Client).WithMany(c => c.Developers)
            .HasForeignKey(d => d.ClientId);
        _ = builder.Entity<PartnerDeveloper>().HasOne(d => d.User).WithMany()
            .HasForeignKey(d => d.UserId);

        _ = builder.Entity<PartnerApiKey>().ToTable("PartnerApiKeys");
        _ = builder.Entity<PartnerApiKey>().HasKey(k => k.KeyId);
        _ = builder.Entity<PartnerApiKey>().Property(k => k.KeyId).HasMaxLength(12);
        _ = builder.Entity<PartnerApiKey>().Property(k => k.Label).HasMaxLength(100);
        _ = builder.Entity<PartnerApiKey>().Property(k => k.CreatedBy).HasMaxLength(256);
        _ = builder.Entity<PartnerApiKey>().Property(k => k.RevokedBy).HasMaxLength(256);
        _ = builder.Entity<PartnerApiKey>().Ignore(k => k.IsActive);
        _ = builder.Entity<PartnerApiKey>().HasOne(k => k.Client).WithMany(c => c.Keys)
            .HasForeignKey(k => k.ClientId).IsRequired();

        // Partner API lookups that didn't match, drained from m4d-api's unmatched queue
        _ = builder.Entity<PartnerUnmatchedTrack>().ToTable("PartnerUnmatchedTracks");
        _ = builder.Entity<PartnerUnmatchedTrack>().HasIndex(t => t.TrackKey).IsUnique();
        _ = builder.Entity<PartnerUnmatchedTrack>().HasIndex(t => t.Status);
        // The drain (in the background) and an admin's action both set it; see PartnerUnmatchedTrack
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.Status).IsConcurrencyToken();
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.TrackKey).HasMaxLength(200).IsRequired();
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.Isrc).HasMaxLength(12);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.AppleMusicId).HasMaxLength(20);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.SpotifyId).HasMaxLength(22);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.Title).HasMaxLength(300);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.Artist).HasMaxLength(300);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.Match).HasMaxLength(16);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.CandidateSongIds).HasMaxLength(200);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.ClientId).HasMaxLength(40);
        _ = builder.Entity<PartnerUnmatchedTrack>().Property(t => t.ResolvedBy).HasMaxLength(256);
        _ = builder.Entity<PartnerUnmatchedTrack>().Ignore(t => t.HasIds);
        _ = builder.Entity<PartnerUnmatchedTrack>().Ignore(t => t.HasTrackId);
        _ = builder.Entity<PartnerUnmatchedTrack>().Ignore(t => t.IsOpen);
        _ = builder.Entity<PartnerUnmatchedTrack>().Ignore(t => t.Candidates);

        _ = builder.Entity<PartnerUnmatchedClient>().ToTable("PartnerUnmatchedClients");
        _ = builder.Entity<PartnerUnmatchedClient>().HasKey(c => new { c.TrackId, c.ClientId });
        _ = builder.Entity<PartnerUnmatchedClient>().HasIndex(c => c.ClientId);
        _ = builder.Entity<PartnerUnmatchedClient>().Property(c => c.ClientId).HasMaxLength(40);
        _ = builder.Entity<PartnerUnmatchedClient>().HasOne(c => c.Track).WithMany(t => t.Clients)
            .HasForeignKey(c => c.TrackId).OnDelete(DeleteBehavior.Cascade);

        // Offers: partner codes and perks for subscribers (architecture/users-admin/offers-and-codes.md)
        _ = builder.Entity<Offer>().ToTable("Offers");
        _ = builder.Entity<Offer>().Property(o => o.Id).HasMaxLength(64);
        _ = builder.Entity<Offer>().Property(o => o.Name).HasMaxLength(100).IsRequired();
        _ = builder.Entity<Offer>().Property(o => o.Description).HasMaxLength(4000);
        _ = builder.Entity<Offer>().Property(o => o.Instructions).HasMaxLength(4000);
        _ = builder.Entity<Offer>().Property(o => o.RedeemUrl).HasMaxLength(1024);
        _ = builder.Entity<Offer>().Property(o => o.SharedCode).HasMaxLength(100);
        _ = builder.Entity<Offer>().Property(o => o.SharedLink).HasMaxLength(1024);
        _ = builder.Entity<Offer>().Property(o => o.CreatedBy).HasMaxLength(256);
        _ = builder.Entity<Offer>().HasOne(o => o.PartnerClient).WithMany()
            .HasForeignKey(o => o.PartnerClientId).OnDelete(DeleteBehavior.SetNull);

        _ = builder.Entity<OfferCode>().ToTable("OfferCodes");
        _ = builder.Entity<OfferCode>().HasIndex(c => new { c.OfferId, c.Code }).IsUnique();
        _ = builder.Entity<OfferCode>().HasIndex(c => new { c.OfferId, c.Status });
        _ = builder.Entity<OfferCode>().Property(c => c.Code).HasMaxLength(100).IsRequired();
        _ = builder.Entity<OfferCode>().Property(c => c.Batch).HasMaxLength(50).IsRequired();
        _ = builder.Entity<OfferCode>().Property(c => c.Status).IsConcurrencyToken();
        _ = builder.Entity<OfferCode>().Property(c => c.ImportedBy).HasMaxLength(256);
        _ = builder.Entity<OfferCode>().Property(c => c.PurchaseSessionId).HasMaxLength(255);
        _ = builder.Entity<OfferCode>().HasOne(c => c.Offer).WithMany(o => o.Codes)
            .HasForeignKey(c => c.OfferId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        _ = builder.Entity<OfferCode>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(c => c.RedeemedByUserId).OnDelete(DeleteBehavior.SetNull);

        _ = builder.Entity<OfferClaim>().ToTable("OfferClaims");
        _ = builder.Entity<OfferClaim>().HasIndex(c => new { c.OfferId, c.UserId, c.LimitKey }).IsUnique()
            .HasFilter("[UserId] IS NOT NULL");
        _ = builder.Entity<OfferClaim>().Property(c => c.LimitKey).HasMaxLength(64).IsRequired();
        _ = builder.Entity<OfferClaim>().Property(c => c.Email).HasMaxLength(256);
        _ = builder.Entity<OfferClaim>().Property(c => c.RevokedBy).HasMaxLength(256);
        _ = builder.Entity<OfferClaim>().Property(c => c.Note).HasMaxLength(500);
        _ = builder.Entity<OfferClaim>().Ignore(c => c.IsRevoked);
        _ = builder.Entity<OfferClaim>().HasOne(c => c.Offer).WithMany(o => o.Claims)
            .HasForeignKey(c => c.OfferId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        _ = builder.Entity<OfferClaim>().HasOne(c => c.Code).WithMany(c => c.Claims)
            .HasForeignKey(c => c.OfferCodeId).OnDelete(DeleteBehavior.Restrict);
        _ = builder.Entity<OfferClaim>().HasOne(c => c.User).WithMany()
            .HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.SetNull);

        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }


    public override async Task<int> SaveChangesAsync(
        CancellationToken cancellationToken = default)
    {
        int ret;
        try
        {
            ret = await base.SaveChangesAsync(cancellationToken);
        }
        catch (Exception e) /* DbEntityValidationException */
        {
            // CORETODO: Figure out if we can get to better error handling
            Trace.WriteLineIf(
                TraceLevels.General.TraceError,
                e.InnerException == null
                    ? $"Failed on SaveChanges {e.Message}"
                    : $"Failed on SaveChanges {e.Message} {e.GetBaseException().Message}");

            //foreach (var err in e.EntityValidationErrors)
            //{
            //    foreach (var ve in err.ValidationErrors)
            //    {
            //        Trace.WriteLineIf(TraceLevels.General.TraceError, ve.ErrorMessage);
            //    }
            //}

            throw;
        }

        return ret;
    }

    /// <summary>
    /// Moves one account's offer claims to another, for a user merge (saved by the caller). When
    /// both accounts claimed under the same limit, the moved claim keeps its code and gets a key of
    /// its own, so the unique (OfferId, UserId, LimitKey) index still holds.
    /// </summary>
    public async Task MoveOfferClaims(string keepId, string mergeId)
    {
        var keptLimits = (await OfferClaims.Where(c => c.UserId == keepId)
                .Select(c => new { c.OfferId, c.LimitKey }).ToListAsync())
            .Select(k => (k.OfferId, k.LimitKey)).ToHashSet();
        foreach (var claim in await OfferClaims.Where(c => c.UserId == mergeId).ToListAsync())
        {
            if (keptLimits.Contains((claim.OfferId, claim.LimitKey)))
            {
                claim.LimitKey = $"merged-{claim.Id}";
            }

            claim.UserId = keepId;
        }
    }

    public async Task<List<Dance>> LoadDances()
    {
        return await Dances.Include(d => d.DanceLinks).ToListAsync();
    }

    #region Properties

    public DbSet<Dance> Dances { get; set; }
    public DbSet<DanceLink> DanceLinks { get; set; }
    public DbSet<TagGroup> TagGroups { get; set; }
    public DbSet<Search> Searches { get; set; }
    public DbSet<PlayList> PlayLists { get; set; }
    public DbSet<ActivityLog> ActivityLog { get; set; }

    public DbSet<UsageLog> UsageLog { get; set; }

    public DbSet<CheckoutSession> CheckoutSessions { get; set; }

    public DbSet<ServiceAccountToken> ServiceAccountTokens { get; set; }

    public DbSet<SharedIdCandidate> SharedIdCandidates { get; set; }

    public DbSet<PartnerClient> PartnerClients { get; set; }
    public DbSet<PartnerDeveloper> PartnerDevelopers { get; set; }
    public DbSet<PartnerApiKey> PartnerApiKeys { get; set; }
    public DbSet<PartnerUnmatchedTrack> PartnerUnmatchedTracks { get; set; }
    public DbSet<PartnerUnmatchedClient> PartnerUnmatchedClients { get; set; }

    public DbSet<Offer> Offers { get; set; }
    public DbSet<OfferCode> OfferCodes { get; set; }
    public DbSet<OfferClaim> OfferClaims { get; set; }
    #endregion
}
