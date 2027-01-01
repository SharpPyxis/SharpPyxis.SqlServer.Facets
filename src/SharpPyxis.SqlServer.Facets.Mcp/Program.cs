using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharpPyxis.SqlServer.Facets;
using SharpPyxis.SqlServer.Facets.Mcp;

CommandLine commandLine;
FacetsSettings settings;
ConnectionStore store;
try
{
    commandLine = CommandLine.Parse(args);
    settings = FacetsSettings.FromEnvironment(commandLine.ConfigPath);

    store = new ConnectionStore(settings.ConfigPath);

    if (settings.EnvironmentConnection is not null && commandLine.Verb is (null or "serve"))
    {
        if (commandLine.ConfigPath is not null)
            throw new InvalidOperationException(
                "--config and the CONNECTION_STRING environment variable both say where the connections come from. Keep one.");

        if (commandLine.Connection is not null)
            throw new InvalidOperationException(
                "--connection and the CONNECTION_STRING environment variable both name a target. Keep one.");
    }

    // Resolved before the client is answered: limited to a target it cannot find, the server has
    // nothing to serve, and must not fall back on the other connections.
    if (commandLine is { Verb: null or "serve", Connection: { } target })
        settings = settings.LimitedTo(ConnectionChoice.FindTarget(store, target));
}
catch (InvalidOperationException exception)
{
    // stderr is what a client keeps in its log: stdout belongs to the protocol.
    Console.Error.WriteLine($"facets-mcp: {exception.Message}");
    return 1;
}

// Credentials are typed here, in the foreground, started by the user. The server never asks.
if (commandLine.Verb == "configure")
    return Configurator.Run(store, commandLine.Arguments);

// An MCP client always launches this with stdin on a pipe; a person launching it from a console
// does not. That is what tells a server start from someone looking for the command line — and
// 'serve' says it outright, for a configuration that would rather be explicit.
if (commandLine.Verb == "help" || (commandLine.Verb != "serve" && !Console.IsInputRedirected))
{
    Console.WriteLine("""
        SharpPyxis.SqlServer.Facets — aggregated access to the views a SQL Server database exposes to an agent.

        This is an MCP server: an MCP client starts it and speaks to it over standard input.
        Started from a console, it has nothing to say, so it shows this instead.

          facets-mcp configure   manage the connections it works against
          facets-mcp serve       run the server against this console, for debugging

        Option of both commands:

          --config <path>        the file of connections, instead of the default one

        Option of serve:

          --connection <label>   serve this connection only, given by its label or its number; the
                                 conversation cannot go to another one
        """);
    return 0;
}

// An address already taken stops nothing: a client may run several instances of this server with the same
// settings, and each must answer its queries.
await using var exports = settings.Publication is { } publication ? new ExportServer(publication) : null;
if (exports is not null)
    await exports.StartAsync(CancellationToken.None);

var builder = Host.CreateApplicationBuilder();

// stdout belongs to the MCP protocol: every log goes to stderr.
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

var facets = new FacetsTools(settings, store, exports);
var tools = facets.CreateTools().ToList();

builder.Services
    .AddMcpServer(options => options.ServerInstructions =
        "Aggregated access to the views a SQL Server database owner exposed for an agent, through a dictionary "
        + "that says what each view and column means. No SQL is accepted: a query names a view, dimensions, "
        + "measures and filters from the dictionary. "
        + (settings.Target is null
            ? "Each call names the connection it works on, and the database when the connection names a server "
              + "only: nothing is remembered from one call to the next. list_connections lists the connections; "
              + "every result names the target it came from."
            : $"It works on one database: {settings.Target.Describe()}."))
    .WithStdioServerTransport()
    .WithTools(tools)
    .WithRequestFilters(filters => filters.AddCallToolFilter(ArgumentCheck.Filter(tools)));

var host = builder.Build();

// The person who declared this server is not in the conversation: the log is where they look. Read
// aside, so that a slow instance does not delay the handshake.
if (settings.Target is not null)
    _ = Task.Run(() =>
    {
        if (facets.AdministratorWarning is { } warning)
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Facets").LogWarning("{Warning}", warning);
    });

await host.RunAsync();
return 0;
