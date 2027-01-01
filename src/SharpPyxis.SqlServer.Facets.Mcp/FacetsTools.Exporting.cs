using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace SharpPyxis.SqlServer.Facets.Mcp;

// The exports: where they go. The root belongs to the user, declared with configure; the agent only
// names a folder under it, one level deep, with each export: remembered, it would be shared by every
// conversation this process serves.
internal sealed partial class FacetsTools
{
    /// <summary>Lists the folders already under the export root of a connection.</summary>
    [McpServerTool(Name = "list_export_folders", ReadOnly = true, Idempotent = true)]
    [Description("Lists the folders already under the export root of a SQL Server connection, where query_to_file "
               + "writes its files. Call it before the first export of a subject, to find the folder an earlier "
               + "conversation gave it; query_to_file then takes the folder in its own parameter.")]
    public string ListExportFolders(
        [Description(ConnectionParameter)] string? connection = null,
        [Description(DatabaseParameter)] string? database = null)
    {
        if (!TryResolve(connection, database, out var target, out var unresolved))
            return unresolved;

        var root = target.ExportRoot;
        var folders = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

        return target.Stamp($"Export root: {root}\n" + (folders.Count == 0 ? "No folder yet." : "Folders:\n" + string.Join('\n', folders)));
    }

    // What query_to_file says of itself on a server that publishes. The parameters are the same; where the
    // file goes, and what the agent does with the answer, are not.
    private const string PublishedDescription =
        "Runs the same request as query and writes the whole result to a CSV file, which the user downloads from a "
        + "link. Returns the link and a sheet that says what the file holds, never the rows: give the user the link as "
        + "it is, and do not open it. A long export returns its link before the file is ready; the link says so to "
        + "whoever opens it, so do not ask for the same export again. The user may pass the link on to a colleague. "
        + "No cap on the rows; top limits them when given. Columns that are export only are accepted as dimensions "
        + "and measures, and in a filter with empty or not empty only. Use it when the user wants the result as a "
        + "file, or when query was cut and every row is needed. The file opens in Excel: separated by ;, UTF-8, dates "
        + "as 2026-01-31, decimals with a point, booleans as 1 or 0.";

