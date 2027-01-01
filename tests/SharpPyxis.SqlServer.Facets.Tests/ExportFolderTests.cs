using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>
/// Each export names its folder under the export root of the connection, one level deep; nothing is kept
/// from one export to the next, and listing shows what an earlier conversation left there.
/// </summary>
[Collection(DemoDatabaseCollection.Name)]
public sealed class ExportFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", $"exports-{Guid.NewGuid():N}");

    private string DatabaseRoot => Path.Combine(_root, DemoDatabase.Name);

    [Fact]
    public void Lists_the_folders_under_the_root_of_the_database()
    {
        var tools = Tools();

        Assert.EndsWith($"Export root: {DatabaseRoot}\nNo folder yet.", tools.ListExportFolders(database: DemoDatabase.Name));

        Directory.CreateDirectory(Path.Combine(DatabaseRoot, "Sales 2025"));
        Assert.EndsWith($"Export root: {DatabaseRoot}\nFolders:\nSales 2025", tools.ListExportFolders(database: DemoDatabase.Name));
    }

    [Fact]
    public async Task An_export_goes_to_the_folder_it_names_and_says_it_back_as_written()
    {
        var answer = await ExportAsync(Tools(), "../Sales: 2026");

        Assert.Contains("\nFolder: _Sales_ 2026. Give the same one to the next export of this subject.\n", answer);
        Assert.Single(Directory.GetFiles(Path.Combine(DatabaseRoot, "_Sales_ 2026"), "*.csv"));
        Assert.Single(Directory.GetFiles(_root, "*.csv", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task An_export_that_names_no_folder_goes_to_the_root_whatever_the_one_before_named()
    {
        var tools = Tools();
        await ExportAsync(tools, "Sales");

        var answer = await ExportAsync(tools, null);

        Assert.Contains("No folder was given, so the file went to the export root", answer);
        Assert.Single(Directory.GetFiles(DatabaseRoot, "*.csv"));
        Assert.Single(Directory.GetFiles(Path.Combine(DatabaseRoot, "Sales"), "*.csv"));
    }

    [Fact]
    public async Task A_folder_without_a_usable_name_is_refused_and_nothing_is_written()
    {
        var answer = await ExportAsync(Tools(), "..");

        Assert.EndsWith("Refused: The folder '..' leaves no usable name: give a few words, without a path.", answer);
        Assert.False(Directory.Exists(_root));
    }

    private static Task<string> ExportAsync(FacetsTools tools, string? folder) =>
        tools.QueryToFileAsync(
            "v_customers", "Customers", [new() { Column = "name" }], null, null, null, null, folder, null, DemoDatabase.Name,
            "tests", null, TestContext.Current.CancellationToken);

    // A connection naming the server only, with a declared root: each database has its folder under it.
    private FacetsTools Tools()
    {
        var entry = new ConnectionEntry { Id = 0, Server = DemoDatabase.Server, TrustServerCertificate = true, ExportRoot = _root };
        var settings = new FacetsSettings(FacetsSettings.DefaultMaxRows, UnusedConfigPath, entry);
        return new FacetsTools(settings, new ConnectionStore(UnusedConfigPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static readonly string UnusedConfigPath =
        Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", "connections.dat");
}
