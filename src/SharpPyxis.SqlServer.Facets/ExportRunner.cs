using Microsoft.Data.SqlClient;

namespace SharpPyxis.SqlServer.Facets;

/// <summary>
/// Runs the exports to publish, apart from the call that asked for them: an agent gives up on a call
/// long before a large view is read, and cancelling it must not lose the work. An export ends with its
/// query or with the process, never with the call.
/// </summary>
/// <param name="store">Where the exports and their states are kept.</param>
/// <param name="onError">Told of what made an export fail, whose detail the state does not keep.</param>
public sealed class ExportRunner(ExportStore store, Action<string, Exception>? onError = null)
{
    /// <summary>
    /// How many exports query the database at once; the next ones wait, and read as running. One server
    /// may stand for several people, and each export reads a whole view.
    /// </summary>
    public const int MaxRunning = 3;

    private readonly SemaphoreSlim _slots = new(MaxRunning);

    /// <summary>
    /// Starts an export and returns at once. <see cref="ExportRun.Ended"/> completes when it ends, whatever
    /// the outcome, and never faults: the store tells what happened.
    /// </summary>
    public ExportRun Start(string connectionString, ComposedQuery query, string fileName)
    {
        var export = store.Begin(fileName);
        return new ExportRun(export.Id, Task.Run(() => RunAsync(export, connectionString, query)));
    }

    private async Task RunAsync(ExportInProgress export, string connectionString, ComposedQuery query)
    {
        using var held = export;
        await _slots.WaitAsync();
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            export.Complete(await FileExport.WriteAsync(connection, query, export.FilePath, onRows: null, CancellationToken.None, store.Room()));
        }
        catch (Exception exception)
        {
            onError?.Invoke(export.Id, exception);
            try
            {
                export.Fail(Kind(exception));
            }
            catch (Exception unwritten) when (unwritten is IOException or UnauthorizedAccessException)
            {
                // A full disk takes no outcome either: let go of, the export reads as interrupted.
                onError?.Invoke(export.Id, unwritten);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    // -2 is the number SqlClient gives to a command that ran out of time.
    private static ExportFailure Kind(Exception exception) => exception switch
    {
        SqlException { Number: -2 } => ExportFailure.Timeout,
        SqlException => ExportFailure.Database,
        ExportTooLargeException => ExportFailure.Space,
        IOException or UnauthorizedAccessException => ExportFailure.Storage,
        _ => ExportFailure.Unexpected,
    };
}

/// <summary>An export started: its identifier, and the task that completes when it ends.</summary>
public sealed record ExportRun(string Id, Task Ended);
