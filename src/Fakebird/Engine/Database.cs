using System.Collections.Concurrent;
using Fakebird.Types;

namespace Fakebird.Engine;

/// <summary>
/// An in-memory database: catalog + data. All access must hold <see cref="Sync"/>, taken with <see cref="Lock"/>: a
/// running statement hands it over to the connections waiting for it (<see cref="YieldIfContended"/>).
/// </summary>
public sealed partial class Database
{
    public string Name { get; internal set; }
    public readonly object Sync = new();

    internal readonly Dictionary<string, Table> Tables = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, View> Views = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Sequence> Sequences = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Domain> Domains = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Procedure> Procedures = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Function> Functions = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Trigger> Triggers = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, ExceptionDef> Exceptions = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Index> Indexes = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Constraint> Constraints = new(StringComparer.Ordinal);

    internal int SchemaVersion;
    internal long NextTransactionId = 1;
    internal long CommitSeq;
    internal readonly List<Transaction> ActiveTransactions = new();
    internal int NextAttachmentId = 1;
    /// <summary>The statements clients prepared over the wire, for MON$STATEMENTS.</summary>
    internal readonly HashSet<MonitoredStatement> Statements = new();
    internal long NextStatementId = 1;
    /// <summary>System name generators (Firebird's RDB$CONSTRAINT_NAME, RDB$INDEX_NAME, RDB$GENERATOR_NAME).</summary>
    internal int ConstraintNameCounter, IndexNameCounter, GeneratorNameCounter, CheckTriggerCounter;
    internal int ExceptionCounter;
    /// <summary>Statements running, of every attachment (an attachment's own: <see cref="Attachment.ExecDepth"/>).</summary>
    internal int ExecDepth;
    /// <summary>Transactions waiting (<see cref="Transaction.WaitFor"/>) for another to end: only then does ending
    /// one wake the waiters.</summary>
    internal int Waiters;

    internal void WakeWaiters()
    {
        if (Waiters > 0) Monitor.PulseAll(Sync);
    }

    /// <summary>Threads waiting to take <see cref="Sync"/> through <see cref="Lock"/>, and those handing it over.</summary>
    int _contenders;
    /// <summary>Statements handing <see cref="Sync"/> over (<see cref="YieldIfContended"/>), waiting to take it back.</summary>
    int _yielders;
    /// <summary>Turns at <see cref="Sync"/>: a thread took it with <see cref="Lock"/>, or took it back after handing it
    /// over. A handover ends when another thread has had a turn.</summary>
    long _turns;

    /// <summary>Takes <see cref="Sync"/> (<c>using (db.Lock())</c>), counted so a running statement hands it over.</summary>
    public LockScope Lock()
    {
        Interlocked.Increment(ref _contenders);
        Monitor.Enter(Sync);
        Interlocked.Decrement(ref _contenders);
        _turns++;
        return new LockScope(this);
    }

    public readonly struct LockScope(Database db) : IDisposable
    {
        public void Dispose()
        {
            // a statement that handed the database over takes it back as soon as it is free
            if (db._yielders > 0) Monitor.PulseAll(db.Sync);
            Monitor.Exit(db.Sync);
        }
    }

    /// <summary>
    /// Called by a running statement at the points where it can be cancelled: when another thread waits for the
    /// database, the statement lets it in (a query, a commit, an attach of another connection) and goes on after it,
    /// as on a real server, where one long statement does not hold up the other connections; two long statements
    /// take turns. Everything a statement keeps across this point stays valid: scans read the row list they started
    /// with, index lookups a copy of the slots, commits keep the row versions a running statement reads
    /// (<see cref="HasReaderOtherThan"/>), dead rows are not compacted while a statement runs, and DDL is refused
    /// while a statement of another attachment runs (<see cref="Ddl.Execute"/>).
    /// </summary>
    internal void YieldIfContended()
    {
        if (Volatile.Read(ref _contenders) == 0) return;
        var turns = _turns;
        // another statement waiting for its turn back gets it now
        if (_yielders > 0) Monitor.PulseAll(Sync);
        // counted as a contender, so a statement that took over hands the database back the same way
        Interlocked.Increment(ref _contenders);
        _yielders++;
        try
        {
            // Monitor.Wait releases the lock however deeply it is held; the thread that takes it pulses this one
            // when it lets go (LockScope.Dispose, or its own handover). The timeout only bounds a missed pulse.
            for (var i = 0; _turns == turns && i < 50; i++) Monitor.Wait(Sync, 20);
        }
        finally
        {
            _yielders--;
            Interlocked.Decrement(ref _contenders);
            // a turn of its own: another statement handing the database over to this one waits for it
            _turns++;
        }
    }

