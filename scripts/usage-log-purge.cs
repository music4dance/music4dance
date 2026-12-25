#!/usr/bin/env dotnet
#:package Microsoft.Data.SqlClient@6.1.8
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false
#:property Nullable=disable

// Deletes archived rows from dbo.UsageLog in small batches, backing off whenever the database is
// busy. Used by architecture/runbooks/usage-log-purge.md (step 3 of the usage-log scaling plan).
//
//   dotnet run scripts/usage-log-purge.cs -- --server n8a541qjnq --database <db> \
//     --archive local/logs/usage/archive --before-id <n>
//
// Options:
//   --server <name>       Azure SQL server (the .database.windows.net suffix is optional);
//                         signs in with the Entra account az is signed in to (az login)
//   --database <name>     database on --server
//   --connection <cs>     any connection string instead of --server/--database (e.g. LocalDB)
//   --archive <dir>       the files scripts/usage-log-export.cs wrote (and that were uploaded)
//   --before-id <n>       delete rows with Id < n. Must be the first Id of one of the files
//   --batch <n>           Ids per DELETE (default 5000)
//   --pause-ms <n>        wait between batches (default 500)
//   --max-percent <n>     wait while the last 15 s of CPU, data IO or log write is above this
//                         (default 50; read from sys.dm_db_resource_stats, Azure SQL only)
//   --dry-run             check the archive and report what would be deleted, delete nothing
//
// The safety check: the archive's file names (usage-<yyyy-MM>-<firstId>-<lastId>.tsv.gz) must
// cover Id 1 to n - 1 with no gaps, so a row is deleted only if its Id lies in a file. The export
// has already checked each file's row count against the copy it was made from, and the archive
// runbook checks the upload, so this doesn't read the files or count the database's rows (a count
// over millions of rows saturates an S0's IO for minutes).
//
// Each batch is one DELETE of an Id range, [lo, lo + batch), in its own transaction, so stopping
// it (Ctrl+C) at any point loses nothing and rerunning carries on from the lowest Id left.

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

var namePattern = new Regex(@"^usage-(\d{4}-\d{2})-(\d+)-(\d+)\.tsv\.gz$");

var options = ParseArgs(args);
if (options == null)
{
    Console.Error.WriteLine("Usage: --server <name> --database <db> | --connection <cs>, --archive <dir>, " +
        "--before-id n [--batch n] [--pause-ms n] [--max-percent n] [--dry-run]. " +
        "See the comment at the top of the script.");
    return 2;
}

if (!CheckArchive())
{
    return 1;
}

await using var connection = new SqlConnection(options.ConnectionString);
if (options.UseAzCli)
{
    connection.AccessToken = AzCliToken();
}
await connection.OpenAsync();
Console.WriteLine($"Connected to {connection.DataSource} / {connection.Database}");

var isAzure = await Scalar<int>("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)") is 5 or 8;
var lowest = await Scalar<long?>("SELECT MIN(Id) FROM dbo.UsageLog");
if (lowest == null || lowest >= options.BeforeId)
{
    Console.WriteLine($"Nothing to delete: the lowest Id is {lowest:N0}");
    return 0;
}

Console.WriteLine($"Deleting Id {lowest:N0} to {options.BeforeId - 1:N0}, {options.Batch:N0} Ids a batch" +
    (isAzure ? $", waiting while load is over {options.MaxPercent}%" : ""));
if (options.DryRun)
{
    Console.WriteLine("Dry run: nothing deleted");
    return 0;
}

var stop = false;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop = true;
    Console.WriteLine("Stopping after this batch");
};

var clock = Stopwatch.StartNew();
var deleteTime = TimeSpan.Zero;
var waited = TimeSpan.Zero;
long deleted = 0;
var batches = 0;
var lo = lowest.Value;

while (lo < options.BeforeId && !stop)
{
    waited += await WaitForQuiet();

    var hi = Math.Min(lo + options.Batch, options.BeforeId);
    var start = clock.Elapsed;
    await using (var command = new SqlCommand(
        "DELETE FROM dbo.UsageLog WHERE Id >= @lo AND Id < @hi", connection) { CommandTimeout = 300 })
    {
        command.Parameters.AddWithValue("@lo", lo);
        command.Parameters.AddWithValue("@hi", hi);
        deleted += await command.ExecuteNonQueryAsync();
    }
    deleteTime += clock.Elapsed - start;
    lo = hi;

    if (++batches % 20 == 0 || lo >= options.BeforeId)
    {
        Console.WriteLine($"  {deleted:N0} rows deleted, through Id {lo - 1:N0} ({clock.Elapsed:hh\\:mm\\:ss}; " +
            $"{deleteTime.TotalMilliseconds / batches:N0} ms a batch, {waited:hh\\:mm\\:ss} waiting for quiet)");
    }

    if (options.PauseMs > 0)
    {
        await Task.Delay(options.PauseMs);
    }
}

