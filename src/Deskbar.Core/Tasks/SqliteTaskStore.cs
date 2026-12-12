using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace Deskbar.Core.Tasks;

// tasks.db, the task board as a SQLite database beside state.json (Deskbar task 3575eca8, "can we store it better,
// sqlite or something, speed it up as well?").
//
// WHY. tasks.json held the whole board and was written whole on every change. MEASURED on Petre's board (1339 tasks,
// 1226 of them closed, 12.4 MB): 26 saves in 3 minutes, each serializing the full board on the caller's thread, the UI
// thread, in 60 to 110 ms and with about 30 MB allocated, so the bar stalled every few seconds and the collector kept
// busy. The disk write was cheap (DeferredWrites already took it off the UI thread); the serialization was the cost.
//
// WHAT. One row per task: `tasks(id TEXT PRIMARY KEY, json TEXT)`, the json being exactly the task's entry in
// tasks.json (JsonTaskStore.RowOf), so every tolerant reader and every optional field of version 2 serves the database
// unchanged, and a field added later needs no change to the schema. A Save writes only the tasks that CHANGED since
// the last Save: TaskItem is immutable, so a task the change did not touch is the very same object as before, and a
// reference comparison against the last saved board (`saved`) finds the changed ones without serializing anything else.
// A typical change is one row of a few KB.
//
// THREADS. Save runs on its caller's thread and serializes only the changed tasks there, so the row is a snapshot of
// the task at the moment of the change (the same rule DeferredWrites has for files). The rows go into `pending`, newest
// per task, and one job (Drain) under the database's path is handed to `defer` (the app passes DeferredWrites.Enqueue),
// which runs it on the saves thread: the database is written off the UI thread, in turn with the other files, and the
// exits' Flush waits for it. With no `defer` (tests) the job runs at once.
//
// THE MOVE FROM tasks.json. The first Load of this build finds no imported database and loads tasks.json through
// JsonTaskStore (with its version 1 migration and its unreadable-file rescue), writes every task as a row and sets
// `PRAGMA user_version = 1` in the same transaction. user_version is the "imported" mark: a database without it (a
// crash between creating the file and the import's commit) is imported again, never read as an empty board. An import
// whose write failed (a full disk) is marked by the first Drain that succeeds, which writes every task, because
// `saved` stayed empty; until then the next start imports again.
//
// tasks.json STAYS, AS A SNAPSHOT. Every successful Load writes the board to tasks.json again, on the saves thread, so
// tasks.json is the board as of this start, and records the file's stamp (its length and write time) in the
// database's `meta` table. It is there for two cases: an older build put back by the updater reads it (and sees the
// board as of the last start), and a database that is corrupt is replaced from it (below).
//
// A tasks.json THAT CHANGED SINCE THE SNAPSHOT IS READ BACK (review of the first draft). When tasks.json's stamp is no
// longer the one recorded, something else wrote it: an older build put back by the updater, the installed release
// while a test build had already made tasks.db, or a hand edit. That file is then the newer truth, and it is imported
// OVER the rows (INSERT OR REPLACE), before any snapshot could write the stale database over it. Rows of tasks the file
// does not hold stay: tasks are closed, never deleted, so a task only in the database is one made after that file's
// snapshot, and keeping it loses nothing. Without this, the next snapshot would have replaced the newer file with the
// database's older board, and the one after that its previous copy too.
//
// ONLY A CORRUPT DATABASE IS SET ASIDE, like an unreadable tasks.json (JsonTaskStore's header): on SQLITE_CORRUPT or
// SQLITE_NOTADB the file and its -wal and -shm are moved aside as `.bak` (DurableFile.KeepAside) and the board is
// imported from the snapshot into a new database. Any other failure (a lock held by a scanner or a backup, a full
// disk, a busy timeout) fails the Load with nothing moved or changed, so the bar says so (TaskService.LoadProblem)
// instead of quietly showing the snapshot's older board; a failed Load leaves `saved` empty, so no Save deletes a row.
// When a corrupt file cannot be moved, nothing is imported into it either. A single row that does not read is skipped
// and traced, and stays in the database: a later Save never deletes a row it did not load, because `saved` never held it.
public sealed class SqliteTaskStore : ITaskStore
{
    public const string FileName = "tasks.db";

