using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using SharpPyxis.SqlServer.Facets.Mcp;

namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>
/// A link gives the file once it is ready, and a sentence until then or when it never will be. Nothing
/// else answers: no other method, no other name, no list.
/// </summary>
public sealed class ExportServerTests : IAsyncLifetime
{
    private const string FileName = "2026-12-22_11-30_Été & ventes.csv";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", $"served-{Guid.NewGuid():N}");
    private readonly PublicationSettings _publication;
    private readonly ExportServer _server;
    private readonly HttpClient _browser;

    public ExportServerTests()
    {
        _publication = new PublicationSettings(new Uri($"http://127.0.0.1:{FreePort()}"), new Uri("https://gateway.example/files/facets"), _root);
        _server = new ExportServer(_publication);
        _browser = new HttpClient { BaseAddress = _publication.ListenUrl };
    }

    public async ValueTask InitializeAsync() => await _server.StartAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_ready_file_is_downloaded_under_its_name_and_kept_by_no_cache()
    {
        var export = Ready("month;amount\r\n2026-01;12.5\r\n");

        using var response = await GetAsync(export);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(FileName, response.Content.Headers.ContentDisposition.FileNameStar);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.False(response.Headers.Contains("Server"));
        Assert.Equal("month;amount\r\n2026-01;12.5\r\n", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // The link is not used up: it is passed on to a colleague.
        using var again = await GetAsync(export);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Head_tells_the_size_without_the_file_and_a_part_can_be_asked()
    {
        var export = Ready("0123456789");

        using var head = await SendAsync(new HttpRequestMessage(HttpMethod.Head, "/" + export));
        Assert.Equal(10, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        var part = new HttpRequestMessage(HttpMethod.Get, "/" + export) { Headers = { Range = new RangeHeaderValue(4, null) } };
        using var rest = await SendAsync(part);
        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        Assert.Equal("456789", await rest.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_link_opened_early_says_so_then_gives_the_file()
    {
        using var export = Store().Begin(FileName);

        using var early = await GetAsync(export.Id, "fr-FR,fr;q=0.9,en;q=0.8");
        Assert.Equal(HttpStatusCode.Accepted, early.StatusCode);
        Assert.Equal("5", Assert.Single(early.Headers.GetValues("Refresh")));
        var page = await TextAsync(early);
        Assert.Contains("Le fichier est en préparation", page);
        Assert.Contains(FileName, page);

        await File.WriteAllTextAsync(export.FilePath, "x", TestContext.Current.CancellationToken);
        export.Complete(1);
        using var ready = await GetAsync(export.Id);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    [Fact]
    public async Task A_link_without_a_file_says_why()
    {
        using var empty = Store().Begin(FileName);
        empty.Complete(0);
        using var slow = Store().Begin(FileName);
        slow.Fail(ExportFailure.Timeout);
        using var failed = Store().Begin(FileName);
        failed.Fail(ExportFailure.Database);
        var interrupted = Store().Begin(FileName);
        interrupted.Dispose();
        var expired = Ready("x");
        File.Delete(Store().Find(expired)!.FilePath);

        await SaysAsync(empty.Id, HttpStatusCode.NotFound, "Aucun résultat", "No result");
        using var large = Store().Begin(FileName);
        large.Fail(ExportFailure.Space);
        await SaysAsync(large.Id, HttpStatusCode.NotFound, "ne tient pas dans l'espace", "does not fit in the space");
        await SaysAsync(slow.Id, HttpStatusCode.NotFound, "a pris trop de temps", "It took too long");
        await SaysAsync(failed.Id, HttpStatusCode.NotFound, "Une erreur s'est produite", "An error occurred");
        await SaysAsync(interrupted.Id, HttpStatusCode.NotFound, "a été interrompue", "was interrupted");
        await SaysAsync(expired, HttpStatusCode.Gone, "n'est plus disponible", "no longer available");
        await SaysAsync("0123456789abcdef0123456789abcdef", HttpStatusCode.NotFound, "Lien inconnu", "Unknown link");
        await SaysAsync(string.Empty, HttpStatusCode.NotFound, "Lien inconnu", "Unknown link");
    }

    [Fact]
    public async Task A_name_the_agent_chose_is_text_in_the_page()
    {
        using var export = Store().Begin("<script>alert(1)</script>.csv");

        using var response = await GetAsync(export.Id);

        Assert.DoesNotContain("<script>", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.StartsWith("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task Another_method_or_another_name_is_refused()
    {
        var export = Ready("x");

        using var post = await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/" + export));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);

        using var elsewhere = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/" + export) { Headers = { Host = "attacker.example" } });
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);

        using var relayed = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/" + export) { Headers = { Host = "gateway.example" } });
        Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);
    }

    [Fact]
    public async Task An_address_already_taken_stops_the_second_server_and_says_so()
    {
        await using var second = new ExportServer(_publication);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => second.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains($"cannot listen on {_publication.ListenUrl.Authority}", refusal.Message);
        Assert.Contains("FACETS_LISTEN_URL", refusal.Message);
    }

    [Theory]
    [InlineData(null, "https://gateway.example/files", "go together")]
    [InlineData("http://127.0.0.1:5190", null, "go together")]
    [InlineData("http://0.0.0.0:5190", "https://gateway.example/files", "this machine only")]
    [InlineData("http://192.168.1.20:5190", "https://gateway.example/files", "this machine only")]
    [InlineData("http://facets.example:5190", "https://gateway.example/files", "this machine only")]
    [InlineData("https://127.0.0.1:5190", "https://gateway.example/files", "this machine only")]
    [InlineData("http://127.0.0.1:5190/files", "https://gateway.example/files", "this machine only")]
    [InlineData("http://127.0.0.1:5190", "/files/facets", "FACETS_PUBLIC_URL must be")]
    [InlineData("http://127.0.0.1:5190", "https://gateway.example/files?x=1", "FACETS_PUBLIC_URL must be")]
    public void Settings_that_would_open_the_server_or_give_dead_links_are_refused(string? listen, string? address, string reason)
    {
        Assert.Contains(reason, Assert.Throws<InvalidOperationException>(() => PublicationSettings.Read(listen, address)).Message);
    }

    [Fact]
    public void How_long_and_how_much_is_kept_can_be_set_within_reason()
    {
        static PublicationSettings Read(string? days, string? gigabytes) =>
            PublicationSettings.Read("http://127.0.0.1:5190", "https://gateway.example/files", days, gigabytes)!;

        var usual = Read(null, null);
        Assert.Equal((TimeSpan.FromDays(7), 5L * 1024 * 1024 * 1024), (usual.Retention, usual.MaxBytes));
        var chosen = Read("30", "50");
        Assert.Equal((TimeSpan.FromDays(30), 50L * 1024 * 1024 * 1024), (chosen.Retention, chosen.MaxBytes));

        foreach (var wrong in new[] { "0", "-1", "7.5", "a week", "4000" })
        {
            Assert.Contains("FACETS_PUBLISH_DAYS must be", Assert.Throws<InvalidOperationException>(() => Read(wrong, null)).Message);
            Assert.Contains("FACETS_PUBLISH_MAX_GB must be", Assert.Throws<InvalidOperationException>(() => Read(null, wrong)).Message);
        }
    }

    [Fact]
    public async Task A_server_that_starts_cleans_what_is_past_its_date()
    {
        var publication = _publication with { ListenUrl = new Uri($"http://127.0.0.1:{FreePort()}"), Root = _root + "-old" };
        using var old = new ExportStore(publication.Root, TimeSpan.FromMilliseconds(1)).Begin(FileName);
        await File.WriteAllTextAsync(old.FilePath, "x", TestContext.Current.CancellationToken);
        old.Complete(1);
        await Task.Delay(20, TestContext.Current.CancellationToken);

        await using (var server = new ExportServer(publication))
        {
            await server.StartAsync(TestContext.Current.CancellationToken);
            for (var i = 0; i < 250 && File.Exists(old.FilePath); i++)
                await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.False(File.Exists(old.FilePath));
        Directory.Delete(publication.Root, recursive: true);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5190")]
    [InlineData("http://localhost:5190/")]
    [InlineData("http://[::1]:5190")]
    public void Settings_of_this_machine_are_taken_with_a_folder_per_port(string listen)
    {
        var settings = PublicationSettings.Read(listen, "https://gateway.example/files/facets/")!;

        Assert.EndsWith(Path.Combine("published", "5190"), settings.Root);
        Assert.Equal("https://gateway.example/files/facets/abc", settings.LinkTo("abc"));
        Assert.Null(PublicationSettings.Read(null, string.Empty));
    }

    private async Task SaysAsync(string id, HttpStatusCode status, string french, string english)
    {
        foreach (var (language, expected) in new[] { ("fr", french), ("en-GB", english), ("de", english) })
        {
            using var response = await GetAsync(id, language);
            Assert.Equal(status, response.StatusCode);
            Assert.False(response.Headers.Contains("Refresh"));
            Assert.Contains(expected, await TextAsync(response));
        }
    }

    private static async Task<string> TextAsync(HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    private Task<HttpResponseMessage> GetAsync(string id, string? language = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/" + id);
        if (language is not null)
            request.Headers.Add("Accept-Language", language);
        return SendAsync(request);
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _browser.SendAsync(request, TestContext.Current.CancellationToken);

    private string Ready(string content)
    {
        using var export = Store().Begin(FileName);
        File.WriteAllText(export.FilePath, content);
        export.Complete(1);
        return export.Id;
    }

    private ExportStore Store() => new(_root, ExportStore.DefaultRetention);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _browser.Dispose();
        await _server.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
