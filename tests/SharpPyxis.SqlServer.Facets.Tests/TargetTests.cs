using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;
using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>The server limited to one connection by <c>--connection</c>.</summary>
[Collection(DemoDatabaseCollection.Name)]
[SupportedOSPlatform("windows")]
public sealed class TargetTests : IDisposable
{
    private static readonly ConnectionEntry Demo = new()
    {
        Id = 3, Server = DemoDatabase.Server, Database = DemoDatabase.Name, Label = "Demo", TrustServerCertificate = true,
    };

    private readonly string _folder = Directory.CreateTempSubdirectory("Facets.Tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ConnectionStore Store(params (string? Label, string? Database)[] connections)
    {
        var store = new ConnectionStore(Path.Combine(_folder, "connections.dat"));
        foreach (var (label, name) in connections)
            store.Add(new ConnectionEntry { Id = 0, Server = "db.example", Label = label, Database = name });

        return store;
    }

    private static string Refusal(ConnectionStore store, string target) =>
        Assert.Throws<InvalidOperationException>(() => ConnectionChoice.FindTarget(store, target)).Message;

    [Theory]
    [InlineData("North")]
    [InlineData("north")]
    [InlineData("2")]
    public void A_connection_is_found_by_its_label_or_its_identifier(string target)
    {
        var store = Store(("South", "sales_south"), ("North", "sales_north"));

        Assert.Equal("sales_north", ConnectionChoice.FindTarget(store, target).Database);
    }

    [Fact]
    public void An_unknown_connection_is_refused_with_those_that_exist()
    {
        var store = Store(("South", "sales_south"), (null, "sales_north"));

        Assert.Contains("1 = South (db.example / sales_south", Refusal(store, "Nort"));
        Assert.Contains("No connection '3'", Refusal(store, "3"));
        Assert.Contains("Those declared: none.", Refusal(new ConnectionStore(Path.Combine(_folder, "none.dat")), "North"));
    }

    // Labels were free before this option: an existing file may hold the same one twice.
    [Fact]
    public void A_label_shared_by_two_connections_is_refused_with_their_identifiers()
    {
        var refusal = Refusal(Store(("North", "sales"), ("north", "stock")), "North");

        Assert.Contains("1 = North (db.example / sales", refusal);
        Assert.Contains("2 = north (db.example / stock", refusal);
    }

    [Fact]
    public void A_connection_that_names_no_database_is_refused()
    {
        var store = Store(("North", null));

        var refusal = Refusal(store, "North");

        Assert.Contains("names a server only", refusal);
        Assert.Contains($"configure add --config \"{store.FilePath}\"", refusal);
    }

    [Fact]
    public void A_new_label_is_neither_taken_nor_made_of_digits()
    {
        var store = Store(("North", "sales_north"));

        Assert.Contains("Connection 1 already has this label", ConnectionChoice.LabelProblem(store, "NORTH"));
        Assert.Contains("digits only", ConnectionChoice.LabelProblem(store, "2"));
        Assert.Null(ConnectionChoice.LabelProblem(store, "North 2"));
    }

    [Fact]
    public void The_limited_server_offers_no_choice_of_connection()
    {
        var names = Limited().CreateTools().Select(tool => tool.ProtocolTool.Name).ToList();

        Assert.DoesNotContain("list_connections", names);
        Assert.Contains("server_info", names);
        Assert.Equal(new FacetsTools(Settings(), Store()).CreateTools().Count() - 1, names.Count);
    }

    // Hidden rather than ignored: ArgumentCheck refuses a parameter the schema does not have, so an agent
    // that names another database is told, instead of reading this one.
    [Fact]
    public void The_limited_server_takes_no_target_and_the_open_one_takes_it_everywhere()
    {
        Assert.All(Limited().CreateTools(), tool => Assert.Empty(TargetParameters(tool)));
        Assert.All(new FacetsTools(Settings(), Store()).CreateTools().Where(tool => tool.ProtocolTool.Name != "server_info"),
            tool => Assert.Equal(["connection", "database"], TargetParameters(tool)));

        static IEnumerable<string> TargetParameters(McpServerTool tool) =>
            tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties)
                ? properties.EnumerateObject().Select(property => property.Name).Where(name => name is "connection" or "database")
                : [];
    }

    // The connection of the environment stands for the others: none of them may show.
    [Fact]
    public void The_descriptions_name_the_target_only()
    {
        var tools = Limited(other: Demo with { Id = 7, Label = "another client" }).CreateTools();

        Assert.All(tools, tool =>
        {
            Assert.Contains($"Target: {Demo.Describe()}. What a view or a column means is in the dictionary", tool.ProtocolTool.Description);
            Assert.DoesNotContain("another client", tool.ProtocolTool.Description);
            Assert.DoesNotContain("list_connections", tool.ProtocolTool.Description);
        });
    }

