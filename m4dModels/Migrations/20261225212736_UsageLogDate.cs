using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace m4dModels.Migrations
{
    /// <summary>
    /// Adds <c>IX_UsageLog_Date</c>, for the admin usage pages' date windows and for the nightly
    /// export's retention delete (step 3 of <c>architecture/plans/usage-log-scaling.md</c>).
    ///
    /// <para>
    /// <c>Up</c> is hand-written SQL rather than the generated <c>CreateIndex</c>, as in
    /// <c>SearchesQueryHash</c>: production and test build the index by hand before the deploy
    /// (<c>architecture/runbooks/usage-log-purge.md</c>), because building it reads the whole
    /// table, which on an S0 takes longer than the startup migration's 60-second command timeout.
    /// The statement checks first, so the startup migration then only records itself. It builds
    /// online where the edition allows it (Azure SQL Database, Managed Instance, Enterprise or
    /// Developer); LocalDB is Express, which refuses <c>ONLINE = ON</c>.
    /// </para>
    /// </summary>
    public partial class UsageLogDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // EngineEdition: 3 Enterprise/Developer, 5 Azure SQL Database, 8 Managed Instance. The
            // statement is built at run time: Express rejects ONLINE = ON when the batch is
            // compiled, even in a branch that never runs
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes
                               WHERE name = 'IX_UsageLog_Date' AND object_id = OBJECT_ID('dbo.UsageLog'))
                BEGIN
                    DECLARE @sql nvarchar(400) = N'CREATE NONCLUSTERED INDEX IX_UsageLog_Date ON dbo.UsageLog (Date)';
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
                name: "IX_UsageLog_Date",
                table: "UsageLog");
        }
    }
}
