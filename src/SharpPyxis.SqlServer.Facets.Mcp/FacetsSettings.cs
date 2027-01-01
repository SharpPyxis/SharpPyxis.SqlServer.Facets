using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// What the server is set up with: how many rows a query may return, where its
/// connections are stored, and the single connection an environment variable may declare instead of
/// that file.
/// </summary>
internal sealed record FacetsSettings(int MaxRows, string ConfigPath, ConnectionEntry? EnvironmentConnection)
{
    /// <summary>How exports are published, or null when they are files of this workstation.</summary>
    public PublicationSettings? Publication { get; init; }

    /// <summary>
    /// The one connection <c>--connection</c> limits the server to, which names its database. Null when
    /// the server offers every connection it knows, and the conversation goes from one to another.
    /// </summary>
    public ConnectionEntry? Target { get; private init; }

    /// <summary>These settings for one target only, its published files kept apart from those of any other.</summary>
    public FacetsSettings LimitedTo(ConnectionEntry target) =>
        this with { Target = target, Publication = Publication?.For(target) };

    /// <summary>How many rows a query returns at most when nothing else caps it.</summary>
    public const int DefaultMaxRows = 200;

    /// <summary>
    /// Reads <c>FACETS_MAX_ROWS</c>, <c>FACETS_CONFIG_PATH</c>, <c>CONNECTION_STRING</c>,
    /// <c>FACETS_DESCRIPTION</c>, and <c>FACETS_LISTEN_URL</c> with <c>FACETS_PUBLIC_URL</c>, which
    /// <c>FACETS_PUBLISH_DAYS</c> and <c>FACETS_PUBLISH_MAX_GB</c> complete, all optional.
    /// <c>CONNECTION_STRING</c> declares one connection without the encrypted file, which is how the
    /// server runs where DPAPI does not. <paramref name="configPath"/>, given on the command line, comes
    /// before <c>FACETS_CONFIG_PATH</c>.
    /// </summary>
    public static FacetsSettings FromEnvironment(string? configPath = null)
    {
        configPath ??= Environment.GetEnvironmentVariable("FACETS_CONFIG_PATH") is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : ConnectionStore.DefaultPath;

        return new FacetsSettings(ReadMaxRows(), configPath, ReadEnvironmentConnection())
        {
            Publication = PublicationSettings.Read(
                Environment.GetEnvironmentVariable("FACETS_LISTEN_URL"), Environment.GetEnvironmentVariable("FACETS_PUBLIC_URL"),
                Environment.GetEnvironmentVariable("FACETS_PUBLISH_DAYS"), Environment.GetEnvironmentVariable("FACETS_PUBLISH_MAX_GB")),
        };
    }

    // A cap the model could raise is no cap at all, so it lives in the environment like the
    // connections do. An unusable value stops the server at startup rather than at the first call.
    private static int ReadMaxRows()
    {
        if (Environment.GetEnvironmentVariable("FACETS_MAX_ROWS") is not { Length: > 0 } value)
            return DefaultMaxRows;

        if (!int.TryParse(value, out var maxRows) || maxRows <= 0)
            throw new InvalidOperationException($"FACETS_MAX_ROWS must be a positive integer, not '{value}'.");

        return maxRows;
    }

    private static ConnectionEntry? ReadEnvironmentConnection()
    {
        if (Environment.GetEnvironmentVariable("CONNECTION_STRING") is not { Length: > 0 } connectionString)
            return null;

        var builder = new SqlConnectionStringBuilder(connectionString);
        var label = Environment.GetEnvironmentVariable("FACETS_DESCRIPTION") is { Length: > 0 } value ? value : null;

        return new ConnectionEntry
        {
            Id = 0,
            Server = builder.DataSource,
            Database = builder.InitialCatalog is { Length: > 0 } catalog ? catalog : null,
            Login = builder.IntegratedSecurity ? null : builder.UserID,
            Password = builder.IntegratedSecurity ? null : builder.Password,
            Label = label,
            TrustServerCertificate = builder.TrustServerCertificate,
        };
    }
}