    /// <summary>
    /// Table definitions, constraints, domains and views are still <see cref="Origin"/>'s objects
    /// (<see cref="FromSnapshot"/>): <see cref="EnsureCatalogOwned"/> copies them before DDL changes any.
    /// </summary>
    bool _catalogShared;
    internal readonly Dictionary<string, object> PlanCache = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, Exec.TableRuntime> Runtimes = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, string> GlobalContext = new(StringComparer.Ordinal);
    /// <summary>
    /// Rows of the virtual RDB$ relations, computed on the first scan. They come only from the catalog, so a clone
    /// shares its snapshot's until DDL (lookups such as "does this column exist" scan RDB$RELATION_FIELDS).
    /// </summary>
    ConcurrentDictionary<string, List<Value[]>> _virtualRows = new(StringComparer.Ordinal);
    /// <summary>Session time zone of new attachments (Firebird's DefaultTimeZone); null is the system's zone.</summary>
    public ushort? DefaultTimeZone;
    /// <summary>Character set of the text columns, domains and routine variables declared without one.</summary>
    public Charset DefaultCharset = Charset.Utf8;

    public Database(string name)
    {
        Name = name;
        SystemTables.Register(this);
    }

    internal void SchemaChanged()
    {
        SchemaVersion++;
        _virtualRows = new(StringComparer.Ordinal);
        foreach (var t in Tables.Values) t.SourceCols = new();
        PlanCache.Clear();
        Runtimes.Clear();
    }

    internal string NewConstraintName() => "INTEG_" + (++ConstraintNameCounter);
    internal string NewIndexName(string prefix) => prefix + (++IndexNameCounter);
    internal string NewGeneratorName() => "RDB$" + (++GeneratorNameCounter);
    /// <summary>Firebird's system triggers for CHECK constraints and foreign key actions: CHECK_1, CHECK_2...</summary>
    internal string NewCheckTriggerName() => "CHECK_" + (++CheckTriggerCounter);

    internal Table GetTable(string name)
        => Tables.TryGetValue(name, out var t) ? t : throw Err.TableUnknown(name);

    internal Constraint GetConstraint(string name) => Constraints[name];
    internal Index GetIndex(string name) => Indexes[name];

    /// <summary>
    /// Another transaction may still read an older version of a row: a snapshot, or a READ COMMITTED one running a
    /// statement (it reads the data committed when the statement started, and lets others commit while it runs).
    /// </summary>
    internal bool HasReaderOtherThan(Transaction tx)
    {
        foreach (var t in ActiveTransactions)
            if (t != tx && (t.Snapshot || t.StatementSeq != null)) return true;
        return false;
    }

    internal bool ObjectNameInUse(string name)
        => Tables.ContainsKey(name) || Views.ContainsKey(name) || Procedures.ContainsKey(name);

    /// <summary>True for frozen snapshot databases (read-only template data).</summary>
    public bool IsFrozen { get; private set; }

    /// <summary>
    /// The snapshot this database was cloned from (for a snapshot: the one its source was cloned from). Tables
    /// still <see cref="Table.Shared"/> use its row lists; the others still share most of its row arrays.
    /// </summary>
    internal Database? Origin { get; private set; }

    WeakReference<Database>? _lastSnapshot;

    /// <summary>The latest snapshot taken of this database, while something keeps it alive: it shares the row
    /// arrays of the rows unchanged since.</summary>
    internal Database? LastSnapshot
    {
        get => _lastSnapshot != null && _lastSnapshot.TryGetTarget(out var s) ? s : null;
        set => _lastSnapshot = value == null ? null : new WeakReference<Database>(value);
    }

    /// <summary>
    /// Produces a frozen snapshot: catalog definitions plus committed rows only. The snapshot's slots and
    /// index maps are never modified afterwards, so databases created from it can share them (COW).
    /// </summary>
    public Database Snapshot()
    {
        using (Lock())
        {
            var d = Freeze();
            LastSnapshot = d;
            return d;
        }
    }

