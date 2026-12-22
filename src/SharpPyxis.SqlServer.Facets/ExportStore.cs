using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SharpPyxis.SqlServer.Facets;

/// <summary>Where an export stands, as whoever opens its address is told.</summary>
public enum ExportState
{
    /// <summary>A process is writing it.</summary>
    Running,

    /// <summary>The file is there.</summary>
    Ready,

    /// <summary>The query matched no row: there is no file, and none will come.</summary>
    Empty,

    /// <summary>The export ended on an error, whose kind <see cref="StoredExport.Failure"/> tells.</summary>
    Failed,

    /// <summary>The process that was writing it stopped before the end.</summary>
    Interrupted,

    /// <summary>The file was there, and is no longer kept.</summary>
    Expired,
}

/// <summary>
/// What ended an export in error. A kind rather than a sentence: the agent and the person who opens the
/// address do not read the same words, and a message of SQL Server names objects neither should see.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExportFailure>))]
public enum ExportFailure
{
    /// <summary>The query ran longer than it may.</summary>
    Timeout,

    /// <summary>The database could not be reached, or refused the query.</summary>
    Database,

    /// <summary>The file could not be written.</summary>
    Storage,

    /// <summary>The files kept fill the space they are given, this one included.</summary>
    Space,

    /// <summary>Anything else: the log of the server says what.</summary>
    Unexpected,
}

/// <summary>
/// An export as the disk tells it. <paramref name="FileName"/> is the name the file is given to the
/// person under; <paramref name="FilePath"/> is where it lies, which nobody outside the server is told.
/// </summary>
public sealed record StoredExport(
    string Id, string FileName, DateTimeOffset StartedAt, ExportState State, long Rows, ExportFailure? Failure,
    DateTimeOffset? ExpiresAt, string FilePath);

/// <summary>
/// The exports a server publishes, and where each one stands. Everything is on disk, so that an export
/// is known to every process that reads the same root, and after a restart.
/// </summary>
/// <remarks>
/// One folder per export, named by its identifier. Two files tell its state, each written once and never
/// changed: <c>request.json</c> when it starts, <c>outcome.json</c> when it ends. Between the two, the
/// process that writes holds <c>running.lock</c> open. Windows closes it with the process, however it
/// dies, which is what tells an export still running from one interrupted: an identifier of process
/// would be given to another one day.
/// </remarks>
public sealed class ExportStore(string root, TimeSpan retention, TimeProvider? clock = null, long maxBytes = ExportStore.DefaultMaxBytes)
{
    /// <summary>How long a file is kept unless told otherwise: a link sent on a Friday opens after the weekend.</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(7);

    /// <summary>How much space the files may take unless told otherwise: 5 GB.</summary>
    public const long DefaultMaxBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// How long an export is remembered after its file is gone, or after it started when it has none: its
    /// link says what happened to it rather than that it never was.
    /// </summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(30);

    // How old a folder without a request must be to be nobody's: one just created is about to get its own.
    private static readonly TimeSpan Abandoned = TimeSpan.FromHours(1);

