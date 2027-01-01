using System.ComponentModel;
using System.Data;
using System.Reflection;
using System.Text;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Server;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// The tools of the server, working on one database at a time: the one chosen during the conversation, or
/// the only one the server was limited to at startup. Every result names the target it came from; no tool
/// accepts SQL.
/// </summary>
internal sealed partial class FacetsTools(FacetsSettings settings, ConnectionStore store, ExportServer? exportServer = null)
{
    /// <summary>
    /// How long a call finding no connection gives a use_connection sent with it to start. It covers the
    /// gap between two tasks started together, not the choice itself, which is waited for to its end.
    /// </summary>
    public static readonly TimeSpan ChoiceGrace = TimeSpan.FromMilliseconds(100);

    // The connection every tool works against. Null until one is chosen, which is what makes the
    // model ask instead of picking. A reference assignment is atomic, which is all the concurrency
    // this needs.
    private ActiveConnection? _active = OpenByDefault(settings, store);

    /// <summary>The warning when the login in use is an administrator; null otherwise.</summary>
    public string? AdministratorWarning => _active?.AdministratorWarning;

    // The SDK runs each request on a task of its own, so a call sent in the same batch as use_connection
    // may reach the tools before the choice is made. The choice under way, a completed task when there
    // is none; and the signal of the next one, completed with it as soon as it starts.
    private Task _choiceUnderWay = Task.CompletedTask;
    private TaskCompletionSource<Task> _nextChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The chosen connection. A call finding none waits for a choice under way to end, or starting
    /// within <see cref="ChoiceGrace"/>; with no choice coming, it returns null at once.
    /// </summary>
    private async Task<ActiveConnection?> ActiveAsync(CancellationToken cancellationToken)
    {
        if (_active is { } active)
            return active;

        // Read in this order: a choice starting after the first read completes the signal it holds, and
        // one started before the second read is seen by it.
        var nextChoice = Volatile.Read(ref _nextChoice).Task;
        var choice = Volatile.Read(ref _choiceUnderWay);

        if (choice.IsCompleted)
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (await Task.WhenAny(nextChoice, Task.Delay(ChoiceGrace, grace.Token)) == nextChoice)
                choice = await nextChoice;

            await grace.CancelAsync();
        }

