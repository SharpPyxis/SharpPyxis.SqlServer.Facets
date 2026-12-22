using System.Diagnostics;
using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>
/// A client sends parallel tool calls in one batch, and the SDK runs each on a task of its own: a call
/// may reach the tools before the use_connection sent with it.
/// </summary>
[Collection(DemoDatabaseCollection.Name)]
public sealed class SelectionTests
{
    [Fact]
    public async Task A_call_made_before_the_choice_waits_for_it()
    {
        var tools = ServerOnly();

        var views = tools.ListViews(TestContext.Current.CancellationToken);
        Assert.False(views.IsCompleted);

        tools.UseConnection(0, DemoDatabase.Name);

        Assert.Contains("v_sales", await views);
    }

    [Fact]
    public async Task A_call_with_no_choice_coming_is_answered_at_once()
    {
        var tools = ServerOnly();
        var clock = Stopwatch.StartNew();

        var answer = await tools.ListViews(TestContext.Current.CancellationToken);

        Assert.Equal(FacetsTools.NoConnection, answer);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"Answered after {clock.Elapsed}.");
    }

    [Fact]
    public async Task A_choice_refused_releases_the_call_waiting_for_it()
    {
        var tools = ServerOnly();

        var views = tools.ListViews(TestContext.Current.CancellationToken);
        Assert.StartsWith("No database named no_such_database",
            tools.UseConnection(0, "no_such_database"));

        Assert.Equal(FacetsTools.NoConnection, await views.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_databases_offered_are_not_those_of_the_system()
    {
        var offered = ServerOnly().UseConnection(0).Split('\n').Skip(1).ToList();

        Assert.Contains(DemoDatabase.Name, offered);
        Assert.DoesNotContain(offered, name => name is "master" or "model" or "msdb" or "tempdb");
    }

    [Fact]
    public async Task Refreshing_the_catalog_says_who_opens_a_new_column()
    {
        var tools = ServerOnly();
        tools.UseConnection(0, DemoDatabase.Name);

        var report = await tools.RefreshCatalogAsync("tests", TestContext.Current.CancellationToken);

        Assert.Contains("0 added, 0 quarantined", report);
        Assert.Contains("query refuses it until the designer opens it, under their own login", report);
    }

    [Fact]
    public async Task An_order_that_names_neither_a_dimension_nor_a_measure_is_refused()
    {
        var tools = ServerOnly();
        tools.UseConnection(0, DemoDatabase.Name);

        var answer = await tools.Query("v_sales", dimensions: [new() { Column = "status" }], orderBy: [new() { By = "measures" }],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("Refused: 'measures' is not a known order target", answer);
    }

    // A connection naming the server only: nothing is chosen until use_connection names a database,
    // and choosing one reads the server first.
    private static FacetsTools ServerOnly()
    {
        var entry = new ConnectionEntry { Id = 0, Server = DemoDatabase.Server, TrustServerCertificate = true };
        var settings = new FacetsSettings(FacetsSettings.DefaultMaxRows, UnusedConfigPath, entry);
        return new FacetsTools(settings, new ConnectionStore(UnusedConfigPath));
    }

    private static readonly string UnusedConfigPath =
        Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", "connections.dat");
}