    /// <summary><see cref="Snapshot"/> without remembering it as <see cref="LastSnapshot"/> (backups).</summary>
    internal Database Freeze()
    {
        using (Lock())
        {
            // a clone whose catalog is still its origin's (no DDL): the snapshot shares the definitions, and the RDB$
            // rows built from them, instead of copying the whole catalog; Restore can reset clones of the origin to it
            var sameCatalog = _catalogShared && Origin != null && DefaultCharset == Origin.DefaultCharset;
            var d = new Database(Name + "$snapshot") { Origin = Origin, CatalogOfOrigin = sameCatalog, _catalogShared = sameCatalog };
            CopyCatalogInto(d, shareDefinitions: sameCatalog);
            if (sameCatalog)
            {
                d._virtualRows = _virtualRows;
                // the tables whose rows are not the origin's are the ones written since the clone (or reset)
                d._differsFromOrigin = _written.Where(t => !t.IsGtt).Select(t => t.Name).ToArray();
            }
            foreach (var (k, t) in Tables)
            {
                if (t.IsSystem) continue;
                var nt = d.Tables[k];
                if (t.IsGtt) continue;
                if (t.Shared)
                {
                    // still the origin's frozen rows: share them instead of copying
                    nt.Rows = t.Rows;
                    nt.Shared = true;
                    continue;
                }
                var rows = new List<RowSlot>(t.Rows.Count);
                foreach (var slot in t.Rows)
                {
                    var data = slot.LatestCommitted;
                    if (data == null) continue;
                    rows.Add(new RowSlot { Key = slot.Key, Committed = new RowVersion { Data = data, Seq = 0 }, Frozen = true });
                }
                nt.Rows = rows;
                nt.Shared = false;
            }
            foreach (var (k, ix) in d.Indexes)
            {
                if (!d.Tables.TryGetValue(ix.Table, out var tt)) continue;
                var live = Indexes[k];
                if (live.Shared && tt.Shared)
                {
                    ix.Map = live.Map;
                    ix.Shared = true;
                }
                else ix.Rebuild(tt.Rows);
            }
            d.IsFrozen = true;
            return d;
        }
    }

    /// <summary>Makes a database read back from a backup a snapshot.</summary>
    internal void MarkFrozen(Database? origin)
    {
        foreach (var t in Tables.Values)
            if (!t.Shared)
                foreach (var s in t.Rows) s.Frozen = true;
        Origin = origin;
        IsFrozen = true;
    }

    /// <summary>Makes a database read back from a backup a clone of <paramref name="origin"/>.</summary>
    internal void SetOrigin(Database origin) => Origin = origin;

    /// <summary>
    /// Creates a writable database from a frozen snapshot in O(number of tables): row storage and index maps
    /// are shared by reference and copied per table on the first write (<see cref="EnsureOwned"/>).
    /// </summary>
    public static Database FromSnapshot(Database snapshot, string name)
    {
        if (!snapshot.IsFrozen) throw new InvalidOperationException("Database is not a snapshot; call Snapshot() first.");
        var d = new Database(name) { Origin = snapshot, _catalogShared = true, _virtualRows = snapshot._virtualRows };
        snapshot.CopyCatalogInto(d, shareDefinitions: true);
        return d;
    }

    /// <summary>
    /// Copies the catalog into a new database; <paramref name="shareDefinitions"/> (<see cref="FromSnapshot"/>)
    /// also shares the definitions, the rows and the index maps with this snapshot.
    /// </summary>
    void CopyCatalogInto(Database d, bool shareDefinitions = false)
    {
        d.DefaultCharset = DefaultCharset;
        d.Tables.EnsureCapacity(Tables.Count);
        d.Views.EnsureCapacity(Views.Count);
        d.Sequences.EnsureCapacity(Sequences.Count);
        d.Domains.EnsureCapacity(Domains.Count);
        d.Procedures.EnsureCapacity(Procedures.Count);
        d.Functions.EnsureCapacity(Functions.Count);
        d.Triggers.EnsureCapacity(Triggers.Count);
        d.Exceptions.EnsureCapacity(Exceptions.Count);
        d.Constraints.EnsureCapacity(Constraints.Count);
        d.Indexes.EnsureCapacity(Indexes.Count);
        foreach (var (k, t) in Tables)
            if (!t.IsSystem) d.Tables[k] = shareDefinitions ? t.CloneSharingDef(t.IsGtt ? null : t.Rows) : t.CloneDef();
        foreach (var (k, v) in Views) d.Views[k] = shareDefinitions ? v : v.Clone();
        foreach (var (k, s) in Sequences) d.Sequences[k] = s.Clone();
        foreach (var (k, x) in Domains) d.Domains[k] = shareDefinitions ? x : x.Clone();
        foreach (var (k, p) in Procedures) d.Procedures[k] = p.CloneDef();
        foreach (var (k, f) in Functions) d.Functions[k] = f.CloneDef();
        foreach (var (k, t) in Triggers) d.Triggers[k] = t.CloneDef();
        foreach (var (k, e) in Exceptions) d.Exceptions[k] = e;
        foreach (var (k, c) in Constraints) d.Constraints[k] = shareDefinitions ? c : c.Clone();
        // a GTT's rows are each clone's own (never Shared): its index maps must be too
        foreach (var (k, ix) in Indexes)
            d.Indexes[k] = shareDefinitions && !(Tables.TryGetValue(ix.Table, out var it) && it.IsGtt) ? ix.CloneSharingMap() : ix.CloneDef();
        d.ConstraintNameCounter = ConstraintNameCounter;
        d.IndexNameCounter = IndexNameCounter;
        d.GeneratorNameCounter = GeneratorNameCounter;
        d.CheckTriggerCounter = CheckTriggerCounter;
        d.ExceptionCounter = ExceptionCounter;
    }