    // The rows' table and the import mark (see the header). Kept in one place so the schema is read in one look.
    const string Schema = "CREATE TABLE IF NOT EXISTS tasks (id TEXT PRIMARY KEY NOT NULL, json TEXT NOT NULL) WITHOUT ROWID; " +
        "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL) WITHOUT ROWID;";
    const int Imported = 1;
    // The meta key of tasks.json's stamp as the snapshot (or the import) left it (see the header).
    const string SnapshotStamp = "tasks.json stamp";

    // Words of a failed Load that moved nothing (see the header): FloatingBar.LoadProblemLine keys on them.
    public const string Untouched = "nothing was moved or changed";

    // SQLITE_CORRUPT and SQLITE_NOTADB: the two answers that mean the file itself is damaged.
    static readonly int[] Damaged = [11, 26];

    // More rows than this in one Save is worth a trace line: some board-wide change made every task a new object, and
    // the save cost what a tasks.json save did. Not an error, a pointer for the next measurement.
    const int ManyRows = 50;

    readonly string baseDirectory;
    readonly Action<string>? trace;
    readonly Action<string, Action> defer;
    // tasks.json: the import's source and the snapshot's target. Synchronous writes, because the snapshot already runs
    // on the saves thread.
    readonly JsonTaskStore json;
    readonly object gate = new();
    // The rows Save collected and Drain has not written yet: a task's json, or null to delete its row. Newest per task.
    readonly Dictionary<Guid, string?> pending = [];
    // The tasks as last loaded or saved, by id: what the next Save compares against. Touched only by Load and Save,
    // which run on the board's own thread.
    IReadOnlyDictionary<Guid, TaskItem> saved = new Dictionary<Guid, TaskItem>();
    // An import whose write failed: the next Drain sets the import mark (see the header). Under `gate`.
    bool unmarked;

    // `defer` runs a job off the caller's thread (DeferredWrites.Enqueue); null runs it at once. `trace` hears what goes
    // wrong without failing anything, and the one-time events (the import, a database kept aside).
    public SqliteTaskStore(string baseDirectory, Action<string>? trace = null, Action<string, Action>? defer = null)
    {
        this.baseDirectory = baseDirectory;
        this.trace = trace;
        this.defer = defer ?? ((_, job) => job());
        json = new JsonTaskStore(baseDirectory, trace);
    }

    // Which SQLite runs is NOT chosen here (see Deskbar.Core.csproj): the app initialises winsqlite3 at start (App.OnStartup,
    // SQLitePCL.Batteries_V2.Init), and anything else that opens the store references a SQLitePCLRaw bundle, which
    // Microsoft.Data.Sqlite finds by reflection when its first connection opens.

    string DbPath => Path.Combine(baseDirectory, FileName);

