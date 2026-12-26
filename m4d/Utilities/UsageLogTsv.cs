using CsvHelper;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace m4d.Utilities;

/// <summary>
/// Reads the tab-separated UsageLog export consumed by the admin usage loaders
/// (see architecture/runbooks/analyze-usage-logs.md for the file format).
/// </summary>
/// <remarks>
/// Columns are mapped by hand rather than with <c>GetRecords&lt;UsageLog&gt;()</c>: CsvHelper's
/// record mapping is source-generated and needs a <c>[CsvRecord]</c> partial type, which would
/// pull CsvHelper into m4dModels.
/// </remarks>
public static class UsageLogTsv
{
    private static readonly CsvReaderOptions Options = new()
    {
        Separator = '\t',
        Mode = CsvMode.NoEscape
    };

    /// <summary>
    /// Lazily reads UsageLog records from <paramref name="reader"/>. The first row is a header
    /// whose column names match the UsageLog properties; fields are neither quoted nor escaped.
    /// The reader is left open.
    /// </summary>
    public static IEnumerable<UsageLog> Read(TextReader reader)
    {
        using var csv = CsvReader.Create(reader, Options, leaveOpen: true);
        Columns columns = null;

        while (csv.Read())
        {
            columns ??= new Columns(csv);
            yield return new UsageLog
            {
                Id = csv.Parse<long>(columns.Id),
                UsageId = csv.GetString(columns.UsageId),
                UserName = csv.GetString(columns.UserName),
                Date = csv.Parse<DateTimeOffset>(columns.Date),
                Page = csv.GetString(columns.Page),
                Query = csv.GetString(columns.Query),
                Filter = csv.GetString(columns.Filter),
                Referrer = csv.GetString(columns.Referrer),
                UserAgent = csv.GetString(columns.UserAgent)
            };
        }
    }

    /// <summary>The columns <see cref="Write"/> puts in the header row, in order.</summary>
    public static readonly IReadOnlyList<string> ColumnNames =
    [
        nameof(UsageLog.Id), nameof(UsageLog.UsageId), nameof(UsageLog.UserName), nameof(UsageLog.Date),
        nameof(UsageLog.Page), nameof(UsageLog.Query), nameof(UsageLog.Filter), nameof(UsageLog.Referrer),
        nameof(UsageLog.UserAgent)
    ];

    /// <summary>UTF-8 without a byte order mark, the files' encoding.</summary>
    public static readonly Encoding FileEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <paramref name="records"/> in the format <see cref="Read"/> takes, the same as
    /// scripts/usage-log-export.cs writes: a header row, then one row per record, tab-separated
    /// and unquoted, with LF line ends. Tabs, carriage returns and newlines in values become
    /// spaces, a null becomes an empty field, and Date is round-trip ("o") format. Returns the
    /// number of rows written.
    /// </summary>
    public static int Write(TextWriter writer, IEnumerable<UsageLog> records)
    {
        WriteHeader(writer);
        return WriteRows(writer, records);
    }

    /// <summary>The header row of <see cref="Write"/>, for a file written a chunk at a time with <see cref="WriteRows"/>.</summary>
    public static void WriteHeader(TextWriter writer)
    {
        writer.Write(string.Join('\t', ColumnNames));
        writer.Write('\n');
    }

    /// <summary>The rows of <see cref="Write"/>, without the header. Returns the number written.</summary>
    public static int WriteRows(TextWriter writer, IEnumerable<UsageLog> records)
    {
        var count = 0;
        foreach (var r in records)
        {
            writer.Write(string.Join('\t',
                r.Id.ToString(CultureInfo.InvariantCulture), Clean(r.UsageId), Clean(r.UserName),
                r.Date.ToString("o", CultureInfo.InvariantCulture), Clean(r.Page), Clean(r.Query),
                Clean(r.Filter), Clean(r.Referrer), Clean(r.UserAgent)));
            writer.Write('\n');
            count++;
        }
        return count;
    }

    private static string Clean(string value) =>
        value == null ? "" : value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    // Resolved once per file; GetFieldIndex throws when the header lacks a column.
    private sealed class Columns(CsvReader csv)
    {
        public readonly int Id = csv.GetFieldIndex(nameof(UsageLog.Id));
        public readonly int UsageId = csv.GetFieldIndex(nameof(UsageLog.UsageId));
        public readonly int UserName = csv.GetFieldIndex(nameof(UsageLog.UserName));
        public readonly int Date = csv.GetFieldIndex(nameof(UsageLog.Date));
        public readonly int Page = csv.GetFieldIndex(nameof(UsageLog.Page));
        public readonly int Query = csv.GetFieldIndex(nameof(UsageLog.Query));
        public readonly int Filter = csv.GetFieldIndex(nameof(UsageLog.Filter));
        public readonly int Referrer = csv.GetFieldIndex(nameof(UsageLog.Referrer));
        public readonly int UserAgent = csv.GetFieldIndex(nameof(UsageLog.UserAgent));
    }
}

/// <summary>
/// A usage export file's name: <c>usage-&lt;period&gt;-&lt;firstId&gt;-&lt;lastId&gt;.tsv.gz</c>, where
/// the period is a month (<c>yyyy-MM</c>, the archive scripts/usage-log-export.cs wrote) or a day
/// (<c>yyyy-MM-dd</c>, the nightly UsageLogExportService). Each file holds the rows with Ids from
/// <see cref="FirstId"/> to <see cref="LastId"/>, in order, so the highest <see cref="LastId"/>
/// is how far the export has got.
/// </summary>
/// <param name="Name">The full name, with any folder (<c>daily/</c>, <c>archive/</c>).</param>
public sealed partial record UsageLogFileName(string Name, string Period, long FirstId, long LastId)
{
    [GeneratedRegex(@"^usage-(\d{4}-\d{2}(?:-\d{2})?)-(\d+)-(\d+)\.tsv\.gz$")]
    private static partial Regex Pattern();

    /// <summary>The parsed name, or null when <paramref name="name"/> isn't a usage export file.</summary>
    public static UsageLogFileName Parse(string name)
    {
        var slash = name.LastIndexOf('/');
        var match = Pattern().Match(slash < 0 ? name : name[(slash + 1)..]);
        return match.Success
            && long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            && long.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var last)
            && first <= last
                ? new UsageLogFileName(name, match.Groups[1].Value, first, last)
                : null;
    }

    /// <summary>The name of a nightly file written on <paramref name="day"/>, under <c>daily/</c>.</summary>
    public static string Daily(DateOnly day, long firstId, long lastId) =>
        $"daily/usage-{day:yyyy-MM-dd}-{firstId}-{lastId}.tsv.gz";
}