Console.WriteLine($"{(stop ? "Stopped" : "Done")}: {deleted:N0} rows deleted in {batches:N0} batches, " +
    $"{clock.Elapsed:hh\\:mm\\:ss}. The lowest Id left is " +
    $"{await Scalar<long?>("SELECT MIN(Id) FROM dbo.UsageLog"):N0}");
return 0;

// The archive's files must cover Id 1 to before-id - 1, contiguously, and before-id must start a file
bool CheckArchive()
{
    if (!Directory.Exists(options.Archive))
    {
        Console.Error.WriteLine($"No archive folder at {options.Archive}");
        return false;
    }

    var ranges = Directory.GetFiles(options.Archive, "usage-*.tsv.gz")
        .Select(path => namePattern.Match(Path.GetFileName(path)))
        .Where(m => m.Success)
        .Select(m => (first: long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            last: long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)))
        .OrderBy(r => r.first)
        .ToList();

    long next = 1;
    foreach (var (first, last) in ranges.TakeWhile(r => r.first < options.BeforeId))
    {
        if (first != next)
        {
            Console.Error.WriteLine($"The archive has a gap or overlap at Id {next:N0} (next file starts at {first:N0})");
            return false;
        }
        next = last + 1;
    }

    if (next != options.BeforeId)
    {
        Console.Error.WriteLine($"--before-id {options.BeforeId:N0} isn't the first Id of an archive file; " +
            $"the files below it end at {next - 1:N0}. Files start at: " +
            string.Join(", ", ranges.Select(r => r.first.ToString("N0", CultureInfo.InvariantCulture))));
        return false;
    }

    Console.WriteLine($"Archive covers Id 1 to {next - 1:N0} in {ranges.Count(r => r.first < options.BeforeId)} files");
    return true;
}

// Waits until the last 15-second sample of CPU, data IO and log write are all under the limit
async Task<TimeSpan> WaitForQuiet()
{
    if (!isAzure || options.MaxPercent >= 100)
    {
        return TimeSpan.Zero;
    }

    var waitClock = Stopwatch.StartNew();
    var reported = false;
    while (!stop)
    {
        var load = await Scalar<decimal?>(
            "SELECT TOP 1 (SELECT MAX(v) FROM (VALUES (avg_cpu_percent), (avg_data_io_percent), " +
            "(avg_log_write_percent)) x(v)) FROM sys.dm_db_resource_stats ORDER BY end_time DESC") ?? 0;
        if (load <= options.MaxPercent)
        {
            break;
        }
        if (!reported)
        {
            Console.WriteLine($"  load {load:N0}%: waiting");
            reported = true;
        }
        await Task.Delay(TimeSpan.FromSeconds(15));
    }
    return waitClock.Elapsed;
}

async Task<T> Scalar<T>(string sql)
{
    await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
    var value = await command.ExecuteScalarAsync();
    return value is null or DBNull ? default : (T)value;
}

static string AzCliToken()
{
    var info = new ProcessStartInfo
    {
        FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "az",
        RedirectStandardOutput = true,
        UseShellExecute = false,
    };
    if (OperatingSystem.IsWindows())
    {
        info.ArgumentList.Add("/c");
        info.ArgumentList.Add("az");
    }
    foreach (var arg in new[] { "account", "get-access-token", "--resource", "https://database.windows.net/",
                 "--query", "accessToken", "-o", "tsv" })
    {
        info.ArgumentList.Add(arg);
    }

    using var az = Process.Start(info) ?? throw new InvalidOperationException("couldn't start az");
    var token = az.StandardOutput.ReadToEnd().Trim();
    az.WaitForExit();
    if (az.ExitCode != 0 || token.Length == 0)
    {
        throw new InvalidOperationException("az account get-access-token failed: run az login first");
    }
    return token;
}

static Options ParseArgs(string[] args)
{
    var map = new Dictionary<string, string>();
    var dryRun = false;
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--dry-run")
        {
            dryRun = true;
        }
        else if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
        {
            map[args[i][2..]] = args[++i];
        }
        else
        {
            return null;
        }
    }

    string connectionString;
    if (map.TryGetValue("connection", out var given))
    {
        connectionString = given;
    }
    else if (map.TryGetValue("server", out var server) && map.TryGetValue("database", out var database))
    {
        var host = server.Contains('.') ? server : $"{server}.database.windows.net";
        connectionString = $"Server=tcp:{host},1433;Database={database};Encrypt=True;Connect Timeout=120";
    }
    else
    {
        return null;
    }

    if (!map.TryGetValue("archive", out var archive) || !map.TryGetValue("before-id", out var before))
    {
        return null;
    }

    long Number(string key, long fallback) =>
        map.TryGetValue(key, out var value) ? long.Parse(value, CultureInfo.InvariantCulture) : fallback;

    return new Options(connectionString, !map.ContainsKey("connection"), archive,
        long.Parse(before, CultureInfo.InvariantCulture), (int)Number("batch", 5000),
        (int)Number("pause-ms", 500), (int)Number("max-percent", 50), dryRun);
}

record Options(string ConnectionString, bool UseAzCli, string Archive, long BeforeId, int Batch, int PauseMs,
    int MaxPercent, bool DryRun);