    /// <summary>
    /// The rows of a system table: RDB$ rows cached per catalog, MON$ rows from the transaction's monitoring snapshot.
    /// </summary>
    internal List<Value[]> VirtualRows(Table t, Transaction tx)
        => t.Monitor != null ? tx.MonitoringRows(t) : _virtualRows.GetOrAdd(t.Name, (_, db) => t.Virtual!(db), this);

    /// <summary>
    /// Gives the database its own copy of the definitions it still shares with its snapshot, and its own (empty)
    /// cache of the RDB$ rows: called before any DDL changes the catalog.
    /// </summary>
    internal void EnsureCatalogOwned()
    {
        _virtualRows = new(StringComparer.Ordinal);
        foreach (var t in Tables.Values) t.SourceCols = new();
        if (!_catalogShared) return;
        foreach (var t in Tables.Values)
            if (!t.IsSystem) t.OwnDef();
        foreach (var k in Views.Keys.ToList()) Views[k] = Views[k].Clone();
        foreach (var k in Domains.Keys.ToList()) Domains[k] = Domains[k].Clone();
        foreach (var k in Constraints.Keys.ToList()) Constraints[k] = Constraints[k].Clone();
        _catalogShared = false;
    }

    /// <summary>Tables written since the database was cloned or last reset (<see cref="ResetTo"/>): the only ones
    /// with dead rows to compact.</summary>
    readonly List<Table> _written = new();
    internal List<Table> WrittenTables => _written;

    /// <summary>Copy-on-write: gives the table private row slots and index maps before it is modified.</summary>
    internal void EnsureOwned(Table t)
    {
        if (IsFrozen) throw Err.Random("snapshot databases are read-only");
        if (!t.Written)
        {
            t.Written = true;
            _written.Add(t);
        }
        if (!t.Shared) return;
        var rows = new List<RowSlot>(t.Rows.Count + 16);
        // version objects are copied too, so in-place DDL rewrites never touch the snapshot
        foreach (var s in t.Rows)
            rows.Add(new RowSlot
            {
                Key = s.Key,
                Committed = s.Committed == null ? null : new RowVersion { Data = s.Committed.Data, Seq = s.Committed.Seq },
                Attachment = s.Attachment,
            });
        t.Rows = rows;
        t.Shared = false;
        foreach (var ix in t.Indexes) Indexes[ix].Rebuild(rows);
    }

    /// <summary>
    /// A snapshot frozen from a clone of <see cref="Origin"/> that had no DDL: its definitions are the origin's, so
    /// the origin's other clones can be reset to it in place (<see cref="ResetTo"/>).
    /// </summary>
    internal bool CatalogOfOrigin;
    string[]? _differsFromOrigin;

    /// <summary>The tables whose rows are not the origin's (those its source wrote before it was frozen).</summary>
    string[] DiffersFromOrigin => _differsFromOrigin ??= Tables
        .Where(kv => !kv.Value.IsSystem && !kv.Value.IsGtt && !ReferenceEquals(kv.Value.Rows, Origin!.Tables[kv.Key].Rows))
        .Select(kv => kv.Key).ToArray();