/// <summary>
/// Exports given as links: the address this server listens on, the one people reach its files under, and
/// the folder they are kept in. The second is only ever used to compose links; who relays it to the
/// first is not this server's business.
/// </summary>
internal sealed record PublicationSettings(Uri ListenUrl, Uri PublicUrl, string Root)
{
    /// <summary>
    /// Reads the two addresses, or null when neither is given. One without the other stops the server:
    /// links nobody serves, or files nobody is told of. So does an address other machines could reach,
    /// since this server asks nobody who they are.
    /// </summary>
    public static PublicationSettings? Read(string? listen, string? address, string? days = null, string? maxGigabytes = null)
    {
        if (string.IsNullOrEmpty(listen) && string.IsNullOrEmpty(address))
            return null;

        if (string.IsNullOrEmpty(listen) || string.IsNullOrEmpty(address))
            throw new InvalidOperationException(
                "FACETS_LISTEN_URL and FACETS_PUBLIC_URL go together: the address this server listens on, and the one people reach its files under.");

        if (!Uri.TryCreate(listen, UriKind.Absolute, out var listenUrl) || listenUrl.Scheme != Uri.UriSchemeHttp
            || listenUrl.PathAndQuery != "/" || !IsLoopback(listenUrl))
            throw new InvalidOperationException(
                $"FACETS_LISTEN_URL must be an http address of this machine only, such as http://127.0.0.1:5190, not '{listen}': "
                + "this server does not authenticate anyone, the gateway in front of it does.");

        if (!Uri.TryCreate(address, UriKind.Absolute, out var publicUrl) || publicUrl.Scheme is not ("http" or "https")
            || publicUrl.Query.Length > 0 || publicUrl.Fragment.Length > 0 || publicUrl.UserInfo.Length > 0)
            throw new InvalidOperationException(
                $"FACETS_PUBLIC_URL must be the http or https address people reach the files under, such as https://gateway.example/files/facets, not '{address}'.");

        // One folder per port, which the instances given the same two addresses share. One given the same
        // port and another public address gives no link while the first runs, so that a file of one is not
        // to be had through the address of the other.
        return new PublicationSettings(listenUrl, publicUrl, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SharpPyxis.SqlServer.Facets", "published", listenUrl.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            Retention = ReadCount("FACETS_PUBLISH_DAYS", days) is { } kept ? TimeSpan.FromDays(kept) : ExportStore.DefaultRetention,
            MaxBytes = ReadCount("FACETS_PUBLISH_MAX_GB", maxGigabytes) is { } space ? space * Gigabyte : ExportStore.DefaultMaxBytes,
        };
    }

    /// <summary>
    /// The same addresses, with a folder of files for this target alone. A gateway decides who reaches a
    /// database by deciding who reaches its server: with one folder per port, a server limited to one
    /// database would give the files of another that had the port before it, or has it now.
    /// </summary>
    /// <remarks>
    /// Named after what makes a connection: its server, its database and its login. Changing its label or
    /// its password breaks no link already given.
    /// </remarks>
    public PublicationSettings For(ConnectionEntry target)
    {
        var key = string.Join('\n', target.Server, target.Database, target.Login).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return this with { Root = $"{Root}-{Convert.ToHexStringLower(hash.AsSpan(0, 8))}" };
    }

    private const long Gigabyte = 1024 * 1024 * 1024;

    // Bounded well under what a date or a disk can hold: a slip of the keyboard stops the server at its
    // start rather than on the first export.
    private static int? ReadCount(string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        return int.TryParse(value, out var count) && count is > 0 and <= 3650
            ? count
            : throw new InvalidOperationException($"{name} must be a whole number from 1 to 3650, not '{value}'.");
    }

    // An address or localhost, and no other name: what a name stands for is decided elsewhere.
    private static bool IsLoopback(Uri url) =>
        url.Host == "localhost" || IPAddress.TryParse(url.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    /// <summary>
    /// Whether links open on this machine only, no gateway in front: whoever asks for one is then at this
    /// machine, and may be told of its paths and its settings.
    /// </summary>
    public bool IsLocal => IsLoopback(PublicUrl);

    /// <summary>How long a file is kept once written.</summary>
    public TimeSpan Retention { get; init; } = ExportStore.DefaultRetention;

    /// <summary>How much space the files may take, all together.</summary>
    public long MaxBytes { get; init; } = ExportStore.DefaultMaxBytes;

    /// <summary>The store of the published files.</summary>
    public ExportStore OpenStore() => new(Root, Retention, maxBytes: MaxBytes);

    /// <summary>
    /// How long a call waits for its export before giving the link alone: enough for a quick one to be
    /// told with its number of rows, or its error, and well under what any agent waits for.
    /// </summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The link to an export.</summary>
    public string LinkTo(string id) => $"{PublicUrl.AbsoluteUri.TrimEnd('/')}/{id}";
}
