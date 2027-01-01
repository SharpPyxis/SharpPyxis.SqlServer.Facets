using System.Net;
using System.Net.Sockets;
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
/// <remarks>
/// A client may run several instances of this server with the same settings, and only one can hold the
/// address. That one answers for the files of all: each writes its exports to the folder they share. The
/// others take the address over when it stops.
/// </remarks>
internal sealed class ExportServer(PublicationSettings publication) : IAsyncDisposable
{
    /// <summary>How often files past their date are removed, after a first time at the start.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    /// <summary>How often an instance that does not hold the address looks whether it is free.</summary>
    public TimeSpan TakeOverInterval { get; init; } = TimeSpan.FromSeconds(10);

    // An instance that has just opened the address has not said so yet: for that moment it looks like
    // another program, and asking again tells the two apart.
    private const int Attempts = 5;
    private static readonly TimeSpan BetweenAttempts = TimeSpan.FromMilliseconds(100);

    private readonly ExportStore _exports = publication.OpenStore();
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _opening = new(1, 1);
    private Task _watching = Task.CompletedTask;
    private Task _sweeping = Task.CompletedTask;
    private string? _told;
    private bool _disposed;

    // A page of another site can make a browser of this machine call this address under a name of its own
    // choosing: only the two names this server knows itself by are answered.
    private readonly HashSet<string> _hosts =
        new([publication.ListenUrl.Authority, publication.PublicUrl.Authority], StringComparer.OrdinalIgnoreCase);

    private WebApplication? _app;
    private IDisposable? _serving;

    /// <summary>
    /// Opens the address if it is free, then keeps an eye on it: an address already taken stops nothing.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await IsAnsweredAsync(cancellationToken);
        _watching = Task.Run(WatchAsync, CancellationToken.None);
    }

    /// <summary>
    /// Whether a link given now is answered: by this instance, which opens the address if it is free, or by
    /// another that shares the same files. False when the address belongs to something else.
    /// </summary>
    public async Task<bool> IsAnsweredAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await TryAnswerAsync(cancellationToken) is not { } refusal)
                return true;

            if (attempt == Attempts)
            {
                Tell($"This server cannot listen on {publication.ListenUrl.Authority}, so it gives no link: {refusal} It is not held by an "
                     + "instance that shares its files: one with the same FACETS_PUBLIC_URL, and limited to the same connection "
                     + "if this one is limited. Get-NetTCPConnection -LocalPort "
                     + $"{publication.ListenUrl.Port} tells which process listens there. Everything else works.");
                return false;
            }

            await Task.Delay(BetweenAttempts, cancellationToken);
        }
    }

    /// <summary>Whether this instance is the one that holds the address.</summary>
    public bool HoldsAddress => _app is not null;

    // Null when links are answered, or what kept the address from being opened.
    private async Task<string?> TryAnswerAsync(CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken);
        try
        {
            if (_app is not null)
                return null;

            if (_exports.IsServed(publication.PublicUrl))
            {
                Tell($"Another instance answers on {publication.ListenUrl.Authority}, for the exports of this one too.");
                return null;
            }

            // Not cancelled with the call that asked: half open, the address would be of no use to anyone.
            return await OpenAsync();
        }
        finally
        {
            _opening.Release();
        }
    }

    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TakeOverInterval);
        try
        {
            while (_app is null && await timer.WaitForNextTickAsync(_stopping.Token))
                await IsAnsweredAsync(_stopping.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Once per change: an address held by another program is tried again for as long as the server runs.
    private void Tell(string message)
    {
        if (Interlocked.Exchange(ref _told, message) != message)
            Console.Error.WriteLine(message);
    }

    // Null when the address is open, or why it is not.
    private async Task<string?> OpenAsync()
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

        var app = builder.Build();
        app.Run(AnswerAsync);

        try
        {
            // The address first, the word after: only one process can open it, whatever the others believe.
            await app.StartAsync(CancellationToken.None);
            _serving = await ServeAsync();
        }
        catch (Exception exception) when (exception is IOException or SocketException or UnauthorizedAccessException)
        {
            await app.DisposeAsync();
            return exception.Message;
        }

        _app = app;
        Tell($"This instance answers on {publication.ListenUrl.Authority}.");

        // One hourly sweep for the folder, by the instance that holds the address.
        _sweeping = Task.Run(SweepAsync, CancellationToken.None);
        return null;
    }

    // Refused for the instant another instance looks whether the file is held; asked again, it is given.
    private async Task<IDisposable> ServeAsync()
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            if (_exports.TryServe(publication.PublicUrl) is { } serving)
                return serving;

            await Task.Delay(BetweenAttempts / Attempts);
        }

        throw new IOException("The folder of the exports could not be marked as served.");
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
        if (Interlocked.Exchange(ref _disposed, true))
            return;

        await _stopping.CancelAsync();
        await _watching;
        await _sweeping;

        // The word before the address: downloads may take time to close, and another instance can already
        // be trying to take over.
        _serving?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _opening.Dispose();
        _stopping.Dispose();
    }
}