    /// <summary>The sequences paired with those of the last two snapshots reset to (a class's seeded state and
    /// the template it goes back to at the end).</summary>
    (Database Snapshot, (Sequence Live, Sequence Snapshot)[] Pairs)? _sequences, _sequences2;

    /// <summary>
    /// Puts a clone back to <paramref name="snapshot"/>'s state in place, when its catalog is still its origin's (no
    /// DDL ran) and the snapshot is that origin or was frozen from a clone of it without DDL (a test class's seeded
    /// state): the tables written, and the ones the snapshot has different rows in, get the snapshot's rows and index
    /// maps; the sequences get its values; the open transactions end. The plans, table runtimes and compiled
    /// routines stay valid, so the next test does not compile again what the previous one did. False when a new
    /// clone is needed instead.
    /// </summary>
    internal bool ResetTo(Database snapshot)
    {
        var reachable = Origin != null && (snapshot == Origin || snapshot.Origin == Origin && snapshot.CatalogOfOrigin);
        // the default character set types the routines' variables: changed, they compile differently
        if (!reachable || !_catalogShared || ExecDepth > 0 || DefaultCharset != snapshot.DefaultCharset) return false;
        foreach (var tx in ActiveTransactions.ToArray()) tx.EndByRestore();
        ActiveTransactions.Clear();
        WakeWaiters();
        foreach (var t in _written) ResetTable(t, snapshot);
        _written.Clear();
        // the tables left with rows other than the origin's: a later reset (to the origin too) puts them back
        if (snapshot != Origin)
            foreach (var name in snapshot.DiffersFromOrigin)
            {
                var t = Tables[name];
                ResetTable(t, snapshot);
                t.Written = true;
                _written.Add(t);
            }
        if (_sequences?.Snapshot != snapshot)
            (_sequences, _sequences2) = (_sequences2?.Snapshot == snapshot ? _sequences2
                : (snapshot, Sequences.Select(kv => (kv.Value, snapshot.Sequences[kv.Key])).ToArray()), _sequences);
        foreach (var (live, snap) in _sequences!.Value.Pairs)
        {
            live.Value = snap.Value;
            live.Increment = snap.Increment;
            live.InitialValue = snap.InitialValue;
        }
        GlobalContext.Clear();
        return true;
    }

    void ResetTable(Table t, Database snapshot)
    {
        t.Written = false;
        t.DeadRows = 0;
        if (t.IsGtt) t.Rows = new();
        else
        {
            t.Rows = snapshot.Tables[t.Name].Rows;
            t.Shared = true;
        }
        foreach (var name in t.Indexes)
        {
            var ix = Indexes[name];
            if (t.IsGtt) ix.Map = new();
            else
            {
                ix.Map = snapshot.Indexes[name].Map;
                ix.Shared = true;
            }
        }
    }

    /// <summary>Physically removes dead slots. Only when no statement is running: one may be scanning the list.</summary>
    internal void CompactIfNeeded(Table t)
    {
        if (t.Shared || t.DeadRows < 64 || t.DeadRows * 2 < t.Rows.Count || ExecDepth > 0) return;
        t.Rows.RemoveAll(s => s.IsDead);
        t.DeadRows = 0;
        foreach (var ixName in t.Indexes) Indexes[ixName].Rebuild(t.Rows);
    }
}

/// <summary>A client connection to a database.</summary>
public sealed class Attachment
{
    public readonly int Id;
    public readonly Database Db;
    public string User = "SYSDBA";
    public string Role = "NONE";
    public readonly Dictionary<string, string> SessionContext = new(StringComparer.Ordinal);
    internal readonly List<Transaction> Transactions = new();
    /// <summary>The session time zone (SET TIME ZONE) and the one the attachment started with (SET TIME ZONE LOCAL).</summary>
    public ushort SessionTimeZone, OriginalTimeZone;

    public Attachment(Database db)
    {
        Db = db;
        Id = db.NextAttachmentId++;
        SessionTimeZone = OriginalTimeZone = db.DefaultTimeZone ?? TimeZones.System;
    }

    /// <summary>
    /// Asks the client connection whether it cancelled the running request (an op_cancel with fb_cancel_raise
    /// arrived while the request runs). Null in process: nothing can cancel there.
    /// </summary>
    internal Func<bool>? CancelRequested;
    int _cancelTicks;

