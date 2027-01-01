using System.Runtime.Versioning;
using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>The target each call names, when the server is not limited to one.</summary>
[Collection(DemoDatabaseCollection.Name)]
[SupportedOSPlatform("windows")]
public sealed class CallTargetTests : IDisposable
{
    private static readonly ConnectionEntry ServerOnly = new() { Id = 0, Server = DemoDatabase.Server, TrustServerCertificate = true };

    private readonly string _folder = Directory.CreateTempSubdirectory("Facets.Tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // 1 = Demo, on its database; 2 = Server, on no database; 3, without a label, on master.
    private FacetsTools SeveralConnections(out ConnectionStore store)
    {
        store = new ConnectionStore(Path.Combine(_folder, "connections.dat"));
        store.Add(ServerOnly with { Label = "Demo", Database = DemoDatabase.Name });
        store.Add(ServerOnly with { Label = "Server" });
        store.Add(ServerOnly with { Database = "master" });

        return new FacetsTools(new FacetsSettings(FacetsSettings.DefaultMaxRows, store.FilePath, null), store);
    }

    private FacetsTools Single(string? name = null)
    {
        var path = Path.Combine(_folder, "connections.dat");
        return new FacetsTools(new FacetsSettings(FacetsSettings.DefaultMaxRows, path, ServerOnly with { Database = name }), new ConnectionStore(path));
    }

    private static Task<string> ListViews(FacetsTools tools, string? connection = null, string? name = null) =>
        tools.ListViews(connection, name, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_call_that_names_none_of_several_connections_is_refused_with_the_list()
    {
        var result = await ListViews(SeveralConnections(out _));

        Assert.StartsWith("Several connections are declared, and the call names none: 1 = Demo (", result);
        Assert.Contains("2 = Server (", result);
        Assert.DoesNotContain("v_sales", result);
    }

    [Theory]
    [InlineData("Demo", null)]
    [InlineData("demo", "facetstests")]
    [InlineData("1", null)]
    [InlineData("Server", "facetstests")]
    public async Task A_connection_is_named_by_its_label_or_its_number(string connection, string? name)
    {
        var result = await ListViews(SeveralConnections(out _), connection, name);

        Assert.Contains(DemoDatabase.Name, result.Split('\n')[0]);
        Assert.Contains("v_sales", result);
    }

    // Two conversations may share the process: a call must not move the target of the next one.
    [Fact]
    public async Task A_call_leaves_nothing_to_the_next_one()
    {
        var tools = SeveralConnections(out _);

        await ListViews(tools, "Demo");
        var unnamed = await ListViews(tools);
        var described = tools.ListConnections("3");

        Assert.StartsWith("Several connections", unnamed);
        Assert.Contains("/ master", described);
        Assert.Equal(unnamed, await ListViews(tools));
    }

    // LocalDB makes its owner sysadmin: the answer for a restricted login is checked on its text alone.
    [Fact]
    public void List_connections_always_says_what_is_known_of_the_rights()
    {
        var tools = SeveralConnections(out var store);
        store.Add(ServerOnly with { Label = "Gone", Database = "no_such_database" });

        Assert.Contains("\nRights: This login is an administrator (sysadmin)", tools.ListConnections("Demo"));
        Assert.Contains("\nRights: not checked, the connection or the query failed.", tools.ListConnections("Gone"));
        Assert.StartsWith("nothing shows that the login is an administrator", LoginCheck.Describe(new LoginRights(Checked: true, Reason: null)));
    }

    // master holds no dictionary: its calls fail, and say so under its own name.
    [Fact]
    public async Task Calls_sent_together_each_reach_their_own_target()
    {
        var tools = SeveralConnections(out _);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(index => Task.Run(() => index % 2 == 0
            ? ListViews(tools, "Demo")
            : tools.RefreshCatalogAsync("tests", "3", null, TestContext.Current.CancellationToken))));

        Assert.All(results.Where((_, index) => index % 2 == 0), result =>
        {
            Assert.StartsWith("[Demo (", result);
            Assert.Contains("v_sales", result);
        });
        Assert.All(results.Where((_, index) => index % 2 == 1), result =>
        {
            Assert.Contains("/ master", result.Split('\n')[0]);
            Assert.DoesNotContain("quarantined", result);
        });
    }

    [Fact]
    public async Task Every_tool_refuses_a_call_without_a_target()
    {
        var tools = SeveralConnections(out _);
        var token = TestContext.Current.CancellationToken;

        string[] refused =
        [
            await tools.ReadDomainNote(cancellationToken: token), await tools.DescribeView("v_sales", cancellationToken: token),
            await tools.Query("v_sales", cancellationToken: token), tools.ListExportFolders(),
            await tools.RefreshCatalogAsync("tests", null, null, token),
            await tools.QueryToFileAsync("v_sales", "Sales", null, null, null, null, null, null, null, null, "tests", null, token),
            // No protocol here: an unknown nature is the one path of a writing tool that reads no author.
            await tools.AnnotateColumn(null!, "v_sales", "status", nature: "no_such_nature", cancellationToken: token),
        ];

        Assert.All(refused, result => Assert.StartsWith("Several connections", result));
    }

    // A single connection that names its database leaves nothing to choose, and no other to reach.
    [Fact]
    public async Task A_connection_that_names_a_database_stays_on_it()
    {
        var tools = Single(DemoDatabase.Name);

        Assert.Contains("v_sales", await ListViews(tools));
        Assert.Contains($"works on the database {DemoDatabase.Name}, and only on it", await ListViews(tools, name: "master"));
    }

    [Fact]
    public async Task A_server_level_connection_needs_a_database_it_can_open()
    {
        var tools = Single();

        var missing = await ListViews(tools);
        var unknown = await ListViews(tools, name: "no_such_database");

        Assert.Contains("names a server only", missing);
        Assert.Contains(DemoDatabase.Name, missing.Split('\n'));
        Assert.StartsWith("No database named no_such_database can be opened by this login.", unknown);
        Assert.Contains(DemoDatabase.Name, unknown.Split('\n'));
    }

    [Fact]
    public void The_databases_offered_are_not_those_of_the_system()
    {
        var offered = Single().ListConnections("0").Split('\n').Skip(1).ToList();

        Assert.Contains(DemoDatabase.Name, offered);
        Assert.DoesNotContain(offered, name => name is "master" or "model" or "msdb" or "tempdb");
    }

    [Fact]
    public void Without_arguments_the_connections_are_listed()
    {
        var result = SeveralConnections(out _).ListConnections();

        Assert.Equal(4, result.Split('\n').Length);
        Assert.Contains("2\tServer (", result);
    }

    // The file is read on each call: the server does not have to be restarted.
    [Fact]
    public async Task A_connection_added_while_the_server_runs_is_usable_at_once()
    {
        var tools = SeveralConnections(out var store);

        store.Add(ServerOnly with { Label = "Added", Database = DemoDatabase.Name });

        Assert.StartsWith("[Added (", await ListViews(tools, "added"));
    }

    [Fact]
    public async Task Refreshing_the_catalog_says_who_opens_a_new_column()
    {
        var report = await Single().RefreshCatalogAsync("tests", null, DemoDatabase.Name, TestContext.Current.CancellationToken);

        Assert.Contains("0 added, 0 quarantined", report);
        Assert.Contains("query refuses it until the designer opens it, under their own login", report);
    }

    [Fact]
    public async Task An_order_that_names_neither_a_dimension_nor_a_measure_is_refused()
    {
        var answer = await Single().Query("v_sales", dimensions: [new() { Column = "status" }], orderBy: [new() { By = "measures" }],
            database: DemoDatabase.Name, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("Refused: 'measures' is not a known order target", answer);
    }
}
