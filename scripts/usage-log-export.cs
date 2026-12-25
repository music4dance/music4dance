#!/usr/bin/env dotnet
#:package Microsoft.Data.SqlClient@6.1.8
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false
#:property Nullable=disable

// Exports dbo.UsageLog to gzip-compressed TSV files, then checks them against the database.
// Used by architecture/runbooks/usage-log-archive.md (step 2 of the usage-log scaling plan).
//
//   dotnet run scripts/usage-log-export.cs -- --server n8a541qjnq --database <db> --out <dir>
//   dotnet run scripts/usage-log-export.cs -- --connection "<connection string>" --out <dir>
//
// Options:
//   --server <name>       Azure SQL server (the .database.windows.net suffix is optional);
//                         signs in with the Entra account az is signed in to (az login)
//   --database <name>     database on --server
//   --connection <cs>     any connection string instead of --server/--database (e.g. LocalDB)
//   --out <dir>           where the files go; created if missing
//   --after-id <n>        export rows with Id > n (default 0)
//   --through-id <n>      export rows with Id <= n (default: the table's MAX(Id) at the start)
//   --verify-only         skip the export and check the files already in --out
//
// Files: usage-<yyyy-MM>-<firstId>-<lastId>.tsv.gz, one per calendar month (UTC) of Date. Each
// covers a contiguous Id range, so the highest lastId is a watermark for the next export. Date is
// the client's clock and an anonymous queue can wait days before it's sent, so a month's file
// starts at the first run of 100 consecutive rows dated after the current month (and not in the
// future); a straggler from an earlier month stays in the file it arrives in.
//
// Format: what m4d/Utilities/UsageLogTsv.cs reads. UTF-8 without BOM, a header row of the
// UsageLog property names, tab-separated, no quoting. Tabs, carriage returns and newlines in
// values become spaces; a null becomes an empty field; Date is round-trip ("o") format.
//
// The check, run after every export and by --verify-only: each file's rows are in strictly
// ascending Id order between the Ids in its name, its row count equals the database's count for
// that Id range, the ranges don't overlap, and their total equals the database's count for the
// whole span. Then 25 rows a file, spread across it, are read back from the database and
// compared field by field.

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

const int StreakToAdvance = 100;
const int SamplesPerFile = 25;
string[] Columns = ["Id", "UsageId", "UserName", "Date", "Page", "Query", "Filter", "Referrer", "UserAgent"];
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var namePattern = new Regex(@"^usage-(\d{4}-\d{2})-(\d+)-(\d+)\.tsv\.gz$");

var options = ParseArgs(args);
if (options == null)
{
    Console.Error.WriteLine("Usage: --server <name> --database <db> | --connection <cs>, --out <dir> " +
        "[--after-id n] [--through-id n] [--verify-only]. See the comment at the top of the script.");
    return 2;
}

await using var connection = new SqlConnection(options.ConnectionString);
if (options.UseAzCli)
{
    connection.AccessToken = AzCliToken();
}
await connection.OpenAsync();
Console.WriteLine($"Connected to {connection.DataSource} / {connection.Database}");
Directory.CreateDirectory(options.OutDir);

if (!options.VerifyOnly)
{
    var through = options.ThroughId ?? await Scalar<long?>("SELECT MAX(Id) FROM dbo.UsageLog") ?? 0;
    await Export(options.AfterId, through);
}

return await Verify() ? 0 : 1;