    /// <summary>
    /// A point where a request can be cancelled, called for each row a scan reads and each PSQL loop iteration:
    /// every 16384 calls it asks the connection, so a cancel stops the request within a fraction of a millisecond
    /// of work without a system call per row.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void CheckCancel()
    {
        if ((++_cancelTicks & 0x3FFF) != 0) return;
        Db.YieldIfContended();
        PollCancel();
    }

    /// <summary>Statements of this attachment running (nested ones included).</summary>
    internal int ExecDepth;

    /// <summary>Raises isc_cancelled when the client cancelled the running request.</summary>
    internal void PollCancel()
    {
        if (CancelRequested?.Invoke() == true) throw Err.Cancelled();
    }

    public Transaction StartTransaction(bool snapshot = false, bool readOnly = false, bool wait = true)
    {
        var tx = new Transaction(this, snapshot, readOnly, wait);
        Transactions.Add(tx);
        return tx;
    }

    /// <summary>Rolls back open transactions and drops GTT rows.</summary>
    public void Detach()
    {
        foreach (var tx in Transactions.ToArray())
            if (tx.Active) tx.Rollback();
        Transactions.Clear();
        Db.Statements.RemoveWhere(s => s.Att == this);
        foreach (var t in Db.Tables.Values)
        {
            if (!t.IsGtt) continue;
            // a new list: a statement of another attachment may be scanning the old one
            t.Rows = t.Rows.FindAll(s => s.Attachment != Id);
            foreach (var ix in t.Indexes) Db.Indexes[ix].Rebuild(t.Rows);
        }
    }
}

internal struct UndoEntry
{
    public Table Table;
    public RowSlot Slot;
    public Value[]? PrevPending;
    public Transaction? PrevOwner;
    public bool PrevDelete;
    public bool Insert;
}

public sealed class Transaction
{
    public readonly long Id;
    public readonly Attachment Att;
    public readonly Database Db;
    public bool Snapshot;
    public bool ReadOnly;
    public bool Wait;
    public long StartSeq;
    /// <summary>
    /// READ COMMITTED (READ CONSISTENCY, Firebird 4+): the commit sequence when the current top-level statement
    /// started; the whole statement, PSQL included, reads the data committed up to then.
    /// </summary>
    internal long? StatementSeq;
    public bool Active = true;
    internal readonly List<UndoEntry> Undo = new();
    internal List<(string Name, int Mark)>? Savepoints;
    public readonly Dictionary<string, string> Context = new(StringComparer.Ordinal);
    internal HashSet<Table>? GttTouched;
    /// <summary>NO ACTION foreign key checks deferred to the end of the current top-level statement.</summary>
    internal List<(Exec.RefInfo Ref, Value[] OldParent)>? DeferredRefChecks;
    /// <summary>
    /// The monitoring snapshot: like Firebird, the first read of a MON$ table takes the rows of all of them, and the
    /// transaction sees those until it ends.
    /// </summary>
    Dictionary<Table, List<Value[]>>? _monitoring;

    internal List<Value[]> MonitoringRows(Table t)
    {
        if (_monitoring == null)
        {
            _monitoring = new();
            foreach (var m in Db.Tables.Values)
                if (m.Monitor != null) _monitoring[m] = m.Monitor(this);
        }
        return _monitoring.TryGetValue(t, out var rows) ? rows : t.Monitor!(this);
    }

    internal Transaction(Attachment att, bool snapshot, bool readOnly, bool wait)
    {
        Att = att;
        Db = att.Db;
        Id = Db.NextTransactionId++;
        Snapshot = snapshot;
        ReadOnly = readOnly;
        Wait = wait;
        StartSeq = Db.CommitSeq;
        Db.ActiveTransactions.Add(this);
    }

    void EnsureWritable()
    {
        if (!Active) throw Err.Random("transaction is not active");
        if (ReadOnly) throw new StatusBuilder().Gds(335544361).Build("25006"); // read_only_trans
    }

    internal RowSlot Insert(Table t, Value[] row)
    {
        EnsureWritable();
        Db.EnsureOwned(t);
        var slot = new RowSlot { Owner = this, Pending = row };
        if (t.IsGtt)
        {
            slot.Attachment = Att.Id;
            (GttTouched ??= new()).Add(t);
        }
        t.Rows.Add(slot);
        Undo.Add(new UndoEntry { Table = t, Slot = slot, Insert = true });
        foreach (var ix in t.Indexes) Db.Indexes[ix].AddNew(slot, row);
        return slot;
    }

