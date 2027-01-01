using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Protocol;
using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>
/// A server with a public address gives a link instead of a path, before the file is ready when the query
/// is slow, and the export goes on when the call is given up. A lock on the table makes a query as slow
/// as a test needs.
/// </summary>
[Collection(DemoDatabaseCollection.Name)]
public sealed partial class PublishedExportTests(DemoDatabase database) : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", $"published-{Guid.NewGuid():N}");
    private readonly int _port = FreePort();
    private readonly List<ExportServer> _servers = [];

    [Fact]
    public async Task A_quick_export_is_ready_with_its_rows_and_tells_no_path()
    {
        var answer = await ExportAsync(Tools(), "v_customers", "name", "email");

        Assert.Matches(@"Ready: https://gateway\.example/files/facets/[0-9a-f]{32}\n5 rows, kept until \d{4}-\d{2}-\d{2} \d{2}:\d{2}\.", answer);
        Assert.DoesNotContain(_root, answer);
        Assert.DoesNotContain("\"folder\"", answer);
        Assert.DoesNotContain("@verdon.example", answer);

        var export = Find(answer);
        Assert.Equal(ExportState.Ready, export.State);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{2}-\d{2}_Customers\.csv$", export.FileName);
        Assert.Contains("contact@verdon.example", await File.ReadAllTextAsync(export.FilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_slow_export_gives_its_link_first_and_ends_later()
    {
        using var blocked = Block();
        var answer = await ExportAsync(Tools(TimeSpan.FromMilliseconds(200)), "v_customers", "name");

        Assert.Contains("In preparation: https://gateway.example/files/facets/", answer);
        Assert.DoesNotContain("\"rows\"", answer);
        Assert.Equal(ExportState.Running, Find(answer).State);

        blocked.Dispose();
        Assert.Equal(ExportState.Ready, (await EndedAsync(Id(answer))).State);
    }

    [Fact]
    public async Task An_export_goes_on_when_its_call_is_cancelled()
    {
        using var blocked = Block();
        using var call = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var asked = ExportAsync(Tools(TimeSpan.FromMinutes(1)), "v_customers", call.Token, "name");
        while (!Directory.Exists(_root) || Directory.GetDirectories(_root).Length == 0)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        await call.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        var id = Path.GetFileName(Assert.Single(Directory.GetDirectories(_root)));
        Assert.Equal(ExportState.Running, Store().Find(id)!.State);

        blocked.Dispose();
        var export = await EndedAsync(id);
        Assert.Equal(ExportState.Ready, export.State);
        Assert.Equal(5, export.Rows);
    }

    [Fact]
    public async Task An_export_without_rows_or_in_error_gives_no_link()
    {
        var none = await Tools().QueryToFileAsync(
            "v_customers", "Nobody", [new() { Column = "name" }], null,
            [new() { Column = "city", Operator = "equals", Values = ["Nowhere"] }], null, null, null, null, null, "tests", null, TestContext.Current.CancellationToken);
        Assert.EndsWith("No row matches the request: there is no file, and no link to give.", none);

        var catalog = await CatalogAsync();
        var broken = SqlComposer.ComposeForFile(catalog, new QueryRequest { View = "v_customers", Dimensions = [new("name")] }) with
        {
            Sql = "select 1 / 0 as [name];",
        };
        var errors = new List<Exception>();
        var run = new ExportRunner(Store(), (_, exception) => errors.Add(exception)).Start(database.ConnectionString, broken, "Broken.csv");
        await run.Ended;

        Assert.Equal(ExportFailure.Database, Store().Find(run.Id)!.Failure);
        Assert.IsType<SqlException>(Assert.Single(errors));
    }

    [Fact]
    public async Task More_exports_than_slots_wait_for_one_and_all_end()
    {
        var query = SqlComposer.ComposeForFile(await CatalogAsync(), new QueryRequest { View = "v_customers", Dimensions = [new("name")] });
        var runner = new ExportRunner(Store());
        using var blocked = Block();

        var runs = Enumerable.Range(0, ExportRunner.MaxRunning + 2)
            .Select(_ => runner.Start(database.ConnectionString, query, "Customers.csv")).ToList();
        await WaitUntilAsync(() => Waiting() == ExportRunner.MaxRunning);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.Equal(ExportRunner.MaxRunning, Waiting());
        Assert.All(runs, run => Assert.Equal(ExportState.Running, Store().Find(run.Id)!.State));

        blocked.Dispose();
        await Task.WhenAll(runs.Select(run => run.Ended)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.All(runs, run => Assert.Equal(ExportState.Ready, Store().Find(run.Id)!.State));
    }

    [Fact]
    public async Task A_full_store_refuses_an_export_until_a_file_is_past_its_date()
    {
        var past = Written(retention: TimeSpan.FromMilliseconds(1));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var full = Tools(maxBytes: 10);

        // Past its date, and not swept yet: it makes room.
        Assert.Contains("Ready: ", await ExportAsync(full, "v_customers", "name"));
        Assert.Equal(ExportState.Expired, Store().Find(past)!.State);

        var refused = await ExportAsync(full, "v_customers", "name");
        Assert.Contains("Refused: the files kept for download fill the", refused);
        Assert.DoesNotContain("https://", refused);
        Assert.Equal(2, Directory.GetDirectories(_root).Length);
    }

    [Fact]
    public async Task An_export_that_outgrows_the_room_left_is_given_up_and_leaves_nothing()
    {
        // As many rows as one check needs, from no table.
        var query = SqlComposer.ComposeForFile(await CatalogAsync(), new QueryRequest { View = "v_customers", Dimensions = [new("name")] }) with
        {
            Sql = $"select top ({FileExport.ProgressStep * 2}) N'0123456789' as [name] from sys.all_columns as a cross join sys.all_columns as b;",
        };

        var store = new ExportStore(_root, ExportStore.DefaultRetention, maxBytes: 1000);
        var run = new ExportRunner(store).Start(database.ConnectionString, query, "Large.csv");
        await run.Ended;

        var export = store.Find(run.Id)!;
        Assert.Equal(ExportFailure.Space, export.Failure);
        Assert.Equal(1000, store.Room());
    }

    [Fact]
    public async Task An_export_nobody_could_download_is_refused_before_its_query_and_query_still_answers()
    {
        using var program = new TcpListener(IPAddress.Loopback, _port);
        program.Start();
        var tools = Tools();

        var refused = await ExportAsync(tools, "v_customers", "name");

        Assert.Contains("Refused: the address this server gives its files from is held by something else", refused);
        Assert.DoesNotContain("https://", refused);
        Assert.False(Directory.Exists(_root));
        Assert.Contains("v_customers", await tools.ListViews(cancellationToken: TestContext.Current.CancellationToken));
    }

    private string Written(TimeSpan retention)
    {
        using var export = new ExportStore(_root, retention).Begin("Old.csv");
        File.WriteAllText(export.FilePath, new string('x', 100));
        export.Complete(1);
        return export.Id;
    }

    [Fact]
    public async Task A_server_that_publishes_offers_no_folder_and_speaks_of_a_link()
    {
        var published = Tools().CreateTools().Select(tool => tool.ProtocolTool).ToList();
        var local = Tools(publishes: false).CreateTools().Select(tool => tool.ProtocolTool).ToList();

        Assert.DoesNotContain(published, tool => tool.Name == "list_export_folders");
        Assert.Contains(local, tool => tool.Name == "list_export_folders");
        Assert.Equal(local.Count - 1, published.Count);
        Assert.Contains("folder", Parameters(local));
        Assert.DoesNotContain("folder", Parameters(published));
        Assert.Contains("connection", Parameters(published));

        var description = published.Single(tool => tool.Name == "query_to_file").Description!;
        Assert.Contains("downloads from a link", description);
        Assert.DoesNotContain("this machine", description);
        Assert.Contains("on this machine", local.Single(tool => tool.Name == "query_to_file").Description!);

        var info = await InfoAsync(Tools());
        Assert.Contains("given as links under https://gateway.example/files/facets", info);
        Assert.DoesNotContain(@":\", info);
        Assert.DoesNotContain("configure", info);
        Assert.DoesNotContain("127.0.0.1", info);

        var files = await InfoAsync(Tools(publishes: false));
        Assert.Contains("configure", files);
        Assert.Contains("Exports: files on this machine, under the export root of each connection", files);
        Assert.Contains("FACETS_LISTEN_URL and FACETS_PUBLIC_URL", files);
    }

    [Fact]
    public async Task Links_of_this_machine_are_told_with_who_answers_for_them()
    {
        var first = Tools(isLocal: true);
        var info = await InfoAsync(first);
        Assert.Contains($"given as links under http://127.0.0.1:{_port}/, which open on this machine only", info);
        Assert.Contains($"This instance answers on 127.0.0.1:{_port}", info);
        Assert.Contains("configure", info);

        Assert.Contains($"Another instance of this server answers on 127.0.0.1:{_port}", await InfoAsync(Tools(isLocal: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Links_nobody_answers_for_are_told_and_a_gateway_learns_no_address(bool isLocal)
    {
        using var program = new TcpListener(IPAddress.Loopback, _port);
        program.Start();

        var info = await InfoAsync(Tools(isLocal: isLocal));

        Assert.Contains("None can be given for now", info);
        Assert.Equal(isLocal, info.Contains($"Get-NetTCPConnection -LocalPort {_port}"));
        Assert.Equal(isLocal, info.Contains("127.0.0.1"));
    }

    private static List<string> Parameters(List<Tool> tools) =>
        [.. tools.Single(tool => tool.Name == "query_to_file").InputSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)];

    private static Task<string> InfoAsync(FacetsTools tools) => tools.ServerInfo(TestContext.Current.CancellationToken);

    private static Task<string> ExportAsync(FacetsTools tools, string view, params string[] columns) =>
        ExportAsync(tools, view, TestContext.Current.CancellationToken, columns);

    private static Task<string> ExportAsync(FacetsTools tools, string view, CancellationToken cancellationToken, params string[] columns) =>
        tools.QueryToFileAsync(
            view, "Customers", [.. columns.Select(column => new QueryDimension { Column = column })], null, null, null, null, null, null, null,
            "tests", null, cancellationToken);

    private FacetsTools Tools(TimeSpan? grace = null, bool publishes = true, bool isLocal = false, long maxBytes = ExportStore.DefaultMaxBytes)
    {
        var entry = new ConnectionEntry { Id = 0, Server = DemoDatabase.Server, Database = DemoDatabase.Name, TrustServerCertificate = true };
        var publication = new PublicationSettings(new Uri($"http://127.0.0.1:{_port}"), new Uri(isLocal ? $"http://127.0.0.1:{_port}" : "https://gateway.example/files/facets"), _root) { Grace = grace ?? TimeSpan.FromSeconds(20), MaxBytes = maxBytes };
        var settings = new FacetsSettings(FacetsSettings.DefaultMaxRows, UnusedConfigPath, entry) { Publication = publishes ? publication : null };
        if (!publishes)
            return new FacetsTools(settings, new ConnectionStore(UnusedConfigPath));

        // Not started: the first export opens the address, as it does after another instance stopped.
        var server = new ExportServer(publication);
        _servers.Add(server);
        return new FacetsTools(settings, new ConnectionStore(UnusedConfigPath), server);
    }

    private ExportStore Store() => new(_root, ExportStore.DefaultRetention);

    private static string Id(string answer) => Identifier().Match(answer).Value;

    private StoredExport Find(string answer) => Store().Find(Id(answer))!;

    private async Task<StoredExport> EndedAsync(string id)
    {
        await WaitUntilAsync(() => Store().Find(id)!.State != ExportState.Running);
        return Store().Find(id)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "Waited 10 seconds.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private async Task<Catalog> CatalogAsync()
    {
        using var connection = database.Open();
        return await CatalogReader.ReadAsync(connection, TestContext.Current.CancellationToken);
    }

    // Holds the customers until disposed. Out of the pool, which would keep the connection open, and the
    // transaction with it, until someone takes it again.
    private SqlConnection Block()
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString);
        connection.Open();
        using var command = new SqlCommand("begin transaction; select count(*) from shop.customers with (tablockx, holdlock);", connection);
        command.ExecuteScalar();
        return connection;
    }

    private int Waiting()
    {
        using var connection = database.Open();
        using var command = new SqlCommand(
            "select count(*) from sys.dm_exec_requests where database_id = db_id() and blocking_session_id <> 0;", connection);
        return (int)command.ExecuteScalar();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
            await server.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [GeneratedRegex("[0-9a-f]{32}")]
    private static partial Regex Identifier();

    private static readonly string UnusedConfigPath =
        Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", "connections.dat");
}
