using Microsoft.Data.SqlClient;

namespace SharpPyxis.SqlServer.Facets.Mcp;

/// <summary>
/// Tells when the login is an administrator of the instance or of the database. This server reads data
/// by design; what the rights must still guarantee is that it reads only the views of facets, and an
/// administrator reads everything.
/// </summary>
internal static class LoginCheck
{
    /// <summary>
    /// Tells whether the login behind <paramref name="connectionString"/> is an administrator, and why, or
    /// that the check could not run.
    /// </summary>
    public static LoginRights Check(string connectionString)
    {
        try
        {
            using var connection = new SqlConnection(connectionString);
            connection.Open();
            return Check(connection);
        }
        catch (SqlException)
        {
            // The tool that needs this connection will report why it cannot open.
            return LoginRights.Unknown;
        }
    }

    /// <summary>Same check, on a connection already open.</summary>
    public static LoginRights Check(SqlConnection connection)
    {
        try
        {
            using var command = new SqlCommand("select is_srvrolemember('sysadmin'), is_member('db_owner');", connection);
            using var reader = command.ExecuteReader();
            reader.Read();

            if (!reader.IsDBNull(0) && reader.GetInt32(0) == 1)
                return new(Checked: true, "sysadmin");

            return new(Checked: true, !reader.IsDBNull(1) && reader.GetInt32(1) == 1 ? "db_owner" : null);
        }
        catch (SqlException)
        {
            return LoginRights.Unknown;
        }
    }

    /// <summary>
    /// The answer to whoever asks for the rights: it always says something, since a silence reads as a
    /// clean answer and as a missing one alike.
    /// </summary>
    public static string Describe(LoginRights rights) => rights switch
    {
        { Reason: { } reason } => Warning(reason),
        { Checked: true } => "nothing shows that the login is an administrator: it is neither sysadmin nor db_owner.",
        _ => "not checked, the connection or the query failed. This says nothing of whether the login is an administrator.",
    };

    /// <summary>What the person choosing the login, and the model, are told.</summary>
    public static string Warning(string reason) =>
        $"This login is an administrator ({reason}): only the code of this server keeps an agent to the views "
        + "of facets. The login of Create-FacetsLogin.sql makes that guarantee independent of the server.";
}

/// <summary>
/// What the check of a login found: <paramref name="Reason"/> when it is an administrator, and whether the
/// check could run at all, so that a failure never reads as a clean answer.
/// </summary>
internal sealed record LoginRights(bool Checked, string? Reason)
{
    public static readonly LoginRights Unknown = new(Checked: false, Reason: null);
}
