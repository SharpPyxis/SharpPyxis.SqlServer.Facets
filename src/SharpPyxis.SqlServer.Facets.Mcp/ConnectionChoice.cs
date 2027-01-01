using System.Globalization;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// Which stored connection a label or an identifier designates. Apart from the store, which belongs to the
/// engine and knows neither <c>configure</c> nor <c>--connection</c>.
/// </summary>
internal static class ConnectionChoice
{
    /// <summary>
    /// Finds the connection a server is limited to, by its label or its identifier, or throws
    /// <see cref="InvalidOperationException"/> saying why it cannot be used.
    /// </summary>
    public static ConnectionEntry FindTarget(ConnectionStore store, string labelOrId)
    {
        var found = Select(store.Load(), labelOrId, out var problem)
                    ?? throw new InvalidOperationException($"{problem} (file: {store.FilePath})");

        if (found.Database is not { Length: > 0 })
            throw new InvalidOperationException(
                $"Connection {found.Id} = {found.Describe()} names a server only, and --connection limits the "
                + $"server to one database. Declare a connection that names it: facets-mcp {Configurator.Command("add", store.FilePath)}");

        return found;
    }

    /// <summary>
    /// The connection a label or an identifier designates, or null with the <paramref name="problem"/>.
    /// </summary>
    public static ConnectionEntry? Select(IReadOnlyList<ConnectionEntry> connections, string labelOrId, out string? problem)
    {
        // Digits are an identifier, and nothing else: configure refuses a label made of digits.
        var matches = IsIdentifier(labelOrId)
            ? connections.Where(entry => entry.Id.ToString(CultureInfo.InvariantCulture) == labelOrId).ToArray()
            : connections.Where(entry => SameLabel(entry.Label, labelOrId)).ToArray();

        // A label was free of any check until 0.5.0, so a file may hold the same one twice.
        problem = matches.Length switch
        {
            0 => $"No connection '{labelOrId}'. Those declared: {(connections.Count == 0 ? "none" : DescribeAll(connections))}.",
            1 => null,
            _ => $"Several connections are labelled '{labelOrId}': {DescribeAll(matches)}. Give the number instead.",
        };

        return problem is null ? matches[0] : null;
    }

    /// <summary>Why a new connection cannot take this label, or null when it can.</summary>
    public static string? LabelProblem(ConnectionStore store, string label)
    {
        if (IsIdentifier(label))
            return "A label made of digits only would read as the identifier of a connection.";

        return store.Load().FirstOrDefault(entry => SameLabel(entry.Label, label)) is { } taken
            ? $"Connection {taken.Id} already has this label: {taken.Describe()}."
            : null;
    }

    /// <summary>Connections as the model and the user read them, each with its number.</summary>
    public static string DescribeAll(IEnumerable<ConnectionEntry> connections) =>
        string.Join("; ", connections.Select(entry => $"{entry.Id} = {entry.Describe()}"));

    private static bool IsIdentifier(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);

    private static bool SameLabel(string? label, string other) =>
        string.Equals(label?.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);
}