    // 128 bits: the address of a file is all that protects it from the other accounts of the machine.
    private const int IdBytes = 16;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Starts an export and returns the hand of the process that writes it. From here on
    /// <see cref="Find"/> knows it, in every process.
    /// </summary>
    /// <param name="fileName">The name the person receives the file under, extension included.</param>
    public ExportInProgress Begin(string fileName)
    {
        var id = RandomNumberGenerator.GetHexString(IdBytes * 2, lowercase: true);
        var folder = Path.Combine(root, id);
        Directory.CreateDirectory(folder);

        // Held before the request is written: an export that can be found is one that is held.
        var hold = new FileStream(
            Path.Combine(folder, ExportFiles.Lock), FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
        try
        {
            ExportFiles.WriteOnce(Path.Combine(folder, ExportFiles.Request), new ExportRequest(fileName, _clock.GetUtcNow()));
        }
        catch
        {
            hold.Dispose();
            throw;
        }

        return new ExportInProgress(id, folder, hold, retention, _clock);
    }

    /// <summary>
    /// The export of this identifier, or null when there is none. The identifier comes from an address
    /// anyone may type: only one this store could have given is looked up, so it never makes a path.
    /// </summary>
    public StoredExport? Find(string id)
    {
        if (!IsId(id))
            return null;

        var folder = Path.Combine(root, id);
        if (ExportFiles.Read<ExportRequest>(Path.Combine(folder, ExportFiles.Request)) is not { } request)
            return null;

        var outcomePath = Path.Combine(folder, ExportFiles.Outcome);
        var outcome = ExportFiles.Read<ExportOutcome>(outcomePath);
        if (outcome is null)
        {
            if (ExportFiles.IsHeld(Path.Combine(folder, ExportFiles.Lock)))
                return Tell(ExportState.Running);

            // Not held: it stopped, or it ended between the two readings. The outcome is written before
            // the hold is released, so reading it again tells which.
            outcome = ExportFiles.Read<ExportOutcome>(outcomePath);
            if (outcome is null)
                return Tell(ExportState.Interrupted);
        }

        if (outcome.Failure is not null)
            return Tell(ExportState.Failed);
        if (outcome.Rows == 0)
            return Tell(ExportState.Empty);

        return Tell(_clock.GetUtcNow() < outcome.ExpiresAt && File.Exists(Path.Combine(folder, ExportFiles.Data))
            ? ExportState.Ready
            : ExportState.Expired);

        StoredExport Tell(ExportState state) => new(
            id, request.FileName, request.StartedAt, state, outcome?.Rows ?? 0, outcome?.Failure, outcome?.ExpiresAt,
            Path.Combine(folder, ExportFiles.Data));
    }

    /// <summary>
    /// Whether a process answers for the files of this root under this public address. Known by a file it
    /// holds open, as for an export under way: Windows lets go of it with the process, however it dies, so
    /// that a file left behind says nothing.
    /// </summary>
    public bool IsServed(Uri publicUrl) => ExportFiles.IsHeld(ServingPath(publicUrl));

    /// <summary>
    /// Says that this process answers for the files of this root under this public address, until what is
    /// returned is disposed. Null when another process says so already, or is asking at this very moment.
    /// </summary>
    public IDisposable? TryServe(Uri publicUrl)
    {
        Directory.CreateDirectory(root);
        try
        {
            return new FileStream(ServingPath(publicUrl), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, bufferSize: 1);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Named after the public address: a server announcing another one is not told that its links are
    // answered, and gives none that the first would open.
    private string ServingPath(Uri publicUrl)
    {
        var address = SHA256.HashData(Encoding.UTF8.GetBytes(publicUrl.AbsoluteUri.TrimEnd('/')));
        return Path.Combine(root, $"serving-{Convert.ToHexStringLower(address.AsSpan(0, 8))}.lock");
    }

    /// <summary>
    /// The space left for files, in bytes; zero or less when there is none. A file never makes room for
    /// another: its link is given, and holds until the date it was given with.
    /// </summary>
    public long Room() => maxBytes - Folders()
        .SelectMany(DataFiles)
        .Sum(file => ExportFiles.Length(file));

    /// <summary>
    /// Removes the files past their date and what an interrupted export left, then the exports nobody
    /// needs to be told of any more. What a process is writing is left alone, and so is anything in the
    /// root this store did not name.
    /// </summary>
    /// <param name="onError">Told of a folder that could not be cleaned: the next sweep tries again.</param>
    public void Sweep(Action<string, Exception>? onError = null)
    {
        foreach (var folder in Folders())
        {
            try
            {
                Sweep(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(folder.Name, exception);
            }
        }
    }

    private void Sweep(DirectoryInfo folder)
    {
        var now = _clock.GetUtcNow();
        if (Find(folder.Name) is not { } export)
        {
            // Stopped before its request was written: no link was given to it.
            if (now - folder.CreationTimeUtc > Abandoned && !ExportFiles.IsHeld(Path.Combine(folder.FullName, ExportFiles.Lock)))
                folder.Delete(recursive: true);
            return;
        }

        if (export.State is ExportState.Running or ExportState.Ready)
            return;

        if (now - (export.ExpiresAt ?? export.StartedAt) > Remembered)
        {
            folder.Delete(recursive: true);
            return;
        }

        foreach (var file in DataFiles(folder))
            file.Delete();
    }

    // None when the folder went since it was listed: another process sweeps the same root. While it goes,
    // Windows refuses access to it and says that it is not there; refused and there, it is a fault.
    private static FileInfo[] DataFiles(DirectoryInfo folder)
    {
        try
        {
            return folder.GetFiles(ExportFiles.Data + "*");
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException
                                          || exception is UnauthorizedAccessException && !Directory.Exists(folder.FullName))
        {
            return [];
        }
    }

    private IEnumerable<DirectoryInfo> Folders()
    {
        var folder = new DirectoryInfo(root);
        return folder.Exists ? folder.GetDirectories().Where(export => IsId(export.Name)) : [];
    }

    private static bool IsId(string name) => name.Length == IdBytes * 2 && name.All(char.IsAsciiHexDigitLower);
}

/// <summary>
/// An export being written, by the process that holds it. It ends with <see cref="Complete"/> or
/// <see cref="Fail"/>, once; disposed without either, it reads as interrupted.
/// </summary>
public sealed class ExportInProgress : IDisposable
{
    private readonly string _folder;
    private readonly FileStream _hold;
    private readonly TimeSpan _retention;
    private readonly TimeProvider _clock;

    internal ExportInProgress(string id, string folder, FileStream hold, TimeSpan retention, TimeProvider clock)
    {
        Id = id;
        _folder = folder;
        _hold = hold;
        _retention = retention;
        _clock = clock;
    }

    /// <summary>What names the export in its address: 32 hexadecimal digits, drawn at random.</summary>
    public string Id { get; }

    /// <summary>Where the file is to be written.</summary>
    public string FilePath => Path.Combine(_folder, ExportFiles.Data);

    /// <summary>
    /// Ends the export on the rows it wrote; zero says that the query matched none and that there is no
    /// file. The file is kept from now, not from the start: a long export loses none of its days.
    /// </summary>
    public void Complete(long rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        if (rows > 0 && !File.Exists(FilePath))
            throw new InvalidOperationException("The export has rows and no file: write it to FilePath first.");

        End(rows, failure: null);
    }

    /// <summary>Ends the export on an error.</summary>
    public void Fail(ExportFailure failure) => End(rows: 0, failure);

    private void End(long rows, ExportFailure? failure)
    {
        ExportFiles.WriteOnce(
            Path.Combine(_folder, ExportFiles.Outcome),
            new ExportOutcome(rows, failure, rows > 0 ? _clock.GetUtcNow() + _retention : null));
        _hold.Dispose();
    }

    /// <summary>Lets go of the export.</summary>
    public void Dispose() => _hold.Dispose();
}

internal sealed record ExportRequest(string FileName, DateTimeOffset StartedAt);

// The expiry is written rather than computed: changing how long files are kept moves no link already given.
internal sealed record ExportOutcome(long Rows, ExportFailure? Failure, DateTimeOffset? ExpiresAt);

/// <summary>The files of one export, and how they are written and read by several processes at once.</summary>
internal static class ExportFiles
{
    // The name given to the person stays in the request: nothing the agent chose reaches the disk.
    public const string Data = "data.csv";
    public const string Request = "request.json";
    public const string Outcome = "outcome.json";
    public const string Lock = "running.lock";

    /// <summary>Writes the file whole or not at all, and never over another: a reader sees it complete.</summary>
    public static void WriteOnce<T>(string path, T content)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(content));
        File.Move(temporary, path);
    }

    /// <summary>Reads the file, or null when it is not there.</summary>
    public static T? Read<T>(string path) where T : class
    {
        try
        {
            // Shared for deletion, which a rename asks for: File.ReadAllBytes does not, and is refused when it
            // comes at the very moment the file takes its name.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The size of a file, or zero when it went since it was listed.</summary>
    public static long Length(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>Whether a process holds the lock. A lock left by a power cut is there, and held by nobody.</summary>
    public static bool IsHeld(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Refused rather than absent: open elsewhere, or being deleted by the process that closes it.
            return true;
        }
    }
}
