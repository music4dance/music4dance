using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <summary>
    /// Adds <c>Searches.QueryHash</c>, a non-persisted computed SHA-256 of <c>UPPER(Query)</c>, and
    /// <c>IX_Searches_QueryHash_ApplicationUserId</c>, so <c>SongSearch.LogSearch</c> seeks instead
    /// of scanning the table on every logged search (#504).
    ///
    /// <para>
    /// <c>Up</c> is hand-written SQL rather than the generated <c>AddColumn</c>/<c>CreateIndex</c>,
    /// for two reasons:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// Production builds both objects by hand before the deploy
    /// (<c>architecture/runbooks/searches-query-hash-index.md</c>): the startup migration runs with
    /// a 60-second command timeout, too short to build an index on a busy S0. Each statement checks
    /// first, so the startup migration then only records itself.
    /// </item>
    /// <item>
    /// The index is built online (it doesn't block the inserts and updates <c>LogSearch</c> makes)
    /// where the edition allows it: Azure SQL Database, Managed Instance, and Enterprise or
    /// Developer. LocalDB is Express, which refuses <c>ONLINE = ON</c> (Msg 1712), so it gets an
    /// ordinary build.
    /// </item>
    /// </list>
    /// </summary>
    public partial class SearchesQueryHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Non-persisted, so this is a metadata-only change that rewrites no rows
            migrationBuilder.Sql("""
                IF COL_LENGTH('dbo.Searches', 'QueryHash') IS NULL
                    ALTER TABLE dbo.Searches ADD QueryHash AS CAST(HASHBYTES('SHA2_256', UPPER([Query])) AS binary(32));
                """);

            // EngineEdition: 3 Enterprise/Developer, 5 Azure SQL Database, 8 Managed Instance. The
            // statement is built at run time: Express rejects ONLINE = ON when the batch is
            // compiled, even in a branch that never runs
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes
                               WHERE name = 'IX_Searches_QueryHash_ApplicationUserId'
                                 AND object_id = OBJECT_ID('dbo.Searches'))
                BEGIN
                    DECLARE @sql nvarchar(400) = N'CREATE NONCLUSTERED INDEX IX_Searches_QueryHash_ApplicationUserId '
                        + N'ON dbo.Searches (QueryHash, ApplicationUserId)';
                    IF CAST(SERVERPROPERTY('EngineEdition') AS int) IN (3, 5, 8)
                        SET @sql += N' WITH (ONLINE = ON)';
                    EXEC sys.sp_executesql @sql;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Searches_QueryHash_ApplicationUserId",
                table: "Searches");

            migrationBuilder.DropColumn(
                name: "QueryHash",
                table: "Searches");
        }
    }
}