async Task Export(long afterId, long throughId)
{
    Console.WriteLine($"Exporting Id {afterId + 1:N0} to {throughId:N0}");
    var clock = Stopwatch.StartNew();
    var latestMonth = MonthOf(DateTimeOffset.UtcNow);

    await using var command = new SqlCommand(
        $"SELECT {string.Join(", ", Columns)} FROM dbo.UsageLog WHERE Id > @after AND Id <= @through ORDER BY Id",
        connection) { CommandTimeout = 0 };
    command.Parameters.AddWithValue("@after", afterId);
    command.Parameters.AddWithValue("@through", throughId);
    await using var reader = await command.ExecuteReaderAsync();

    MonthFile current = null;
    // Rows dated after the current file's month, held back until they make a run long enough to
    // start the next file
    var pending = new List<(string[] row, DateTime month)>();
    long total = 0;

    while (await reader.ReadAsync())
    {
        var row = Fields(reader);
        var month = MonthOf(reader.GetDateTimeOffset(3));
        current ??= new MonthFile(options.OutDir, month, utf8, Columns);
        Feed(row, month);

        if (++total % 250_000 == 0)
        {
            Console.WriteLine($"  {total:N0} rows, now in {current.Month:yyyy-MM} ({clock.Elapsed:hh\\:mm\\:ss})");
        }
    }

    // Nothing follows the rows still held back, so they start files of their own
    while (pending.Count > 0)
    {
        Cut();
    }
    current?.Close();
    Console.WriteLine($"Exported {total:N0} rows in {clock.Elapsed:hh\\:mm\\:ss}");

    void Feed(string[] row, DateTime month)
    {
        if (month > current.Month && month <= latestMonth)
        {
            pending.Add((row, month));
            if (pending.Count >= StreakToAdvance)
            {
                Cut();
            }
        }
        else
        {
            // A straggler from this month or earlier ends the run: what was held back stays here
            pending.ForEach(p => current.Write(p.row));
            pending.Clear();
            current.Write(row);
        }
    }

    // Starts the file for the earliest month among the held-back rows, then feeds those rows
    // through again, so a run that spans several small months is split between them. Each pass
    // writes at least the row with that earliest month, so it ends.
    void Cut()
    {
        var held = pending.ToList();
        pending.Clear();
        current.Close();
        current = new MonthFile(options.OutDir, held.Min(p => p.month), utf8, Columns);
        held.ForEach(p => Feed(p.row, p.month));
    }
}

async Task<bool> Verify()
{
    var files = Directory.GetFiles(options.OutDir, "usage-*.tsv.gz")
        .Select(path => (path, match: namePattern.Match(Path.GetFileName(path))))
        .Where(f => f.match.Success)
        .Select(f => (f.path, first: long.Parse(f.match.Groups[2].Value), last: long.Parse(f.match.Groups[3].Value)))
        .OrderBy(f => f.first)
        .ToList();
    if (files.Count == 0)
    {
        Console.Error.WriteLine($"No usage-*.tsv.gz files in {options.OutDir}");
        return false;
    }

    Console.WriteLine($"Checking {files.Count} files");
    var ok = true;
    long sum = 0;
    long previousLast = 0;

    foreach (var (path, first, last) in files)
    {
        var name = Path.GetFileName(path);
        if (first <= previousLast)
        {
            Console.Error.WriteLine($"  {name}: overlaps the previous file (which ends at {previousLast})");
            ok = false;
        }
        previousLast = last;

        var rows = ReadFile(path).ToList();
        var ids = rows.Select(r => long.Parse(r[0], CultureInfo.InvariantCulture)).ToList();
        var ascending = ids.Zip(ids.Skip(1)).All(p => p.First < p.Second);
        var bounded = ids.Count > 0 && ids[0] == first && ids[^1] == last;
        var dbCount = await Scalar<long>(
            "SELECT COUNT_BIG(*) FROM dbo.UsageLog WHERE Id BETWEEN @a AND @b", ("@a", first), ("@b", last));
        var mismatches = await CompareSample(rows);

        var fileOk = ascending && bounded && dbCount == rows.Count && mismatches == 0;
        ok &= fileOk;
        sum += rows.Count;
        Console.WriteLine($"  {name}: {rows.Count:N0} rows, database {dbCount:N0}" +
            (ascending ? "" : ", NOT ASCENDING") + (bounded ? "" : ", IDS DON'T MATCH THE NAME") +
            (mismatches == 0 ? "" : $", {mismatches} SAMPLED ROWS DIFFER") + (fileOk ? ", ok" : ""));
    }

    var spanCount = await Scalar<long>("SELECT COUNT_BIG(*) FROM dbo.UsageLog WHERE Id BETWEEN @a AND @b",
        ("@a", files[0].first), ("@b", files[^1].last));
    Console.WriteLine($"Files hold {sum:N0} rows; the database has {spanCount:N0} in Id {files[0].first:N0} to {files[^1].last:N0}");
    ok &= sum == spanCount;
    Console.WriteLine(ok ? "OK" : "FAILED");
    return ok;
}

