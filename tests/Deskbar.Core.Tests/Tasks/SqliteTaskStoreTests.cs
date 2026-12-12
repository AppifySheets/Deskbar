using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// tasks.db through SqliteTaskStore (Deskbar task 3575eca8): the round trip, the one-time import of tasks.json, that a
// save writes only the tasks that changed, and the rescue of an unreadable database or row. Each test works in its own
// fresh temp directory and removes it afterwards. No `defer` is passed, so every write happens inside the call.
public sealed class SqliteTaskStoreTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-tasksdb-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        // A pooled connection keeps the database open, and the directory could not be deleted.
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    string DbPath => Path.Combine(dir, SqliteTaskStore.FileName);

    static TaskItem Note(string title) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None, T0, T0, T0, [], []);

    static TaskBoard Sample() =>
        new([
            Note("Call the bank"),
            Note("Write the spec") with { Status = TaskStatus.Closed },
            Note("Tasks redesign") with
            {
                Status = TaskStatus.WaitingOnYou,
                Question = "OK to merge?",
                Comments = [new TaskComment(Guid.NewGuid(), "s2", T0.AddMinutes(4), "The **detail**")],
            },
        ]);

    // A store over a fresh directory, loaded, so it has a database and remembers an empty board.
    SqliteTaskStore Fresh()
    {
        var store = new SqliteTaskStore(dir);
        Assert.True(store.Load().IsSuccess);
        return store;
    }

    // The row of one task straight from the database, or null when there is none.
    string? Row(Guid id)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM tasks WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return command.ExecuteScalar() as string;
    }

    void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void A_board_round_trips_through_a_new_store()
    {
        var board = Sample();
        Assert.True(Fresh().Save(board).IsSuccess);

        var loaded = new SqliteTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(board.Tasks.Select(t => t.Id).Order(), loaded.Value.Tasks.Select(t => t.Id).Order());
        var waiting = loaded.Value.Tasks.Single(t => t.Status == TaskStatus.WaitingOnYou);
        Assert.Equal("OK to merge?", waiting.Question.GetValueOrDefault(""));
        Assert.Equal("The **detail**", Assert.Single(waiting.Comments).Markdown);
    }

    [Fact]
    public void The_first_load_imports_tasks_json_and_the_second_reads_the_database()
    {
        var board = Sample();
        Assert.True(new JsonTaskStore(dir).Save(board).IsSuccess);

        var imported = new SqliteTaskStore(dir).Load();

        Assert.True(imported.IsSuccess);
        Assert.Equal(3, imported.Value.Tasks.Count);
        Assert.True(File.Exists(DbPath));
        Assert.NotNull(Row(board.Tasks[0].Id));

        // Even a tasks.json emptied behind the store's back takes no task away: it is read back over the rows, and the
        // rows it does not hold stay.
        Assert.True(new JsonTaskStore(dir).Save(TaskBoard.Empty).IsSuccess);
        var again = new SqliteTaskStore(dir).Load();
        Assert.Equal(3, again.Value.Tasks.Count);
    }

    [Fact]
    public void A_tasks_json_written_by_something_else_since_the_snapshot_wins_over_the_rows()
    {
        var store = Fresh();
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        // An older build (or the installed release beside a test build) changes a task in tasks.json; this store makes a
        // task that file never saw.
        var older = new TaskBoard(board.Tasks.Select(t => t.Id == board.Tasks[0].Id ? t with { StatusLine = "set by the older build" } : t).ToArray());
        Assert.True(new JsonTaskStore(dir).Save(older).IsSuccess);
        var later = Note("Made after the snapshot");
        Assert.True(store.Save(new TaskBoard([.. board.Tasks, later])).IsSuccess);

        var loaded = new SqliteTaskStore(dir, output.WriteLine).Load().Value;

        Assert.Equal("set by the older build", loaded.Tasks.Single(t => t.Id == board.Tasks[0].Id).StatusLine);
        Assert.Contains(loaded.Tasks, t => t.Id == later.Id);
        Assert.Contains("set by the older build", Row(board.Tasks[0].Id));
        // The snapshot it wrote is now the stamp, so the next start reads the database again.
        Assert.Equal(4, new SqliteTaskStore(dir).Load().Value.Tasks.Count);
    }

    [WindowsFact]
    public void A_database_that_cannot_be_opened_fails_the_load_and_is_left_alone()
    {
        Assert.True(Fresh().Save(Sample()).IsSuccess);
        SqliteConnection.ClearAllPools();

        Result<TaskBoard> loaded;
        // Held the way a backup or a scanner can hold it: no sharing at all.
        using (new FileStream(DbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            loaded = new SqliteTaskStore(dir, output.WriteLine).Load();

        Assert.True(loaded.IsFailure);
        Assert.Contains(SqliteTaskStore.Untouched, loaded.Error);
        Assert.Empty(Directory.GetFiles(dir, "*.bak"));
        Assert.Equal(3, new SqliteTaskStore(dir).Load().Value.Tasks.Count);
    }

    [Fact]
    public void A_load_writes_the_board_to_tasks_json_as_the_snapshot()
    {
        Assert.True(Fresh().Save(Sample()).IsSuccess);

        Assert.True(new SqliteTaskStore(dir).Load().IsSuccess);

        var snapshot = new JsonTaskStore(dir).Load();
        Assert.True(snapshot.IsSuccess);
        Assert.Equal(3, snapshot.Value.Tasks.Count);
    }

    [Fact]
    public void A_save_writes_only_the_tasks_that_changed()
    {
        var store = Fresh();
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        var untouched = board.Tasks[0];
        var touched = board.Tasks[2];
        // A row the next save must leave alone: rewritten here behind the store's back, so a save that rewrote every row
        // would put the real json back.
        Sql($"UPDATE tasks SET json = 'marker' WHERE id = '{untouched.Id:D}';");

        var next = new TaskBoard(board.Tasks.Select(t => t.Id == touched.Id ? t with { StatusLine = "rebasing" } : t).ToArray());
        Assert.True(store.Save(next).IsSuccess);

        Assert.Equal("marker", Row(untouched.Id));
        Assert.Contains("rebasing", Row(touched.Id));
    }

    [Fact]
    public void A_task_gone_from_the_board_loses_its_row()
    {
        var store = Fresh();
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        var gone = board.Tasks[1];

        Assert.True(store.Save(new TaskBoard(board.Tasks.Where(t => t.Id != gone.Id).ToArray())).IsSuccess);

        Assert.Null(Row(gone.Id));
        Assert.Equal(2, new SqliteTaskStore(dir).Load().Value.Tasks.Count);
    }

    [Fact]
    public void A_row_that_does_not_read_is_skipped_and_kept()
    {
        var store = Fresh();
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        var broken = board.Tasks[0];
        Sql($"UPDATE tasks SET json = '{{not json' WHERE id = '{broken.Id:D}';");

        var reloaded = new SqliteTaskStore(dir);
        var loaded = reloaded.Load();
        Assert.True(loaded.IsSuccess);
        Assert.Equal(2, loaded.Value.Tasks.Count);

        // A later save of the board without it does not delete the row: the store never loaded it.
        Assert.True(reloaded.Save(new TaskBoard(loaded.Value.Tasks.Select(t => t with { StatusLine = "x" }).ToArray())).IsSuccess);
        Assert.Equal("{not json", Row(broken.Id));
    }

    [Fact]
    public void An_unreadable_database_is_kept_aside_and_the_board_comes_back_from_the_snapshot()
    {
        Assert.True(Fresh().Save(Sample()).IsSuccess);
        // The load writes the snapshot; then the database is destroyed.
        Assert.True(new SqliteTaskStore(dir).Load().IsSuccess);
        SqliteConnection.ClearAllPools();
        File.WriteAllText(DbPath, "this is not a database, it only has the name of one");
        File.Delete(DbPath + "-wal");
        File.Delete(DbPath + "-shm");

        var loaded = new SqliteTaskStore(dir, output.WriteLine).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(3, loaded.Value.Tasks.Count);
        Assert.Single(Directory.GetFiles(dir, SqliteTaskStore.FileName + ".*.bak"));
    }

    [Fact]
    public void A_database_without_the_import_mark_is_imported_again()
    {
        Assert.True(new JsonTaskStore(dir).Save(Sample()).IsSuccess);
        // A crash between creating the database and the import's commit leaves the table and no mark.
        Directory.CreateDirectory(dir);
        Sql("CREATE TABLE tasks (id TEXT PRIMARY KEY NOT NULL, json TEXT NOT NULL) WITHOUT ROWID;");

        var loaded = new SqliteTaskStore(dir).Load();

        Assert.Equal(3, loaded.Value.Tasks.Count);
    }

    [Fact]
    public void Deferred_rows_are_written_when_the_job_runs()
    {
        var jobs = new List<Action>();
        var store = new SqliteTaskStore(dir, defer: (_, job) => jobs.Add(job));
        Assert.True(store.Load().IsSuccess);
        jobs.ForEach(job => job());
        jobs.Clear();
        var board = Sample();

        Assert.True(store.Save(board).IsSuccess);
        Assert.Null(Row(board.Tasks[0].Id));
        jobs.ForEach(job => job());

        Assert.NotNull(Row(board.Tasks[0].Id));
    }
}
