using FirebirdSql.Data.FirebirdClient;

namespace Fakebird.Tests;

/// <summary>
/// Cancelling a running statement (FbCommand.Cancel, a cancelled CancellationToken): the client sends op_cancel while
/// it waits, and the statement stops with isc_cancelled, which the client raises as OperationCanceledException. Each
/// case was measured against Firebird 5.0.4 first.
/// </summary>
[Collection("server")]
public class CancelTests(ServerFixture fx)
{
    /// <summary>A statement that would run for many seconds: a broken cancel fails on the timeout, it does not hang.</summary>
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    const string Schema = """
        create table t (i integer);
        create table u (i integer);
        create table w (i integer);
        create table l (id integer primary key, v integer);
        set term ^ ;
        execute block as declare i integer = 0; begin while (i < 300) do begin insert into t values (:i); i = i + 1; end end^
        execute block as declare i integer = 0; begin while (i < 10) do begin insert into u values (:i); i = i + 1; end end^
        set term ; ^
        insert into l values (1, 0);
        """;

    /// <summary>270 million rows: about 25 s on Fakebird.</summary>
    const string Heavy = "select count(*) from t a, t b, t c, u d";

    static async Task<OperationCanceledException> CancelledAsync(FbCommand cmd, Func<object?> run)
    {
        _ = Task.Delay(300).ContinueWith(_ => cmd.Cancel());
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(run).WaitAsync(Limit));
        Assert.Equal("operation was cancelled", e.Message);
        return e;
    }

    [Fact]
    public async Task CancellationTokenStopsARunningQuery()
    {
        await using var cn = fx.NewDatabase(Schema);
        using var cts = new CancellationTokenSource(300);
        await using var cmd = new FbCommand(Heavy, cn);
        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmd.ExecuteScalarAsync(cts.Token).WaitAsync(Limit));
        Assert.Equal("operation was cancelled", e.Message);
    }

    [Fact]
    public async Task CancelStopsARunningQueryAndTheConnectionGoesOn()
    {
        await using var cn = fx.NewDatabase(Schema);
        await using var cmd = new FbCommand(Heavy, cn);
        await CancelledAsync(cmd, () => cmd.ExecuteScalar());
        await using var next = new FbCommand("select count(*) from u", cn);
        Assert.Equal(10L, await next.ExecuteScalarAsync());
    }

    [Fact]
    public async Task NoWhenHandlerCatchesACancel()
    {
        await using var cn = fx.NewDatabase();
        await using var cmd = new FbCommand("""
            execute block returns (r varchar(20)) as declare i bigint = 0;
            begin
              r = 'ran to the end';
              begin
                while (1 = 1) do i = i + 1;
              when any do r = 'caught';
              end
              suspend;
            end
            """, cn);
        await CancelledAsync(cmd, () => cmd.ExecuteScalar());
    }

    [Fact]
    public async Task ACancelledStatementIsUndoneAndItsTransactionGoesOn()
    {
        await using var cn = fx.NewDatabase(Schema);
        await using var tx = await cn.BeginTransactionAsync();
        await using (var before = new FbCommand("insert into w values (-1)", cn, tx))
            await before.ExecuteNonQueryAsync();
        await using var loop = new FbCommand(
            "execute block as declare i bigint = 0; begin while (1 = 1) do begin insert into w values (:i); i = i + 1; end end", cn, tx);
        await CancelledAsync(loop, () => loop.ExecuteNonQuery());
        await using var count = new FbCommand("select count(*) from w", cn, tx);
        Assert.Equal(1L, await count.ExecuteScalarAsync()); // the insert before the cancelled statement stays
        await tx.CommitAsync();
    }

    [Fact]
    public async Task CancelStopsALockWait()
    {
        await using var cn = fx.NewDatabase(Schema);
        await using var other = new FbConnection(cn.ConnectionString);
        await other.OpenAsync();
        await using var otx = await other.BeginTransactionAsync();
        await using (var hold = new FbCommand("update l set v = 1 where id = 1", other, otx))
            await hold.ExecuteNonQueryAsync();
        var wait = new FbTransactionOptions { TransactionBehavior = FbTransactionBehavior.Wait | FbTransactionBehavior.ReadCommitted | FbTransactionBehavior.RecVersion };
        await using var tx = await cn.BeginTransactionAsync(wait);
        await using var cmd = new FbCommand("update l set v = 2 where id = 1", cn, tx);
        await CancelledAsync(cmd, () => cmd.ExecuteNonQuery());
        await otx.RollbackAsync();
    }

    [Fact]
    public async Task CancellationTokenStopsACountOverCrossJoinsOfASystemTable()
    {
        // every column has its own RDB$FIELDS row: 630 of them, 630^4 combinations to count
        await using var cn = fx.NewDatabase(Schema + "create table wide (" + string.Join(", ", Enumerable.Range(1, 400).Select(i => $"c{i} integer")) + ");");
        await using var tx = await cn.BeginTransactionAsync(new FbTransactionOptions
        {
            TransactionBehavior = FbTransactionBehavior.Read | FbTransactionBehavior.ReadCommitted | FbTransactionBehavior.NoWait | FbTransactionBehavior.RecVersion,
        });
        await using var cmd = new FbCommand(
            "select count(*) as marca_cross from rdb$fields a cross join rdb$fields b cross join rdb$fields c cross join rdb$fields d", cn, tx);
        using var cts = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var reader = await cmd.ExecuteReaderAsync(cts.Token);
            await reader.ReadAsync(cts.Token);
        }).WaitAsync(Limit);

        // the statement is no longer running on the server, and the connection goes on
        await using var watcher = new FbConnection(cn.ConnectionString + ";Pooling=false");
        await watcher.OpenAsync();
        await using var running = new FbCommand(
            "select count(*) from mon$statements where mon$state = 1 and mon$sql_text containing 'MARCA_CROSS' and mon$attachment_id <> current_connection", watcher);
        Assert.Equal(0, Convert.ToInt32(await running.ExecuteScalarAsync()));
        await using var next = new FbCommand("select count(*) from u", cn, tx);
        Assert.Equal(10L, await next.ExecuteScalarAsync().WaitAsync(Limit));
    }

    [Fact]
    public async Task ACancelWithNothingRunningIsIgnored()
    {
        await using var cn = fx.NewDatabase(Schema);
        await using var cmd = new FbCommand("select count(*) from u", cn);
        cmd.Cancel();
        await Task.Delay(200);
        Assert.Equal(10L, await cmd.ExecuteScalarAsync());
    }
}