    /// <summary>Runs a request as query does, and writes the whole result to a file, on the workstation or behind a link.</summary>
    [McpServerTool(Name = "query_to_file")]
    [Description("Runs the same request as query and writes the whole result to a CSV file on this machine, under "
               + "the export root of the connection, with a .json sheet beside it that says what the file holds. "
               + "Returns the path, the number of rows and the sheet, never the rows: do not try to read the file, "
               + "it is for the user. No cap on the rows; top limits them when given. Columns that are export only "
               + "are accepted as dimensions and measures, and in a filter with empty or not empty only. Use it when "
               + "the user wants the result as a file, or when query was cut and every row is needed. The file opens "
               + "in Excel: separated by ;, UTF-8, dates as 2026-01-31, decimals with a point, booleans as 1 or 0.")]
    public Task<string> QueryToFile(
        McpServer server,
        [Description("Name of the view, as list_views gives it.")] string view,
        [Description("What the file holds, in a few words: it names the file, after the date and time, such as 'Customers with an e-mail'.")]
        string label,
        [Description("Columns that group the rows, in the order of the file. A date takes a level: year, quarter, month, week or day. To write each row of the view, group by its identifier.")]
        QueryDimension[]? dimensions = null,
        [Description("Columns folded over each group, with an aggregation: sum, avg, min, max, count or count distinct.")]
        QueryMeasure[]? measures = null,
        [Description("Conditions every row must satisfy. Operators: equals, in, between, less, less or equal, greater, greater or equal, contains, empty, not empty.")]
        QueryFilter[]? filters = null,
        [Description("Which columns order the rows, the first one first, each next one breaking ties: 'dimension' or 'measure', its index in the request, and whether descending. Default: the first measure descending.")]
        QueryOrder[]? orderBy = null,
        [Description("How many rows at most. Omit for all of them.")]
        int? top = null,
        [Description("Folder of the file under the export root, named after the subject in a few words, such as "
                   + "'Customers without an order in 2026'. Give the same one to every export of a subject, and propose a "
                   + "new one when the subject changes. One level: a path is not accepted. Omit for the root itself.")]
        string? folder = null,
        [Description(ConnectionParameter)] string? connection = null,
        [Description(DatabaseParameter)] string? database = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        QueryToFileAsync(
            view, label, dimensions, measures, filters, orderBy, top, folder, connection, database, Author(server),
            progress is null ? null : rows => progress.Report(new ProgressNotificationValue { Progress = rows, Message = $"{rows} rows written" }),
            cancellationToken);

    // Apart from the tool, so that the tests run it without a protocol: the client is given, not read.
    internal async Task<string> QueryToFileAsync(
        string view, string label, QueryDimension[]? dimensions, QueryMeasure[]? measures, QueryFilter[]? filters,
        QueryOrder[]? orderBy, int? top, string? folder, string? connection, string? database, string client, Action<long>? onRows,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(connection, database, out var target, out var unresolved))
            return unresolved;

        var faults = new List<string>();
        var request = BuildRequest(view, dimensions, measures, filters, orderBy, top, faults);
        var name = ExportLocation.FolderName(label);
        if (name is null)
            faults.Add($"The label '{label}' leaves no usable file name: give a few words.");
        var folderName = folder is { Length: > 0 } ? ExportLocation.FolderName(folder) : null;
        if (folder is { Length: > 0 } && folderName is null)
            faults.Add($"The folder '{folder}' leaves no usable name: give a few words, without a path.");
        if (faults.Count > 0 || name is null)
            return target.Stamp("Refused: " + string.Join(" ", faults));

        using var sqlConnection = new SqlConnection(target.ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);
        var catalog = await CatalogReader.ReadAsync(sqlConnection, cancellationToken);

        ComposedQuery composed;
        try
        {
            composed = SqlComposer.ComposeForFile(catalog, request);
        }
        catch (QueryRefusedException refusal)
        {
            return target.Stamp("Refused: " + string.Join(" ", refusal.Faults));
        }

        var now = DateTimeOffset.Now;
        var stem = $"{now.ToString("yyyy-MM-dd_HH-mm", CultureInfo.InvariantCulture)}_{name}";
        if (settings.Publication is { } publication)
            return target.Stamp(await PublishAsync(
                publication, target.ConnectionString, composed, stem + ".csv",
                rows => Serialize(Describe(target, composed, request, stem + ".csv", folder: null, rows, now, client)),
                cancellationToken));

        var path = folderName is null ? target.ExportRoot : Path.Combine(target.ExportRoot, folderName);
        Directory.CreateDirectory(path);
        var csv = ReservePath(path, stem);
        long rows;
        string json;
        try
        {
            rows = await FileExport.WriteAsync(sqlConnection, composed, csv, onRows, cancellationToken);
            if (rows == 0)
                return target.Stamp("No row matches the request: no file was written.");

            json = Serialize(Describe(target, composed, request, Path.GetFileName(csv), path, rows, now, client));
            await File.WriteAllTextAsync(Path.ChangeExtension(csv, ".json"), json, new UTF8Encoding(false), cancellationToken);
        }
        finally
        {
            Reserved.TryRemove(csv, out _);
        }

        var report = new StringBuilder($"Written: {csv}\n{rows} rows. They are in the file only, for the user: do not read it.\n");
        // Said back each time, as Windows accepts it: nothing else keeps the exports of a subject together.
        report.Append(folderName is null
            ? "No folder was given, so the file went to the export root: the parameter folder groups the files of a subject.\n"
            : $"Folder: {folderName}. Give the same one to the next export of this subject.\n");
        report.Append($"Sheet, beside the file as {Path.GetFileName(Path.ChangeExtension(csv, ".json"))}:\n{json}");
        return target.Stamp(report.ToString());
    }

