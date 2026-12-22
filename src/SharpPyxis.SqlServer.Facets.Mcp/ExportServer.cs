using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// Serves the published exports over HTTP, one address per export and nothing else: no list, no tool, no
/// way to ask for an export. It listens on this machine only and authenticates nobody; the gateway in
/// front of it does. MCP stays on stdio.
/// </summary>
internal sealed class ExportServer(PublicationSettings publication) : IAsyncDisposable
{
    /// <summary>How often files past their date are removed, after a first time at the start.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    private readonly ExportStore _exports = publication.OpenStore();
    private readonly CancellationTokenSource _stopping = new();
    private Task _sweeping = Task.CompletedTask;

    // A page of another site can make a browser of this machine call this address under a name of its own
    // choosing: only the two names this server knows itself by are answered.
    private readonly HashSet<string> _hosts =
        new([publication.ListenUrl.Authority, publication.PublicUrl.Authority], StringComparer.OrdinalIgnoreCase);

    private WebApplication? _app;

    /// <summary>Opens the address, or throws <see cref="InvalidOperationException"/> when it is taken.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Empty: no appsettings.json of the folder the client started in, no ASPNETCORE_URLS, which could
        // open another address than the one that was checked.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());

        // stdout belongs to the MCP protocol here too.
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // A start that fails is told by the exception below, in one sentence: its stack would bury it.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            if (IPAddress.TryParse(publication.ListenUrl.Host.Trim('[', ']'), out var address))
                kestrel.Listen(address, publication.ListenUrl.Port);
            else
                kestrel.ListenLocalhost(publication.ListenUrl.Port);
        });

        _app = builder.Build();
        _app.Run(AnswerAsync);

        try
        {
            await _app.StartAsync(cancellationToken);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"This server cannot listen on {publication.ListenUrl.Authority}: {exception.Message} Another instance may be using it; "
                + "each one that publishes needs a FACETS_LISTEN_URL of its own.", exception);
        }

        // Once the address is held: the folder of this port is then this process's alone to clean.
        _sweeping = Task.Run(SweepAsync, CancellationToken.None);
    }

    private async Task SweepAsync()
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            do
            {
                try
                {
                    _exports.Sweep((id, exception) => Console.Error.WriteLine($"Export {id} could not be cleaned: {exception.Message}"));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The root itself could not be read: links are served all the same, and the next hour tries again.
                    Console.Error.WriteLine($"The published exports could not be cleaned: {exception.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(_stopping.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var (request, response) = (context.Request, context.Response);

        // What the files hold is for whoever was given the link: kept by no cache, guessed by no browser,
        // and the address, which is the secret, sent to no other site.
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";

        if (!_hosts.Contains(request.Host.Value ?? string.Empty))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return;
        }

        var export = _exports.Find((request.Path.Value ?? string.Empty).TrimStart('/'));
        if (export is { State: ExportState.Ready } && Open(export) is { } file)
        {
            await TypedResults.Stream(file, "text/csv; charset=utf-8", export.FileName, enableRangeProcessing: true).ExecuteAsync(context);
            return;
        }

        // Ready, and gone since: it expired between the two.
        var state = export?.State is ExportState.Ready ? ExportState.Expired : export?.State;
        await TellAsync(context, state, export);
    }

    // Shared for deletion: a download under way does not keep an expired file from being removed.
    private static FileStream? Open(StoredExport export)
    {
        try
        {
            return new FileStream(
                export.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 81920, FileOptions.Asynchronous);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // No 5xx for an export that failed: this server is well, and a relay would take it for one that is not.
    private static async Task TellAsync(HttpContext context, ExportState? state, StoredExport? export)
    {
        var response = context.Response;
        response.StatusCode = state switch
        {
            ExportState.Running => StatusCodes.Status202Accepted,
            ExportState.Expired => StatusCodes.Status410Gone,
            _ => StatusCodes.Status404NotFound,
        };

        // The page asks again by itself, and the download starts once the file is there.
        if (state is ExportState.Running)
            response.Headers["Refresh"] = "5";

        var french = ExportPage.PrefersFrench(context.Request.GetTypedHeaders().AcceptLanguage);
        response.Headers.Vary = HeaderNames.AcceptLanguage;
        response.Headers.ContentLanguage = french ? "fr" : "en";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
        response.ContentType = "text/html; charset=utf-8";

        if (!HttpMethods.IsHead(context.Request.Method))
            await response.WriteAsync(ExportPage.Render(state, export?.FileName, export?.Failure, french), context.RequestAborted);
    }

    /// <summary>Closes the address, and with it the downloads under way.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _sweeping;
        if (_app is not null)
            await _app.DisposeAsync();
        _stopping.Dispose();
    }
}