    // Pooled, so the saves thread's connection is opened once and kept. WAL so a row's commit appends to the log
    // instead of rewriting pages in place; synchronous FULL so a commit is on the disk when it returns, as DurableFile's
    // flush made tasks.json.
    SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        try
        {
            connection.Open();
            // The first statement is where a file that is no database fails (SQLITE_NOTADB), not Open itself.
            Execute(connection, $"PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; {Schema}");
            return connection;
        }
        catch
        {
            // The caller's `using` never got the connection, so it is closed here, or its handle would keep the file
            // open and KeepDatabaseAside could not move it.
            connection.Dispose();
            throw;
        }
    }

    static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // What a database holds: whether it is marked imported, its readable rows, and tasks.json's recorded stamp.
    sealed record Stored(bool Imported, IReadOnlyList<TaskItem> Tasks, Maybe<string> Stamp);

    string JsonPath => Path.Combine(baseDirectory, "tasks.json");

    // The file's length and write time, or None when there is no file: enough to tell that someone else wrote it.
    static Maybe<string> StampOf(string path) =>
        File.Exists(path) ? Maybe.From($"{new FileInfo(path).Length}:{File.GetLastWriteTimeUtc(path).Ticks}") : Maybe<string>.None;

    public Result<TaskBoard> Load()
    {
        Directory.CreateDirectory(baseDirectory);
        if (!File.Exists(DbPath)) return Import([]);
        var read = Result.Try(ReadDatabase, e => e);
        if (read.IsFailure)
        {
            var reason = $"{FileName} could not be read ({read.Error.Message})";
            if (read.Error is not SqliteException { SqliteErrorCode: var code } || !Damaged.Contains(code))
                return Result.Failure<TaskBoard>($"{reason}; {Untouched}");
            var aside = KeepDatabaseAside();
            if (aside.IsFailure) return Result.Failure<TaskBoard>($"{reason}; {aside.Error}");
            trace?.Invoke($"tasks: {reason}; {aside.Value}; importing the snapshot in tasks.json");
            return Import([]);
        }

        var stored = read.Value;
        if (!stored.Imported) return Import(stored.Tasks);
        var stamp = StampOf(JsonPath);
        if (stored.Stamp.HasValue && stamp.HasValue && stamp.Value != stored.Stamp.Value)
        {
            trace?.Invoke($"tasks: tasks.json was written by something else since the last snapshot; importing it over {FileName}");
            return Import(stored.Tasks);
        }

        return Loaded(stored.Tasks);
    }

    // The database's mark, rows and stamp. Throws when the database itself cannot be opened or read; a single row that
    // does not read is skipped (see the header).
    Stored ReadDatabase()
    {
        using var connection = Open();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        var imported = Convert.ToInt32(version.ExecuteScalar()) >= Imported;
        using var meta = connection.CreateCommand();
        meta.CommandText = "SELECT value FROM meta WHERE key = $key;";
        meta.Parameters.AddWithValue("$key", SnapshotStamp);
        var stamp = meta.ExecuteScalar() is string value ? Maybe.From(value) : Maybe<string>.None;
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id, json FROM tasks;";
        using var reader = select.ExecuteReader();
        var rows = new List<(string Id, string Json)>();
        while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
        return new Stored(imported, rows
            .Select(row => Result.Try(() => JsonTaskStore.TaskOfRow(row.Json), e => e.Message)
                .TapError(error => trace?.Invoke($"tasks: skipped the row of {row.Id} in {FileName}, it does not read: {error}")))
            .Where(task => task.IsSuccess)
            .Select(task => task.Value)
            .ToArray(), stamp);
    }

    // tasks.json becomes the database's rows in one transaction with the import mark and the file's stamp: at the first
    // start of this build, after a corrupt database was set aside, or when tasks.json changed since the snapshot (see the
    // header). `kept` are the rows already in the database; the file's tasks replace theirs, the others stay on the
    // board. A tasks.json that cannot be read fails the Load as it always did (JsonTaskStore has moved it aside).
    Result<TaskBoard> Import(IReadOnlyList<TaskItem> kept) =>
        json.Load().Bind(board =>
        {
            var stamp = StampOf(JsonPath);
            var written = Result.Try(() => WriteRows(board.Tasks.Select(t => (t.Id, (string?)JsonTaskStore.RowOf(t))).ToArray(),
                markImported: true, stamp: stamp), e => e.Message);
            trace?.Invoke(written.IsSuccess
                ? $"tasks: imported {board.Tasks.Count} tasks from tasks.json into {FileName}"
                : $"tasks: could not import tasks.json into {FileName}: {written.Error}");
            // A failed import leaves `saved` empty, so the first Save writes every task, and that Drain sets the mark.
            lock (gate) unmarked = written.IsFailure;
            var fromFile = board.Tasks.Select(t => t.Id).ToHashSet();
            return Loaded([.. board.Tasks, .. kept.Where(t => !fromFile.Contains(t.Id))], remember: written.IsSuccess);
        });

    // The board as JsonTaskStore loads one (JsonTaskStore.Loaded). `saved` keeps the tasks as READ, so a task the load
    // changed (a folded note, a marked move) differs from its row and the first Save writes it. The snapshot is written
    // after an import too, although tasks.json already holds that board: the write is what keeps a version 1 file as
    // tasks.json.v1 (JsonTaskStore.KeepVersion1), the migration's promise. The snapshot's stamp goes into the database
    // right after it, on the same thread.
    Result<TaskBoard> Loaded(IReadOnlyList<TaskItem> tasks, bool remember = true)
    {
        lock (gate) pending.Clear();
        saved = remember ? tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First()) : new Dictionary<Guid, TaskItem>();
        var board = JsonTaskStore.Loaded(tasks);
        defer(SnapshotKey, () => json.Save(board)
            .Bind(() => Result.Try(() => WriteRows([], markImported: false, stamp: StampOf(JsonPath)), e => e.Message))
            .TapError(error => trace?.Invoke($"tasks: snapshot not written: {error}")));
        return board;
    }

    string SnapshotKey => DbPath + "#snapshot";

    // Writes only the tasks that differ from the last saved board, plus a delete for each task that is gone (see the
    // header). Serializes on the caller's thread, writes on the saves thread.
    public Result Save(TaskBoard board) =>
        Result.Try(() =>
        {
            var now = board.Tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
            var changed = now.Values
                .Where(t => !saved.TryGetValue(t.Id, out var before) || !ReferenceEquals(before, t))
                .Select(t => (t.Id, Json: (string?)JsonTaskStore.RowOf(t)))
                .ToArray();
            var gone = saved.Keys.Where(id => !now.ContainsKey(id)).Select(id => (Id: id, Json: (string?)null)).ToArray();
            // Only after every changed task serialized: a task that throws leaves `saved` as it was, so the next Save
            // tries all of them again.
            saved = now;
            if (changed.Length + gone.Length == 0) return;
            if (changed.Length > ManyRows) trace?.Invoke($"tasks: one save rewrote {changed.Length} of {now.Count} tasks");
            lock (gate) changed.Concat(gone).ToList().ForEach(row => pending[row.Id] = row.Json);
            defer(DbPath, Drain);
        }, e => $"Could not save the tasks to {DbPath}: {e.Message}");

    // On the saves thread: writes everything pending in one transaction. A failure puts the rows back (unless a newer
    // one arrived meanwhile) and rethrows, so DeferredWrites traces it and the next Save's job tries them again.
    void Drain()
    {
        KeyValuePair<Guid, string?>[] batch;
        bool mark;
        lock (gate)
        {
            batch = [.. pending];
            pending.Clear();
            mark = unmarked;
        }

        if (batch.Length == 0) return;
        try
        {
            WriteRows(batch.Select(row => (row.Key, row.Value)).ToArray(), markImported: mark);
            if (mark) lock (gate) unmarked = false;
        }
        catch
        {
            lock (gate) batch.Where(row => !pending.ContainsKey(row.Key)).ToList().ForEach(row => pending[row.Key] = row.Value);
            throw;
        }
    }

    // One transaction: a row per task with json, a delete per task without, the import mark if asked, and tasks.json's
    // stamp if given. INSERT OR REPLACE rather than an upsert clause, which needs SQLite 3.24, newer than some Windows
    // 10 builds' winsqlite3.
    void WriteRows(IReadOnlyList<(Guid Id, string? Json)> rows, bool markImported, Maybe<string> stamp = default)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = "INSERT OR REPLACE INTO tasks (id, json) VALUES ($id, $json);";
        var upsertId = upsert.Parameters.Add("$id", SqliteType.Text);
        var upsertJson = upsert.Parameters.Add("$json", SqliteType.Text);
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM tasks WHERE id = $id;";
        var deleteId = delete.Parameters.Add("$id", SqliteType.Text);
        rows.ToList().ForEach(row =>
        {
            if (row.Json is null)
            {
                deleteId.Value = Key(row.Id);
                delete.ExecuteNonQuery();
                return;
            }

            upsertId.Value = Key(row.Id);
            upsertJson.Value = row.Json;
            upsert.ExecuteNonQuery();
        });
        if (markImported) Execute(connection, $"PRAGMA user_version = {Imported};", transaction);
        if (stamp.HasValue)
        {
            using var meta = connection.CreateCommand();
            meta.Transaction = transaction;
            meta.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value);";
            meta.Parameters.AddWithValue("$key", SnapshotStamp);
            meta.Parameters.AddWithValue("$value", stamp.Value);
            meta.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    static string Key(Guid id) => id.ToString("D");

    // Moves the corrupt database and its WAL files out of the way (see the header), or fails without importing when a
    // move fails: a new database must not be made beside a file that is still there, or beside the old one's WAL, which
    // SQLite could replay into it. The pools are cleared first, or a pooled connection would keep the file open and the
    // move would fail.
    Result<string> KeepDatabaseAside()
    {
        SqliteConnection.ClearAllPools();
        var moved = new[] { DbPath, DbPath + "-wal", DbPath + "-shm" }.Where(File.Exists)
            .Select(file => (File: file, Said: DurableFile.KeepAside(file)))
            .ToArray();
        var said = string.Join("; ", moved.Select(m => m.Said));
        return moved.Any(m => File.Exists(m.File)) ? Result.Failure<string>(said) : Result.Success(said);
    }
}
