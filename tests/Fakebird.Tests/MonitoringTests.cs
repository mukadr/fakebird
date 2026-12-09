using FirebirdSql.Data.FirebirdClient;

namespace Fakebird.Tests;

/// <summary>
/// MON$STATEMENTS: the statements the clients prepared, with their state (0 idle, 1 running, 2 stalled), attachment,
/// transaction and text. Several connections, so not in the corpus: the cases were measured against Firebird 5.0.4
/// first.
/// </summary>
[Collection("server")]
public class MonitoringTests(ServerFixture fx)
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    static readonly string[] Schema =
    [
        "create table t (i integer)",
        "create table u (i integer)",
        "insert into t with recursive r (i) as (select 0 from rdb$database union all select i + 1 from r where i < 299) select i from r",
        "insert into u select first 10 i from t",
    ];

    /// <summary>270 million rows: cancelled by the tests long before it ends.</summary>
    const string Heavy = "select count(*) as marca_heavy from t a, t b, t c, u d";

    async Task<string> NewDatabaseAsync()
    {
        var cs = fx.Server.CreateDatabase("mon_" + Guid.NewGuid().ToString("N")).ConnectionString();
        await using var cn = new FbConnection(cs);
        await cn.OpenAsync();
        foreach (var sql in Schema)
        {
            await using var cmd = new FbCommand(sql, cn);
            await cmd.ExecuteNonQueryAsync();
        }
        return cs;
    }

    static async Task<FbConnection> OpenAsync(string cs)
    {
        // a connection of its own: pooled ones would carry the other test's statements
        var cn = new FbConnection(cs + ";Pooling=false");
        await cn.OpenAsync();
        return cn;
    }

    /// <summary>The (state, attachment, transaction) of the statements of other attachments whose text has the marker.</summary>
    static async Task<List<(short State, long Attachment, long? Transaction)>> OthersAsync(FbConnection cn, string marker, FbTransaction? tx = null)
    {
        await using var cmd = new FbCommand("""
            select mon$state, mon$attachment_id, mon$transaction_id from mon$statements
            where mon$sql_text containing @marker and mon$attachment_id <> current_connection order by mon$statement_id
            """, cn, tx);
        cmd.Parameters.Add("@marker", marker);
        var list = new List<(short, long, long?)>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add((r.GetInt16(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2)));
        return list;
    }

    static async Task<long> ScalarAsync(FbConnection cn, string sql, FbTransaction? tx = null)
    {
        await using var cmd = new FbCommand(sql, cn, tx);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ARunningStatementIsListedUntilItIsCancelled()
    {
        var cs = await NewDatabaseAsync();
        await using var runner = await OpenAsync(cs);
        await using var watcher = await OpenAsync(cs);
        var runnerId = await ScalarAsync(runner, "select current_connection from rdb$database");
        await using var heavy = new FbCommand(Heavy, runner);
        var running = Task.Run(() => heavy.ExecuteScalar());

        var seen = await WaitForAsync(watcher, "MARCA_HEAVY", n => n.Count == 1 && n[0].State == 1);
        Assert.Equal(runnerId, seen[0].Attachment);
        Assert.NotNull(seen[0].Transaction);

        heavy.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Limit));
        Assert.Equal(0, (await OthersAsync(watcher, "MARCA_HEAVY")).Count(s => s.State == 1));
    }

    static async Task<List<(short State, long Attachment, long? Transaction)>> WaitForAsync(FbConnection cn, string marker,
        Func<List<(short State, long Attachment, long? Transaction)>, bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var list = await OthersAsync(cn, marker);
            if (condition(list)) return list;
            Assert.True(clock.Elapsed < Limit, "MON$STATEMENTS never showed the statement");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task APreparedStatementIsIdleThenStalledWhileItsCursorWaitsThenIdleAndGoneWhenFreed()
    {
        var cs = await NewDatabaseAsync();
        await using var owner = await OpenAsync(cs);
        await using var watcher = await OpenAsync(cs);
        await using var tx = await owner.BeginTransactionAsync();
        var txId = await ScalarAsync(owner, "select current_transaction from rdb$database", tx);
        var cmd = new FbCommand("select a.i as marca_cursor from t a, t b", owner, tx);
        await cmd.PrepareAsync();
        var idle = Assert.Single(await OthersAsync(watcher, "MARCA_CURSOR"));
        Assert.Equal((short)0, idle.State);
        Assert.Null(idle.Transaction);

        var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync()); // the client fetched 200 of the 90000 rows
        var stalled = Assert.Single(await OthersAsync(watcher, "MARCA_CURSOR"));
        Assert.Equal((short)2, stalled.State);
        Assert.Equal(txId, stalled.Transaction);

        while (await reader.ReadAsync()) { }
        Assert.Equal((short)0, Assert.Single(await OthersAsync(watcher, "MARCA_CURSOR")).State);
        await reader.DisposeAsync();
        Assert.Equal((short)0, Assert.Single(await OthersAsync(watcher, "MARCA_CURSOR")).State);

        await cmd.DisposeAsync();
        Assert.Empty(await OthersAsync(watcher, "MARCA_CURSOR"));
        await tx.CommitAsync();
    }

    [Fact]
    public async Task TheReadingStatementIsListedAsRunning()
    {
        var cs = await NewDatabaseAsync();
        await using var cn = await OpenAsync(cs);
        Assert.Equal(1L, await ScalarAsync(cn, """
            select count(*) from mon$statements
            where mon$sql_text containing 'MARCA_SELF' and mon$state = 1 and mon$attachment_id = current_connection
              and mon$transaction_id = current_transaction and mon$timestamp is not null
            """));
    }

    [Fact]
    public async Task ATransactionSeesTheSnapshotOfItsFirstRead()
    {
        var cs = await NewDatabaseAsync();
        await using var owner = await OpenAsync(cs);
        await using var watcher = await OpenAsync(cs);
        await using var tx = await watcher.BeginTransactionAsync();
        Assert.Empty(await OthersAsync(watcher, "MARCA_LATER", tx));

        await using var later = new FbCommand("select 1 as marca_later from rdb$database", owner);
        await later.PrepareAsync();
        Assert.Empty(await OthersAsync(watcher, "MARCA_LATER", tx));
        await tx.CommitAsync();
        Assert.Single(await OthersAsync(watcher, "MARCA_LATER"));
    }

    [Fact]
    public async Task TheStatementsOfAnEndedAttachmentAreGone()
    {
        var cs = await NewDatabaseAsync();
        await using var watcher = await OpenAsync(cs);
        await using (var owner = await OpenAsync(cs))
        {
            await using var cmd = new FbCommand("select 1 as marca_gone from rdb$database", owner);
            await cmd.PrepareAsync();
            Assert.Single(await OthersAsync(watcher, "MARCA_GONE"));
        }
        Assert.Empty(await OthersAsync(watcher, "MARCA_GONE"));
    }
}