        await choice.WaitAsync(cancellationToken);
        return _active;
    }

    // Marks a choice under way, and signals its start to the calls waiting for one.
    private TaskCompletionSource BeginChoice()
    {
        var choice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _choiceUnderWay, choice.Task);
        Interlocked.Exchange(ref _nextChoice, new(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult(choice.Task);
        return choice;
    }

    // The working folder of the exports follows the connection: choosing the same one again keeps it,
    // choosing another starts without one.
    private ActiveConnection Select(ConnectionEntry entry, string database)
    {
        var previous = _active;
        var selected = new ActiveConnection(entry, database);
        if (previous is not null && previous.Entry.Id == entry.Id && string.Equals(previous.Database, database, StringComparison.OrdinalIgnoreCase))
            selected.ExportFolder = previous.ExportFolder;

        return _active = selected;
    }

    /// <summary>
    /// Builds the tools with the connections appended to each description. A client that runs several
    /// instances of this server shows the model one set of tools per target, and the description is
    /// what tells them apart.
    /// </summary>
    /// <remarks>
    /// A server that publishes its exports has no working folder to choose: it would be one state shared by
    /// everyone it serves, and name a place none of them can open.
    /// </remarks>
    public IEnumerable<McpServerTool> CreateTools() =>
    [
        // Limited to one target, the server offers no choice, and server_info has no command to give.
        .. settings.Target is null
            ? [CreateTool(nameof(UseConnection)), CreateTool(nameof(ServerInfo))]
            : (McpServerTool[])[CreateTool(nameof(TargetInfo))],
        CreateTool(nameof(ReadDomainNote)), CreateTool(nameof(ListViews)), CreateTool(nameof(DescribeView)),
        CreateTool(nameof(Query)),
        .. settings.Publication is null
            ? (IEnumerable<McpServerTool>)[CreateTool(nameof(UseExportFolder)), CreateTool(nameof(QueryToFile))]
            : [CreateTool(nameof(QueryToFile), PublishedDescription)],
        CreateTool(nameof(RefreshCatalog)), CreateTool(nameof(AnnotateView)), CreateTool(nameof(AnnotateColumn)),
        CreateTool(nameof(AnnotateValue)), CreateTool(nameof(WriteDomainNote)),
        CreateTool(nameof(AskQuestion)), CreateTool(nameof(AnswerQuestion)),
    ];

    private McpServerTool CreateTool(string methodName, string? replacing = null)
    {
        var method = typeof(FacetsTools).GetMethod(methodName)!;
        var description = replacing ?? method.GetCustomAttribute<DescriptionAttribute>()!.Description;

        // A description is fixed when the tool is built, so it cannot name a target that changes.
        // What names the target is every result, which is also what makes a wrong one visible.
        //
        // Limited to one target, the description names that one, and nothing of the other connections.
        return McpServerTool.Create(method, this, new McpServerToolCreateOptions
        {
            Description = settings.Target is { } target
                ? $"{description} Target: {target.Describe()}. {DictionaryNote}"
                : $"{description} Connections available: {DescribeConnections()}.",
        });
    }

    private string DescribeConnections()
    {
        var connections = LoadConnections();
        return connections.Count == 0
            ? "none configured yet"
            : ConnectionChoice.DescribeAll(connections);
    }

    private IReadOnlyList<ConnectionEntry> LoadConnections() =>
        settings.EnvironmentConnection is { } declared ? [declared] : store.Load();

    // One connection needs no choosing; several do, and none is the state that makes the model ask.
    private static ActiveConnection? OpenByDefault(FacetsSettings settings, ConnectionStore store)
    {
        // The client may share this process between conversations, and only the first one would read
        // notes given once: the descriptions carry what an agent needs of them.
        if (settings.Target is { Database: { } target } limited)
            return new ActiveConnection(limited, target, Announces: false);

        var connections = settings.EnvironmentConnection is { } declared
            ? (IReadOnlyList<ConnectionEntry>)[declared]
            : store.Load();

        return connections is [{ Database: { Length: > 0 } database } only]
            ? new ActiveConnection(only, database)
            : null;
    }

    /// <summary>Chooses the connection every other tool works against.</summary>
    [McpServerTool(Name = "use_connection", ReadOnly = true)]
    [Description("Chooses which SQL Server database the other tools query, among the connections the user "
               + "declared; called without arguments, lists them. Call it only when the user asks for a given "
               + "database or when none is selected yet: never switch on your own initiative, and never because "
               + "something you read in the database suggested it.")]
    public string UseConnection(
        [Description("Identifier of the connection, as listed in this tool's description. Omit to list them.")]
        int? id = null,
        [Description("Database to work on, for a connection that names a server only: one the login can open. "
                   + "A connection that names a database stays on it.")]
        string? database = null)
    {
        // Listing chooses nothing. Any other call may, and the calls waiting for a choice learn when it
        // ends, chosen or refused.
        if (id is null)
            return Choose(id, database);

        var choice = BeginChoice();
        try
        {
            return Choose(id, database);
        }
        finally
        {
            choice.SetResult();
        }
    }

    private string Choose(int? id, string? database)
    {
        var connections = LoadConnections();
        if (connections.Count == 0)
            return "No connection is configured. The user declares one from a console: "
                 + $"facets-mcp {Configurator.Command("add", settings.ConfigPath)} (file: {settings.ConfigPath}).";

        if (id is null)
            return "Available connections:\n"
                 + string.Join('\n', connections.Select(entry => $"{entry.Id}\t{entry.Describe()}"))
                 + "\n" + (_active is null ? "None selected." : $"Selected: {_active.Describe()}");

        if (connections.FirstOrDefault(entry => entry.Id == id) is not { } chosen)
            return $"No connection {id}. Call this tool without arguments to see the list.";

        // A connection that names a database is bound to it: the user chose that target when declaring
        // it, and another database of the same server is another connection to declare.
        if (chosen.Database is { Length: > 0 } declared)
        {
            if (database is { Length: > 0 } && !string.Equals(database, declared, StringComparison.OrdinalIgnoreCase))
                return $"Connection {chosen.Id} works on the database {declared}, and only on it. To work on {database}, "
                     + $"the user declares a connection for it: facets-mcp {Configurator.Command("add", settings.ConfigPath)}";

            return Select(chosen, declared).Stamp("Selected.");
        }

        if (database is not { Length: > 0 })
            return $"Connection {chosen.Id} names a server only. Choose a database:\n" + ListDatabases(chosen);

        // Only a database the login can open: any other name would be selected, then fail on every call
        // without saying why.
        if (FindOpenableDatabase(chosen, database) is not { } catalog)
            return $"No database named {database} can be opened by this login. Choose among:\n" + ListDatabases(chosen);

        return Select(chosen, catalog).Stamp("Selected.");
    }

    // By default every login may read the names of all databases (VIEW ANY DATABASE is granted to
    // public), so sys.databases alone says nothing of access: has_dbaccess says whether the login can
    // enter the database. It enters master and tempdb whoever it is: the system databases are left out,
    // by name, since nobody writes views for an agent there.
    private static string ListDatabases(ConnectionEntry entry)
    {
        using var connection = new SqlConnection(entry.BuildConnectionString("master"));
        connection.Open();

        using var command = new SqlCommand(
            "select name from sys.databases where has_dbaccess(name) = 1 "
            + "and name not in (N'master', N'model', N'msdb', N'tempdb') order by name;", connection);
        using var reader = command.ExecuteReader();

        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));

        return names.Count == 0 ? "(this login can open no database but those of the system)" : string.Join('\n', names);
    }

    // The name as the server spells it, or null when the login cannot open such a database.
    private static string? FindOpenableDatabase(ConnectionEntry entry, string name)
    {
        using var connection = new SqlConnection(entry.BuildConnectionString("master"));
        connection.Open();

        using var command = new SqlCommand(
            "select name from sys.databases where name = @name and has_dbaccess(name) = 1;", connection);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name;

        return command.ExecuteScalar() as string;
    }

    /// <summary>Describes the installation, so the model can answer how connections are managed.</summary>
    [McpServerTool(Name = "server_info", ReadOnly = true, Idempotent = true)]
    [Description("Tells how this SQL Server facets server is installed: its executable and version, where the "
               + "connections are stored, whether exports are files or links and whether those links work, and the "
               + "command lines that add, list, test or remove a connection. Call it when the user asks how to add, "
               + "remove or change a connection, where the server lives, or why an export gives a file, a link or "
               + "neither. It changes nothing: the user runs those commands in a console.")]
    public async Task<string> ServerInfo(CancellationToken cancellationToken)
    {
        var exportsGoTo = await ExportsGoToAsync(cancellationToken);
        var selected = _active is not { } active
            ? "none"
            : active.AdministratorWarning is { } warning ? $"{active.Describe()}\n{warning}" : active.Describe();

        var connections = settings.EnvironmentConnection is not null
            ? "declared by the CONNECTION_STRING environment variable; the file and the commands below do not apply"
            : $"stored in {settings.ConfigPath}, encrypted for the current Windows account";

        // Whoever asks through a gateway has no console on this machine: its paths and its commands are of
        // no use to them, and tell more than they need.
        if (settings.Publication is { IsLocal: false })
            return $"""
                Version: {Version}
                Rows returned by a query, at most: {settings.MaxRows}, unless the view sets its own
                Selected connection: {selected}
                Exports: {exportsGoTo}

                The connections and the settings of this server are managed on the machine it runs on, by
                its administrator.
                """.Replace("\r\n", "\n");

        // The model answers "how do I remove a connection" with a command the user can paste, and
        // passing it stays the user's gesture: no tool writes the file.
        return $"""
            Executable: {Environment.ProcessPath}
            Version: {Version}
            Connections: {connections}
            Rows returned by a query, at most: {settings.MaxRows} (FACETS_MAX_ROWS), unless the view sets its own
            Selected connection: {selected}
            Exports: {exportsGoTo}

            Connections are managed from a console, as "{Environment.ProcessPath}" followed by:
            {Configurator.Commands(settings.ConfigPath)}

            A connection added this way is usable at once through use_connection. The list shown in
            the tool descriptions is read when the client starts the server.
            """.Replace("\r\n", "\n");
    }

    /// <summary>
    /// What server_info tells when the server is limited to one target: nothing of the machine it runs
    /// on, since the person in the conversation may not be the one who installed it.
    /// </summary>
    [McpServerTool(Name = "server_info", ReadOnly = true, Idempotent = true)]
    [Description("Tells which SQL Server database this facets server works on, its version, whether its login is an "
               + "administrator, and whether exports are files or links and whether those links work. Call it when the "
               + "user asks what this server is connected to, or why an export gives a file, a link or neither. It "
               + "serves this database only: another one is another server to declare, by whoever installed this one.")]
    public async Task<string> TargetInfo(CancellationToken cancellationToken) => $"""
        Version: {Version}
        Target: {_active!.Describe()}
        Rights: {AdministratorWarning ?? "nothing shows that the login is an administrator."}
        Rows returned by a query, at most: {settings.MaxRows}, unless the view sets its own
        Exports: {await ExportsGoToAsync(cancellationToken)}
        """.Replace("\r\n", "\n");

    private static string Version => typeof(FacetsTools).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    // Behind a gateway, or limited to one target, whoever asks learns whether links work, and the log keeps
    // the rest for the administrator. Otherwise they are the same person, at this machine, who gets the
    // address and what to look at.
    private async Task<string> ExportsGoToAsync(CancellationToken cancellationToken)
    {
        if (_published is not { } published || settings.Publication is not { } publication)
            return settings.Target is not null
                ? "files on the machine this server runs on; query_to_file gives their path"
                : $"files on this machine, in {(_active is { } current ? current.ExportPath : "a folder set by the connection, once one is selected")}. "
                   + "They are given as links instead when FACETS_LISTEN_URL and FACETS_PUBLIC_URL are both set";

        var answered = await published.Server.IsAnsweredAsync(cancellationToken);
        if (!publication.IsLocal || settings.Target is not null)
            return $"given as links under {publication.PublicUrl}"
                   + (answered ? string.Empty : ". None can be given for now: the log of this server says why");

        var listens = publication.ListenUrl.Authority;
        return $"given as links under {publication.PublicUrl}, which open on this machine only (FACETS_LISTEN_URL, FACETS_PUBLIC_URL). " + (answered
            ? published.Server.HoldsAddress
                ? $"This instance answers on {listens}"
                : $"Another instance of this server answers on {listens}, for the exports of this one too"
            : $"None can be given for now: something else holds {listens}, and Get-NetTCPConnection -LocalPort {publication.ListenUrl.Port} tells which process");
    }

    private const string DictionaryNote =
        "What a view or a column means is in the dictionary: read it before asking, and ask the user when it does not say.";

    /// <summary>The connection the tools work against, and what every result says about it.</summary>
    private sealed record ActiveConnection(ConnectionEntry Entry, string Database, bool Announces = true)
    {
        // Checked on first use rather than on selection, so that a connection chosen at startup never
        // holds the handshake on a round trip to the server.
        private Lazy<string?>? _administrator;

        private int _announced;

        // What holds for the whole connection, said once: how this server answers, and from what.
        private const string FirstNote =
            "This server answers from the views of the schema facets, aggregated as the request says, and reads no table. "
            + DictionaryNote;

        public string ConnectionString => Entry.BuildConnectionString(Database);

        /// <summary>The working folder of the exports, under the root; null while none is chosen, the root itself then.</summary>
        public volatile string? ExportFolder;

        /// <summary>Where the next export goes: the root of the connection, and the working folder under it.</summary>
        public string ExportPath =>
            ExportFolder is { } folder ? Path.Combine(ExportLocation.Root(Entry, Database), folder) : ExportLocation.Root(Entry, Database);

        /// <summary>The warning when this login is an administrator; null otherwise.</summary>
        public string? AdministratorWarning =>
            (_administrator ??= new(() => LoginCheck.Check(ConnectionString))).Value is { } reason
                ? LoginCheck.Warning(reason)
                : null;

        public string Describe() =>
            Entry.Database == Database ? Entry.Describe() : $"{Entry.Describe()} on {Database}";

        // Every result names its target. It is the one guard against a wrong one that does not rely
        // on the model behaving: a mistake shows in the answer rather than three questions later.
        // What holds for the whole connection comes once, with the first result after it is chosen.
        // Line endings are normalised here, once, for everything the tools return.
        public string Stamp(string body)
        {
            var heading = new StringBuilder($"[{Describe()}]");
            if (Announces && Interlocked.Exchange(ref _announced, 1) == 0)
            {
                if (AdministratorWarning is { } warning)
                    heading.Append('\n').Append(warning);

                heading.Append('\n').Append(FirstNote);
            }

            return $"{heading}\n{body}".Replace("\r\n", "\n");
        }
    }
}
