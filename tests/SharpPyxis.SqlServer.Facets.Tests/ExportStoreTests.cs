namespace SharpPyxis.SqlServer.Facets.Tests;

/// <summary>
/// An export is known by its identifier from the moment it starts, to any store on the same root: a
/// second store stands here for another process, or for the same one restarted.
/// </summary>
public sealed class ExportStoreTests : IDisposable
{
    private const string FileName = "2026-12-22_11-30_Sales by month.csv";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "SharpPyxis.SqlServer.Facets.Tests", $"store-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 22, 11, 30, 0, TimeSpan.Zero));

    [Fact]
    public void An_export_is_running_for_every_process_until_it_ends()
    {
        using var export = Store().Begin(FileName);

        var seen = Store().Find(export.Id);

        Assert.NotNull(seen);
        Assert.Equal(ExportState.Running, seen.State);
        Assert.Equal(FileName, seen.FileName);
        Assert.Equal(_clock.GetUtcNow(), seen.StartedAt);
        Assert.Null(seen.ExpiresAt);
    }

    [Fact]
    public void A_finished_export_is_ready_and_kept_from_its_end()
    {
        using var export = Store().Begin(FileName);
        File.WriteAllText(export.FilePath, "month\r\n2026-01\r\n");
        _clock.Advance(TimeSpan.FromMinutes(9));
        export.Complete(1);

        var seen = Store().Find(export.Id)!;

        Assert.Equal(ExportState.Ready, seen.State);
        Assert.Equal(1, seen.Rows);
        Assert.Equal(_clock.GetUtcNow() + ExportStore.DefaultRetention, seen.ExpiresAt);
        Assert.Equal("month\r\n2026-01\r\n", File.ReadAllText(seen.FilePath));
    }