    // The link is given whatever the state, except when no file will come: opened early, it says the file
    // is being prepared. The call may be cancelled while it waits here, and the export goes on.
    private async Task<string> PublishAsync(
        PublicationSettings publication, string connectionString, ComposedQuery composed, string fileName,
        Func<long?, string> sheet, CancellationToken cancellationToken)
    {
        var (exports, runner, server) = _published!.Value;

        // Asked before the query: a file nobody can download is not worth reading a whole view. What holds
        // the address goes to the log, for whoever runs this machine.
        if (!await server.IsAnsweredAsync(cancellationToken))
            return "Refused: the address this server gives its files from is held by something else on its machine, so a link would lead "
                   + "nowhere. Nothing was written, and query still works. Tell the user, and that the log of this server says what to look at.";

        // Files past their date may still be there, until the next sweep: they are no reason to refuse.
        if (exports.Room() <= 0)
            exports.Sweep();
        if (exports.Room() <= 0)
            return $"Refused: the files kept for download fill the {publication.MaxBytes / (1024 * 1024 * 1024)} GB they are given. Each one is "
                   + $"removed {publication.Retention.TotalDays:0} days after it was written, which makes room again. Tell the user, and that the "
                   + "administrator of this server can give the files more space. Do not ask again at once.";

        var run = runner.Start(connectionString, composed, fileName);

        await Task.WhenAny(run.Ended, Task.Delay(publication.Grace, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        var export = exports.Find(run.Id)!;
        var link = publication.LinkTo(run.Id);
        return export.State switch
        {
            ExportState.Ready =>
                $"Ready: {link}\n{export.Rows} rows, kept until {export.ExpiresAt!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. "
                + $"Give the user the link as it is, and do not open it: the rows are for the user.\nSheet:\n{sheet(export.Rows)}",
            ExportState.Running =>
                $"In preparation: {link}\nGive the user the link now, as it is: opened before the file is ready, it says so. The export goes "
                + $"on without this call, so do not ask for it again.\nSheet:\n{sheet(null)}",
            ExportState.Empty => "No row matches the request: there is no file, and no link to give.",
            _ => $"Failed: {Explain(export.Failure)} There is no file, and no link to give.",
        };
    }

    private static string Explain(ExportFailure? failure) => failure switch
    {
        ExportFailure.Timeout => $"the query ran longer than {FileExport.Timeout.TotalMinutes:0} minutes. Narrow it with a filter.",
        ExportFailure.Database => "the database could not be reached or refused the query. The log of the server says why.",
        ExportFailure.Space => "the file does not fit in the space left for downloads. Narrow the query with a filter, or ask for fewer columns.",
        ExportFailure.Storage => "the server could not write the file. Its log says why.",
        _ => "the export stopped on an error. The log of the server says which.",
    };

    // The store and the runner of a server that publishes; null when exports are files of this workstation.
    // stdout belongs to the protocol: what an export fails on goes to stderr, like every log.
    private readonly (ExportStore Exports, ExportRunner Runner, ExportServer Server)? _published = Published(settings.Publication, exportServer);

    private static (ExportStore, ExportRunner, ExportServer)? Published(PublicationSettings? publication, ExportServer? server)
    {
        if (publication is null)
            return null;

        ArgumentNullException.ThrowIfNull(server);
        var exports = publication.OpenStore();
        return (exports, new ExportRunner(exports, (id, exception) => Console.Error.WriteLine($"Export {id} failed: {exception}")), server);
    }

    private static ExportSheet Describe(
        DatabaseTarget target, ComposedQuery composed, QueryRequest request, string file, string? folder, long? rows,
        DateTimeOffset exportedAt, string client) => new(
            file, folder, rows, exportedAt, target.Describe(), target.Database, client, request.View,
            [.. composed.Columns.Select(column => new ExportSheetColumn(
                column.Alias, column.Column.Name, column.Column.Label,
                column.Aggregation is { } aggregation ? SqlComposer.Word(aggregation) : null,
                column.Aggregation is not (Aggregation.Count or Aggregation.CountDistinct) && column.Column.Unit.Length > 0 ? column.Column.Unit : null))],
            [.. request.Filters.Select(filter => new ExportSheetFilter(filter.Column, SqlComposer.Word(filter.Operator), filter.Values))],
            request.Top);

    private static string Serialize(ExportSheet sheet) => JsonSerializer.Serialize(sheet, SheetOptions);

    // Never over a file: the same label in the same minute takes -2, -3. The sheet and a file being
    // written count as taken, so that a pair is never split. So does a name given to an export whose query
    // still runs: its file comes with its first row, and exports sent together would choose the same.
    internal static string ReservePath(string folder, string stem)
    {
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? stem : $"{stem}-{n}";
            var csv = Path.Combine(folder, name + ".csv");
            if (!File.Exists(csv) && !File.Exists(csv + ".partial") && !File.Exists(Path.Combine(folder, name + ".json"))
                && Reserved.TryAdd(csv, true))
                return csv;
        }
    }

    private static readonly ConcurrentDictionary<string, bool> Reserved = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions SheetOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Accents and quotes as they are: the sheet is read by a person as much as by a tool.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// What a file holds, returned to the agent, which learns what it wrote without reading a row; and written
/// beside a file of the workstation, so that one can tell what it is without opening it. A published file
/// has no folder to tell, and no number of rows while it is being written.
/// </summary>
internal sealed record ExportSheet(
    string File, string? Folder, long? Rows, DateTimeOffset ExportedAt, string Connection, string Database, string Client,
    string View, IReadOnlyList<ExportSheetColumn> Columns, IReadOnlyList<ExportSheetFilter> Filters, int? Top);

/// <summary>One column of the file: its header, the column of the view, its label, and for a measure its aggregation and unit.</summary>
internal sealed record ExportSheetColumn(string Name, string Column, string Label, string? Aggregation, string? Unit);

/// <summary>One filter of the request, in the words of the request.</summary>
internal sealed record ExportSheetFilter(string Column, string Operator, IReadOnlyList<string> Values);
