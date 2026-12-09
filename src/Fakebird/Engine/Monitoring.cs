namespace Fakebird.Engine;

/// <summary>
/// A statement a client prepared over the wire, as MON$STATEMENTS lists it: registered in
/// <see cref="Database.Statements"/> when prepared, dropped when the client frees it or its attachment ends. Changed
/// under the database lock, which the statement reading MON$STATEMENTS holds.
/// </summary>
internal sealed class MonitoredStatement
{
    public const short Idle = 0, Running = 1, Stalled = 2;

    public readonly long Id;
    public readonly Attachment Att;
    public string Sql;
    /// <summary>MON$STATE: idle, running, or stalled (a cursor still open, waiting for the client to fetch).</summary>
    public short State;
    /// <summary>The transaction of the execution while it is running or stalled.</summary>
    public Transaction? Tx;
    /// <summary>When the execution started (UTC, a TIMESTAMP's value).</summary>
    public long Started;

    public MonitoredStatement(Attachment att, string sql)
    {
        Att = att;
        Sql = sql;
        Id = att.Db.NextStatementId++;
    }

    public void Run(Transaction tx)
    {
        State = Running;
        Tx = tx;
        Started = Types.Conv.Now().L;
    }

    public void Stall() => State = Stalled;

    public void Finish()
    {
        State = Idle;
        Tx = null;
    }
}