    // A process shared by several conversations would give a note said once to the first one only.
    [Fact]
    public async Task Every_result_is_headed_the_same_way()
    {
        var tools = Limited();

        var first = await tools.ListViews(cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith($"[{Demo.Describe()}]\nview\t", first);
        Assert.Equal(first, await tools.ListViews(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Server_info_says_nothing_of_the_machine(bool publishes)
    {
        // Links of this machine: what an open server would tell of them is the most there is to hide.
        var address = new Uri($"http://127.0.0.1:{FreePort()}");
        var settings = Settings() with { Publication = publishes ? new PublicationSettings(address, address, Path.Combine(_folder, "published")) : null };
        settings = settings.LimitedTo(Demo);
        await using var server = settings.Publication is { } publication ? new ExportServer(publication) : null;

        var info = await new FacetsTools(settings, Store(), server).TargetInfo(TestContext.Current.CancellationToken);

        Assert.Contains($"Target: {Demo.Describe()}\n", info);
        Assert.Contains("Rights: This login is an administrator", info);
        Assert.Contains(publishes ? $"Exports: given as links under {address}" : "Exports: files on the machine this server runs on", info);
        Assert.DoesNotContain("configure", info);
        Assert.DoesNotContain("FACETS_", info);
        Assert.DoesNotContain("nstance", info.Replace(Demo.Describe(), string.Empty));
        Assert.DoesNotContain(@":\", info);
    }

    [Fact]
    public async Task Server_info_says_when_the_rights_could_not_be_checked()
    {
        var unreachable = new FacetsTools(Settings().LimitedTo(Demo with { Database = "no_such_database" }), Store());

        Assert.Contains("Rights: not checked, the connection or the query failed.",
            await unreachable.TargetInfo(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Each_target_has_its_folder_of_published_files_whatever_its_label_and_its_password()
    {
        var open = new PublicationSettings(new Uri("http://127.0.0.1:5190"), new Uri("https://gateway.example/files"), @"C:\published\5190");
        var target = Demo with { Login = "facets_mcp_demo", Password = "one" };

        var folder = open.For(target).Root;

        Assert.Matches(@"^C:\\published\\5190-[0-9a-f]{16}$", folder);
        Assert.Equal(folder, open.For(target with { Id = 9, Label = "Other words", Password = "two", Database = target.Database!.ToUpperInvariant() }).Root);
        Assert.NotEqual(folder, open.For(target with { Database = "other" }).Root);
        Assert.NotEqual(folder, open.For(target with { Server = "other" }).Root);
        Assert.NotEqual(folder, open.For(target with { Login = "other" }).Root);
        Assert.Equal(open.Root, (Settings() with { Publication = open }).Publication!.Root);
    }

    // The same two addresses by mistake: whoever the gateway lets reach one database must not get, through
    // its server, a file of the other.
    [Fact]
    public async Task Two_targets_given_the_same_address_never_give_the_files_of_each_other()
    {
        var address = new Uri($"http://127.0.0.1:{FreePort()}");
        var open = new PublicationSettings(address, address, Path.Combine(_folder, "published"));
        var (north, south) = (open.For(Demo with { Database = "north" }), open.For(Demo with { Database = "south" }));

        string link;
        using (var export = north.OpenStore().Begin("North.csv"))
        {
            await File.WriteAllTextAsync(export.FilePath, "amount\r\n1\r\n", TestContext.Current.CancellationToken);
            export.Complete(1);
            link = north.LinkTo(export.Id);
        }

        using var browser = new HttpClient();
        await using var southServer = new ExportServer(south);
        await using (var northServer = new ExportServer(north))
        {
            Assert.True(await northServer.IsAnsweredAsync(TestContext.Current.CancellationToken));
            Assert.False(await southServer.IsAnsweredAsync(TestContext.Current.CancellationToken));
            Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        }

        // The port goes to the other target once the first stops, its files do not.
        Assert.True(await southServer.IsAnsweredAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync());

        async Task<HttpStatusCode> StatusAsync()
        {
            using var response = await browser.GetAsync(link, TestContext.Current.CancellationToken);
            return response.StatusCode;
        }
    }

    private FacetsTools Limited(ConnectionEntry? other = null) => new(Settings(other).LimitedTo(Demo), Store());

    private FacetsSettings Settings(ConnectionEntry? other = null) =>
        new(FacetsSettings.DefaultMaxRows, Path.Combine(_folder, "connections.dat"), other);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