    void CheckConflict(RowSlot slot)
    {
        if (slot.Frozen) throw new InvalidOperationException("internal error: write to a shared snapshot row (missing EnsureOwned)");
        while (slot.Owner != null && slot.Owner != this && slot.Owner.Active)
        {
            var other = slot.Owner;
            WaitFor(other);
            // the concurrent transaction changed the record and committed: a snapshot transaction gets an update
            // conflict, a READ COMMITTED one (READ CONSISTENCY, Firebird 4+) restarts the top-level statement
            if (other.WasCommitted)
            {
                if (!Snapshot) throw new StatementRestart(other.Id);
                throw Err.UpdateConflict(other.Id);
            }
        }
        if (Snapshot && slot.Committed != null && slot.Committed.Seq > StartSeq)
            throw Err.UpdateConflict(0);
        // the row was committed after the statement's view was taken: READ CONSISTENCY restarts the statement
        if (!Snapshot && StatementSeq is { } seq && slot.Committed != null && slot.Committed.Seq > seq)
            throw new StatementRestart(0);
    }

    /// <summary>Blocks (releasing the database lock) until <paramref name="other"/> ends, like a WAIT transaction.</summary>
    internal void WaitFor(Transaction other)
    {
        // NOWAIT: Firebird reports the conflict as deadlock / update conflict / concurrent transaction
        if (!Wait)
            throw Err.UpdateConflict(other.Id);
        for (var t = other; t != null; t = t.WaitingFor)
            if (t == this) throw Err.UpdateConflict(other.Id); // deadlock
        WaitingFor = other;
        try
        {
            var deadline = LockTimeout > 0 ? DateTime.UtcNow.AddSeconds(LockTimeout) : DateTime.MaxValue;
            // a client that can cancel the wait is asked every 100 ms
            var slice = Att.CancelRequested != null ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(1);
            while (other.Active)
            {
                var remaining = deadline - DateTime.UtcNow;
                // a timed-out wait ends like a NOWAIT conflict
                if (remaining <= TimeSpan.Zero) throw Err.UpdateConflict(other.Id);
                Db.Waiters++;
                try { Monitor.Wait(Db.Sync, remaining > slice ? slice : remaining); }
                finally { Db.Waiters--; }
                if (other.Active) Att.PollCancel();
            }
        }
        finally
        {
            WaitingFor = null;
        }
    }

    internal Transaction? WaitingFor;
    /// <summary>Restarts of the current top-level statement (Firebird gives up after 10).</summary>
    internal int Restarts;
    public bool WasCommitted { get; private set; }
    public int LockTimeout;
    /// <summary>Isolation CONSISTENCY (table stability): a snapshot that the context reports as such.</summary>
    public bool Consistency;

    internal void Update(Table t, RowSlot slot, Value[] row)
    {
        EnsureWritable();
        CheckConflict(slot);
        var previous = slot.Owner == this && !slot.PendingDelete ? slot.Pending : slot.LatestCommitted;
        Undo.Add(new UndoEntry { Table = t, Slot = slot, PrevPending = slot.Pending, PrevOwner = slot.Owner, PrevDelete = slot.PendingDelete });
        slot.Owner = this;
        slot.Pending = row;
        slot.PendingDelete = false;
        foreach (var ix in t.Indexes) Db.Indexes[ix].AddChanged(slot, previous, row);
    }

    /// <summary>
    /// SELECT ... WITH LOCK: a dummy update of the row (same values, no triggers), so concurrent writers wait
    /// or conflict exactly as with a real UPDATE.
    /// </summary>
    internal void Lock(Table t, RowSlot slot)
    {
        if (slot.Owner == this) return;
        EnsureWritable();
        CheckConflict(slot);
        var current = slot.LatestCommitted;
        if (current == null) return;
        Undo.Add(new UndoEntry { Table = t, Slot = slot, PrevPending = slot.Pending, PrevOwner = slot.Owner, PrevDelete = slot.PendingDelete });
        slot.Owner = this;
        slot.Pending = current;
        slot.PendingDelete = false;
    }

    internal void Delete(Table t, RowSlot slot)
    {
        EnsureWritable();
        CheckConflict(slot);
        Undo.Add(new UndoEntry { Table = t, Slot = slot, PrevPending = slot.Pending, PrevOwner = slot.Owner, PrevDelete = slot.PendingDelete });
        slot.Owner = this;
        slot.PendingDelete = true;
    }