async Task<int> CompareSample(List<string[]> rows)
{
    if (rows.Count == 0)
    {
        return 0;
    }

    var sample = Enumerable.Range(0, Math.Min(SamplesPerFile, rows.Count))
        .Select(i => rows[(int)((long)i * (rows.Count - 1) / Math.Max(1, SamplesPerFile - 1))])
        .DistinctBy(r => r[0])
        .ToList();
    var mismatches = 0;
    foreach (var expected in sample)
    {
        await using var command = new SqlCommand(
            $"SELECT {string.Join(", ", Columns)} FROM dbo.UsageLog WHERE Id = @id", connection);
        command.Parameters.AddWithValue("@id", long.Parse(expected[0], CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync() || !Fields(reader).SequenceEqual(expected))
        {
            mismatches++;
        }
    }
    return mismatches;
}

IEnumerable<string[]> ReadFile(string path)
{
    using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
    using var text = new StreamReader(stream, utf8);
    var header = text.ReadLine();
    if (header != string.Join('\t', Columns))
    {
        throw new InvalidDataException($"{path}: unexpected header '{header}'");
    }
    while (text.ReadLine() is { } line)
    {
        var fields = line.Split('\t');
        if (fields.Length != Columns.Length)
        {
            throw new InvalidDataException($"{path}: a row with {fields.Length} fields: {line}");
        }
        yield return fields;
    }
}

string[] Fields(SqlDataReader reader) =>
[
    reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
    Clean(reader, 1),
    Clean(reader, 2),
    reader.GetDateTimeOffset(3).ToString("o", CultureInfo.InvariantCulture),
    Clean(reader, 4),
    Clean(reader, 5),
    Clean(reader, 6),
    Clean(reader, 7),
    Clean(reader, 8)
];

static string Clean(SqlDataReader reader, int ordinal) =>
    reader.IsDBNull(ordinal)
        ? ""
        : reader.GetString(ordinal).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

static DateTime MonthOf(DateTimeOffset date) => new(date.UtcDateTime.Year, date.UtcDateTime.Month, 1);

async Task<T> Scalar<T>(string sql, params (string name, object value)[] parameters)
{
    await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
    foreach (var (name, value) in parameters)
    {
        command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is DBNull or null ? default : (T)result;
}

// SqlClient's Active Directory Default authentication can pick up another signed-in identity
// (Visual Studio's, for one), so take the token from az, the account the runbook signs in with
static string AzCliToken()
{
    var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "az")
    {
        RedirectStandardOutput = true,
        UseShellExecute = false
    };
    if (OperatingSystem.IsWindows())
    {
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("az");
    }
    foreach (var arg in new[] { "account", "get-access-token", "--resource", "https://database.windows.net/",
                 "--query", "accessToken", "-o", "tsv" })
    {
        start.ArgumentList.Add(arg);
    }
    using var az = Process.Start(start);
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
    var verifyOnly = false;
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--verify-only")
        {
            verifyOnly = true;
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

    if (!map.TryGetValue("out", out var outDir))
    {
        return null;
    }

    return new Options(connectionString, !map.ContainsKey("connection"), outDir,
        map.TryGetValue("after-id", out var after) ? long.Parse(after, CultureInfo.InvariantCulture) : 0,
        map.TryGetValue("through-id", out var through) ? long.Parse(through, CultureInfo.InvariantCulture) : null,
        verifyOnly);
}

record Options(string ConnectionString, bool UseAzCli, string OutDir, long AfterId, long? ThroughId, bool VerifyOnly);

/// <summary>One month's file: written under a temporary name, renamed with its Id range on Close.</summary>
sealed class MonthFile
{
    private readonly string _dir;
    private readonly string _partial;
    private readonly StreamWriter _writer;
    private long _first;
    private long _last;

    public DateTime Month { get; }

    public MonthFile(string dir, DateTime month, Encoding encoding, string[] columns)
    {
        _dir = dir;
        Month = month;
        _partial = Path.Combine(dir, $"usage-{month:yyyy-MM}.partial");
        _writer = new StreamWriter(
            new GZipStream(File.Create(_partial), CompressionLevel.SmallestSize), encoding) { NewLine = "\n" };
        _writer.WriteLine(string.Join('\t', columns));
    }

    public void Write(string[] row)
    {
        var id = long.Parse(row[0], CultureInfo.InvariantCulture);
        if (_first == 0)
        {
            _first = id;
        }
        _last = id;
        _writer.WriteLine(string.Join('\t', row));
    }

    public void Close()
    {
        _writer.Dispose();
        var final = Path.Combine(_dir, $"usage-{Month:yyyy-MM}-{_first}-{_last}.tsv.gz");
        File.Move(_partial, final, overwrite: false);
        Console.WriteLine($"  wrote {Path.GetFileName(final)}");
    }
}