    [Fact]
    public void A_file_expires_with_its_time_and_an_export_without_its_file_is_expired_too()
    {
        using var export = Store().Begin(FileName);
        File.WriteAllText(export.FilePath, "month\r\n");
        export.Complete(1);

        _clock.Advance(ExportStore.DefaultRetention - TimeSpan.FromSeconds(1));
        Assert.Equal(ExportState.Ready, Store().Find(export.Id)!.State);

        // A shorter retention moves no link already given.
        Assert.Equal(ExportState.Ready, new ExportStore(_root, TimeSpan.FromHours(1), _clock).Find(export.Id)!.State);

        File.Move(export.FilePath, export.FilePath + ".away");
        Assert.Equal(ExportState.Expired, Store().Find(export.Id)!.State);
        File.Move(export.FilePath + ".away", export.FilePath);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ExportState.Expired, Store().Find(export.Id)!.State);
    }

    [Fact]
    public void An_export_without_rows_is_empty_and_one_in_error_says_why()
    {
        using var empty = Store().Begin(FileName);
        empty.Complete(0);
        using var failed = Store().Begin(FileName);
        failed.Fail(ExportFailure.Timeout);

        Assert.Equal(ExportState.Empty, Store().Find(empty.Id)!.State);
        var seen = Store().Find(failed.Id)!;
        Assert.Equal(ExportState.Failed, seen.State);
        Assert.Equal(ExportFailure.Timeout, seen.Failure);
        Assert.Null(seen.ExpiresAt);
    }

    [Fact]
    public void An_export_let_go_before_its_end_is_interrupted()
    {
        var export = Store().Begin(FileName);
        File.WriteAllText(export.FilePath + ".partial", "month\r\n");
        export.Dispose();

        Assert.Equal(ExportState.Interrupted, Store().Find(export.Id)!.State);
    }

    [Fact]
    public void A_lock_nobody_holds_is_an_interrupted_export()
    {
        // What a power cut leaves: the lock on the disk, and no process behind it.
        var export = Store().Begin(FileName);
        export.Dispose();
        File.WriteAllText(Path.Combine(_root, export.Id, "running.lock"), string.Empty);

        Assert.Equal(ExportState.Interrupted, Store().Find(export.Id)!.State);
    }

    [Fact]
    public void An_export_ends_once_and_not_on_rows_without_a_file()
    {
        using var export = Store().Begin(FileName);

        Assert.Throws<InvalidOperationException>(() => export.Complete(3));
        Assert.Equal(ExportState.Running, Store().Find(export.Id)!.State);

        export.Fail(ExportFailure.Database);
        Assert.Throws<IOException>(() => export.Fail(ExportFailure.Storage));
        Assert.Equal(ExportFailure.Database, Store().Find(export.Id)!.Failure);
    }

    [Fact]
    public void Two_exports_of_the_same_name_are_two_exports()
    {
        using var first = Store().Begin(FileName);
        using var second = Store().Begin(FileName);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Matches("^[0-9a-f]{32}$", first.Id);
        Assert.NotEqual(first.FilePath, second.FilePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData(@"..\..\0123456789abcdef0123456789")]
    public void An_identifier_never_given_finds_nothing(string id)
    {
        Assert.Null(Store().Find(id));
    }

    [Fact]
    public async Task The_room_left_is_told_while_another_process_removes_exports()
    {
        using var kept = Store().Begin(FileName);
        File.WriteAllText(kept.FilePath, "0123456789");

        var removing = Task.Run(() =>
        {
            for (var i = 0; i < 300; i++)
            {
                using (var export = Store().Begin(FileName))
                    export.Complete(0);
                _clock.Advance(ExportStore.Remembered + TimeSpan.FromDays(1));
                Store().Sweep();
            }
        }, TestContext.Current.CancellationToken);

        while (!removing.IsCompleted)
            Assert.Equal(ExportStore.DefaultMaxBytes - 10, Store().Room());
        await removing;
    }

    [Fact]
    public void An_identifier_is_taken_as_it_was_given()
    {
        using var export = Store().Begin(FileName);

        // Windows would open the folder whatever the case: one export has one address.
        Assert.Null(Store().Find(export.Id.ToUpperInvariant()));
        Assert.Null(Store().Find(export.Id[..31] + "G"));
    }

    [Fact]
    public async Task Reading_while_an_export_ends_never_says_it_was_interrupted()
    {
        for (var i = 0; i < 200; i++)
        {
            using var export = Store().Begin(FileName);
            await File.WriteAllTextAsync(export.FilePath, "month\r\n", TestContext.Current.CancellationToken);

            var ending = Task.Run(() => export.Complete(1), TestContext.Current.CancellationToken);
            ExportState state;
            do
            {
                state = Store().Find(export.Id)!.State;
                Assert.True(state is ExportState.Running or ExportState.Ready, $"Read as {state}.");
            }
            while (state != ExportState.Ready);
            await ending;
        }
    }

    [Fact]
    public void A_sweep_removes_a_file_past_its_date_and_remembers_the_export_a_while()
    {
        var kept = Finished();
        _clock.Advance(TimeSpan.FromDays(1));
        var later = Finished();
        _clock.Advance(ExportStore.DefaultRetention - TimeSpan.FromHours(1));

        Store().Sweep();

        Assert.False(File.Exists(Store().Find(kept)!.FilePath));
        Assert.Equal(ExportState.Expired, Store().Find(kept)!.State);
        Assert.Equal(ExportState.Ready, Store().Find(later)!.State);

        _clock.Advance(ExportStore.Remembered);
        Store().Sweep();
        Assert.Null(Store().Find(kept));
        Assert.False(Directory.Exists(Path.Combine(_root, kept)));
        Assert.Equal(ExportState.Expired, Store().Find(later)!.State);
    }

    [Fact]
    public void A_sweep_leaves_what_is_being_written_and_takes_what_an_interrupted_export_left()
    {
        using var running = Store().Begin(FileName);
        File.WriteAllText(running.FilePath + ".partial", "month\r\n");
        var interrupted = Store().Begin(FileName);
        File.WriteAllText(interrupted.FilePath + ".partial", "month\r\n");
        interrupted.Dispose();

        // However long it takes: only the lock tells whether someone is writing.
        _clock.Advance(TimeSpan.FromDays(60));
        Store().Sweep();
        Assert.True(File.Exists(running.FilePath + ".partial"));
        Assert.Equal(ExportState.Running, Store().Find(running.Id)!.State);
        Assert.Null(Store().Find(interrupted.Id));

        var recent = Store().Begin(FileName);
        File.WriteAllText(recent.FilePath + ".partial", "month\r\n");
        recent.Dispose();
        Store().Sweep();
        Assert.False(File.Exists(recent.FilePath + ".partial"));
        Assert.Equal(ExportState.Interrupted, Store().Find(recent.Id)!.State);
    }

    [Fact]
    public void A_sweep_touches_nothing_this_store_did_not_name()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Customers"));
        File.WriteAllText(Path.Combine(_root, "Customers", "data.csv"), "x");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "x");
        var starting = Directory.CreateDirectory(Path.Combine(_root, new string('a', 32)));
        var abandoned = Directory.CreateDirectory(Path.Combine(_root, new string('b', 32)));
        starting.CreationTimeUtc = _clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        abandoned.CreationTimeUtc = _clock.GetUtcNow().UtcDateTime.AddHours(-2);

        Store().Sweep();

        Assert.True(File.Exists(Path.Combine(_root, "Customers", "data.csv")));
        Assert.True(File.Exists(Path.Combine(_root, "notes.txt")));
        Assert.True(Directory.Exists(starting.FullName));
        Assert.False(Directory.Exists(abandoned.FullName));
        new ExportStore(Path.Combine(_root, "none"), ExportStore.DefaultRetention, _clock).Sweep();
    }

    [Fact]
    public void A_file_being_downloaded_is_removed_and_the_download_goes_on()
    {
        var id = Finished();
        using var download = new FileStream(Store().Find(id)!.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        _clock.Advance(ExportStore.DefaultRetention);

        Store().Sweep((_, exception) => Assert.Fail(exception.Message));

        Assert.Equal(ExportState.Expired, Store().Find(id)!.State);
        Assert.Equal("month\r\n", new StreamReader(download).ReadToEnd());
    }

    [Fact]
    public void The_room_left_counts_every_file_finished_or_not()
    {
        var store = new ExportStore(_root, ExportStore.DefaultRetention, _clock, maxBytes: 20);
        Assert.Equal(20, store.Room());

        Finished();
        Assert.Equal(13, store.Room());
        using var running = store.Begin(FileName);
        File.WriteAllText(running.FilePath + ".partial", new string('x', 15));
        Assert.Equal(-2, store.Room());
    }

    // One row of seven bytes.
    private string Finished()
    {
        using var export = Store().Begin(FileName);
        File.WriteAllText(export.FilePath, "month\r\n");
        export.Complete(1);
        return export.Id;
    }

    private ExportStore Store() => new(_root, ExportStore.DefaultRetention, _clock);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