    /// <summary>Marker for statement-level atomicity / savepoints.</summary>
    internal int Mark => Undo.Count;

    internal void RollbackTo(int mark)
    {
        for (var i = Undo.Count - 1; i >= mark; i--)
        {
            var u = Undo[i];
            if (u.Insert)
            {
                u.Slot.Owner = null;
                u.Slot.Pending = null;
                u.Slot.Committed = null;
                u.Table.DeadRows++;
            }
            else
            {
                u.Slot.Pending = u.PrevPending;
                u.Slot.Owner = u.PrevOwner;
                u.Slot.PendingDelete = u.PrevDelete;
            }
        }
        Undo.RemoveRange(mark, Undo.Count - mark);
    }

    public void Commit(bool retaining = false)
    {
        using (Db.Lock()) CommitCore(retaining);
    }

    void CommitCore(bool retaining)
    {
        if (!Active) throw Err.Random("transaction is not active");
        var seq = ++Db.CommitSeq;
        var keepOld = Db.HasReaderOtherThan(this);
        foreach (var u in Undo)
        {
            var s = u.Slot;
            if (s.Owner != this) continue;
            var data = s.PendingDelete ? null : s.Pending;
            if (data == null && s.Committed == null)
            {
                // inserted and deleted in the same transaction
                s.Owner = null;
                s.Pending = null;
                u.Table.DeadRows++;
                continue;
            }
            s.Committed = new RowVersion { Data = data, Seq = seq, Older = keepOld ? s.Committed : null };
            s.Owner = null;
            s.Pending = null;
            s.PendingDelete = false;
            if (data == null && !keepOld) u.Table.DeadRows++;
        }
        Undo.Clear();
        Savepoints = null;
        ClearGtt();
        if (retaining)
        {
            StartSeq = Db.CommitSeq;
            Db.WakeWaiters();
            return;
        }
        WasCommitted = true;
        End();
    }

    public void Rollback(bool retaining = false)
    {
        using (Db.Lock()) RollbackCore(retaining);
    }

    void RollbackCore(bool retaining)
    {
        if (!Active) throw Err.Random("transaction is not active");
        RollbackTo(0);
        Savepoints = null;
        ClearGtt();
        if (retaining)
        {
            StartSeq = Db.CommitSeq;
            return;
        }
        End();
    }

    void ClearGtt()
    {
        if (GttTouched == null) return;
        foreach (var t in GttTouched)
        {
            if (t.GttPreserveRows) continue;
            t.Rows = t.Rows.FindAll(s => s.Attachment != Att.Id); // a new list, as in Attachment.Detach
            foreach (var ix in t.Indexes) Db.Indexes[ix].Rebuild(t.Rows);
        }
        GttTouched = null;
    }

    /// <summary>Ended by <see cref="Database.ResetTo"/>: its work went with the data it was reset from.</summary>
    public bool EndedByRestore { get; private set; }

    internal void EndByRestore()
    {
        Active = false;
        EndedByRestore = true;
        Undo.Clear();
        Savepoints = null;
        GttTouched = null;
        DeferredRefChecks = null;
        Att.Transactions.Remove(this);
    }

    void End()
    {
        Active = false;
        Db.WakeWaiters();
        Db.ActiveTransactions.Remove(this);
        Att.Transactions.Remove(this);
        foreach (var t in Db.WrittenTables)
            if (t.DeadRows > 0) Db.CompactIfNeeded(t);
    }

    internal void Savepoint(string name)
    {
        Savepoints ??= new();
        Savepoints.RemoveAll(s => s.Name == name);
        Savepoints.Add((name, Mark));
    }

    internal void RollbackToSavepoint(string name)
    {
        var idx = Savepoints?.FindLastIndex(s => s.Name == name) ?? -1;
        if (idx < 0) throw new StatusBuilder().Gds(FbMessages.invalid_savepoint).Str(name).Build();
        RollbackTo(Savepoints![idx].Mark);
        Savepoints.RemoveRange(idx + 1, Savepoints.Count - idx - 1);
    }

    internal void ReleaseSavepoint(string name, bool only)
    {
        var idx = Savepoints?.FindLastIndex(s => s.Name == name) ?? -1;
        if (idx < 0) throw new StatusBuilder().Gds(FbMessages.invalid_savepoint).Str(name).Build();
        if (only) Savepoints!.RemoveAt(idx);
        else Savepoints!.RemoveRange(idx, Savepoints.Count - idx);
    }
}
