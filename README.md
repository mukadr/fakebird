# Fakebird

An in-memory **fake Firebird 5 server** for fast integration tests in .NET.

Fakebird speaks the Firebird wire protocol on `127.0.0.1`, so your application keeps using the
**unchanged** `FirebirdSql.Data.FirebirdClient` — plain `FbConnection`/`FbCommand`, Dapper or
EF Core (`UseFirebird`). Only the connection string changes. All data lives in simple in-memory
structures: no disk, no journaling, no garbage collection of record versions.

```csharp
await using var server = FakebirdServer.Start();              // ephemeral port on 127.0.0.1

var template = server.CreateDatabase("template");
template.RunScript(File.ReadAllText("schema.sql"));           // isql-style script, SET TERM aware
var snapshot = template.Snapshot();                           // frozen committed state

// per test: an isolated copy-on-write clone (O(number of tables), microseconds)
var db = server.CreateDatabase($"test_{Guid.NewGuid():N}", snapshot);
var cs = db.ConnectionString();  // DataSource=127.0.0.1;Port=...;Database=test_...;User=SYSDBA;...

// or reuse one name and reset it between tests (pooled connections are re-attached transparently)
server.Restore("app", snapshot);
```

See `samples/SampleApi.Tests` for an ASP.NET Core `WebApplicationFactory` setup.

If your application builds its own connection string and has no port setting, put the port in the
database name, as the client allows: `DataSource=127.0.0.1;Database=127.0.0.1/<port>:<name>`.

## Built for isolated tests

Fakebird exists to turn integration tests into unit-test-like tests: every test gets its own
database (a clone or a `Restore`), so no test ever sees another test's data. Tests need no cleanup
code, can run fully in parallel (one database per test class or per test), and the engine favours
simplicity and speed over the machinery a shared production server needs.

## Backup and restore

For a long-running Fakebird (a demo database, say), `Backup` writes the committed state of every
database to a JSON file, and `RestoreBackup` loads it into a server, even a new process, so it
carries on where it left off:

```csharp
server.Backup("demo-backup.json", snapshot);   // written to demo-backup.json.tmp, then renamed over the old file
// ... later, maybe in a new process
var server = FakebirdServer.Start(new FakebirdOptions { Port = 3050 });
var snapshots = server.RestoreBackup("demo-backup.json");   // the Stream overloads work too (e.g. GZipStream)
var snapshot = snapshots.Single(s => s.Name == "template");  // clone new demo databases from this one
```

A backup holds the definitions (domains, tables, constraints, indexes and whether they are active,
views, procedures, functions, triggers, exceptions, comments), the rows with their `RDB$DB_KEY`, and
sequence and identity values, along with the system-assigned names (`INTEG_n`, `RDB$PRIMARYn`,
`CHECK_n`) and the next transaction number, so the RDB$ tables read the same after a restore. Each
database is frozen on its own, the way `Snapshot` does it: uncommitted work and GTT rows are left out.
Expressions, views and PSQL bodies are saved as their source text and parsed again on restore, at
their original line and column, so PSQL errors give the same positions. `RestoreBackup` creates each
database in the file or replaces it the way `Restore` does (pooled connections are re-attached), and
leaves other databases alone. It reads the whole file before changing anything, so a broken file
leaves the server as it was.

Copy-on-write sharing survives the round trip. Each snapshot is written once: the one a database
was cloned from, the latest one taken of a database (while something still holds it), and any passed
to `Backup`. A database is written relative to its snapshot. A definition it has not changed (domain,
table, constraint, index, view, procedure, function, trigger...) is written as `"same"`. A table it
has not written to is just marked `"shared"`, and in the other tables a row that is still the
snapshot's row is written as its key alone. On restore those definitions, tables and rows point at
the restored snapshot again, and its parsed procedures and triggers are not parsed again per
database. So a template with 20 demo clones takes the same memory after a restore as before. `RestoreBackup` returns the
snapshots (`DatabaseSnapshot.Name` is the database each was taken of). Clone new databases from
those rather than from a new snapshot of the same data, or that data is held twice.

## Why it is fast

* No disk I/O; rows are immutable `Value[]` arrays, values are unboxed structs.
* Statements are compiled once into node trees and cached per database (`SQL text → plan`).
* Equality predicates use hash indexes (PK/UK/FK/user indexes); joins use index lookups or hash joins.
* Equalities are distributed like Firebird's optimizer does: `a.x = b.y and b.y = ?` also looks `a` up by
  the parameter (when the columns compare alike, so the derived condition is implied).
* Aggregates without GROUP BY (`count(*)`, `sum(...)`) read their input once without keeping its rows.
* Equalities on RDB$ tables (an app checking that a table or column exists, the client's metadata
  queries) look the rows up in hashes built once per catalog, shared by the clones of a snapshot.
* A connection's thread is kept for the next connection when it ends: tests open and close connections
  all the time, and starting a thread costs more than most statements.
* **Copy-on-write snapshots**: a database created from a snapshot shares row storage and index
  maps; a table is copied only when a test first writes to it. Read-only tables are never copied.
* `Restore` of a clone whose catalog is unchanged (no DDL) resets it in place, to the snapshot it came
  from or to a snapshot taken of it (a seeded state): only the tables that differ get the snapshot's rows
  back, and the compiled statements, procedures and triggers are kept, so the next test doesn't compile
  them again. After DDL it builds a new clone.
* A snapshot of a clone with no DDL (a test class's seeded state) shares the definitions and the RDB$ rows
  of the snapshot the clone came from instead of copying the catalog.

## What is supported

Firebird 5, dialect 3 semantics, as a server configured with `DataTypeCompatibility = 3.0` shows them
(the Firebird 4+ DECFLOAT type is not available yet). Every behaviour below is
checked against a real Firebird 5 by the corpus (see "Checking against a real Firebird"):

* **Types**: SMALLINT, INTEGER, BIGINT, NUMERIC/DECIMAL (exact scaled integers), FLOAT, DOUBLE
  PRECISION, CHAR (blank padded), VARCHAR (length checked), DATE, TIME, TIMESTAMP, TIME and TIMESTAMP
  WITH TIME ZONE, BOOLEAN,
  BLOB SUB_TYPE TEXT/BINARY, CHAR(16) CHARACTER SET OCTETS (GUIDs), collations `*_CI` / `*_CI_AI`.
* **DDL**: tables (incl. GTT), constraints (PK, UNIQUE, FK with CASCADE/SET NULL/SET DEFAULT/NO
  ACTION, CHECK, NOT NULL), defaults, identity and computed columns, ALTER TABLE (add/drop/alter
  column, constraints), indexes, views, domains, sequences/generators, exceptions, procedures,
  functions, triggers, CREATE OR ALTER / RECREATE / DROP. GRANT/REVOKE/COMMENT are accepted as no-ops.
  COMPUTED BY columns are evaluated when read (they follow later changes to the rows and tables they
  read, including subqueries over their own table).
* **Queries**: joins (inner/left/right/full/cross/natural/USING), derived tables, CTEs (incl.
  recursive), UNION [ALL], subqueries (scalar, IN, EXISTS, SINGULAR, ANY/ALL), GROUP BY/HAVING
  (by column, expression, position or select-list alias),
  aggregates (COUNT/SUM/AVG/MIN/MAX/LIST with DISTINCT), window functions, ORDER BY with NULLS
  FIRST/LAST, FIRST/SKIP, ROWS, OFFSET/FETCH, selectable procedures in FROM, RDB$ system tables,
  RDB$DB_KEY, STARTING/STARTS [WITH], `SELECT ... WITH LOCK` (locks the returned rows like Firebird's
  dummy update, so concurrent writers wait or conflict).
* **DML**: INSERT (VALUES/SELECT/DEFAULT VALUES), UPDATE, DELETE, UPDATE OR INSERT, MERGE,
  RETURNING (Firebird 5: a cursor of all affected rows outside PSQL, except INSERT ... VALUES; NEW/OLD
  only where Firebird has them), EXECUTE PROCEDURE, EXECUTE BLOCK. Identity columns are GENERATED BY
  DEFAULT or ALWAYS (OVERRIDING SYSTEM/USER VALUE) and implicitly NOT NULL; like Firebird 4+, START WITH
  of identities and sequences is the first value generated, and RESTART WITH the next one. CHECK
  violations name their system trigger (`At trigger 'CHECK_1'`), and the DML errors (unknown or
  repeated columns with positions, value counts, read-only columns, MERGE matching a row twice) carry
  Firebird's codes. Parameters in the select list of INSERT ... SELECT take
  the types of the target columns.
* **PSQL**: variables, cursors, IF/WHILE/FOR SELECT/FOR EXECUTE STATEMENT, LEAVE/CONTINUE/EXIT,
  SUSPEND, exceptions with WHEN handlers (EXCEPTION/SQLCODE/GDSCODE/SQLSTATE/ANY), EXECUTE STATEMENT
  (with expressions and named parameters `(name := value)`), IN AUTONOMOUS TRANSACTION,
  sub-procedures/functions, NEW/OLD, INSERTING/UPDATING/DELETING, ROW_COUNT, context variables,
  RDB$GET_CONTEXT/RDB$SET_CONTEXT. Firebird's rules apply: a handler undoes only the failed statement
  (or nested block), not the work the block completed before it; inside SQL statements and queries a
  variable needs its colon (a bare name is a column); EXCEPTION ... USING reports
  isc_formatted_exception with its arguments; a bare EXCEPTION outside a handler does nothing; OPEN
  restarts an open cursor and CLOSE of a closed one is ignored; EXECUTE PROCEDURE/BLOCK without outputs
  still return their (empty) output row; and the errors (unknown procedure, parameter mismatch,
  SUSPEND without RETURNS, duplicate variables, labels on non-loops) carry Firebird's codes. An INSERT
  trigger has no OLD record and a DELETE trigger no NEW one (their columns are unknown). EXECUTE STATEMENT
  checks its parameters like Firebird (unused named parameters, input/output count mismatches), a NULL
  text is an empty statement, and ROW_COUNT stays 0 after dynamic DML.
* **READ COMMITTED reads a statement-level snapshot** (READ CONSISTENCY): a top-level statement,
  including all the PSQL it runs, sees the data committed when it started, and is restarted when it
  meets a row committed after that. Concurrent transactions conflict like Firebird's: a NOWAIT
  transaction gets the unique-key violation for a key another one stored, foreign keys see parents being
  deleted and children being stored by uncommitted transactions (failing at once under NOWAIT, waiting
  otherwise), a timed-out lock wait is an update conflict, and the context reports the isolation
  (CONSISTENCY included) and LOCK_TIMEOUT (0 for NOWAIT) of the transaction.
* **Time zones** (Firebird 4+): TIME / TIMESTAMP WITH TIME ZONE hold a UTC value and a zone, a region
  of Firebird's built-in list (`tools/gentz.py`, the ids of RDB$TIME_ZONES) or an offset up to ±14:00.
  Literals and text naming a zone (`timestamp '2024-01-15 10:00 America/Sao_Paulo'`) are zoned;
  CURRENT_TIMESTAMP and CURRENT_TIME are zoned in the session's zone (so a cast to text shows it), and
  LOCALTIMESTAMP / LOCALTIME / CURRENT_DATE are local to it. Values move between the types with and
  without zone through the session zone (`SET TIME ZONE 'zone' | LOCAL`, `SESSION_TIMEZONE`), compare
  and sort by their UTC instant, and keep their zone through arithmetic, DATEADD, FIRST_DAY/LAST_DAY and
  AT TIME ZONE / AT LOCAL; EXTRACT gives TIMEZONE_HOUR / TIMEZONE_MINUTE / TIMEZONE_NAME. Wall times in a
  DST overlap are their first occurrence, and those in a gap use the offset before it, like Firebird's ICU
  calls. As with `DataTypeCompatibility = 3.0`, the client gets zoned values (columns, results and
  parameters) as TIMESTAMP / TIME in the session zone. The session zone starts as
  `FakebirdOptions.TimeZone`, a database's `DefaultTimeZone`, or the operating system's zone (Firebird's
  DefaultTimeZone). Region rules are bundled (tz data 2026e, `tools/gentzdata.py`): the main IANA data that
  Firebird's ICU carries, so results do not depend on the host (Debian/Ubuntu's tz database includes
  backzone's older local mean times, Windows has none). Offsets in seconds truncate to minutes, as in Firebird
  (Brussels' +00:17:30 of 1880 is +00:17).
* **Built-in functions**: string, numeric, date/time, UUID, bit, LIST, COALESCE/NULLIF/IIF/DECODE...,
  and Firebird 4's HEX_ENCODE/HEX_DECODE, BASE64_ENCODE/BASE64_DECODE, BLOB_APPEND, CRYPT_HASH (MD5,
  SHA1, SHA2, SHA3) and HASH ... USING CRC32; HASH is Firebird 5's 64-bit hash; a wrong number of
  arguments reports `function X could not be matched`.
* **Identifiers** follow Firebird 5: its full reserved word list (WINDOW, VALUE, ...), at most 63
  characters, no empty quoted names, `_`/`$` cannot start a name; ROW_COUNT/SQLCODE/INSERTING outside
  PSQL are unknown tokens.
* **Transactions**: read committed (default) and snapshot isolation, no dirty reads, statement
  atomicity, savepoints, WAIT/NOWAIT lock conflicts with deadlock detection and lock timeouts. A NOWAIT
  conflict is reported like Firebird: deadlock / update conflicts with concurrent update. READ COMMITTED
  is Firebird 4+'s READ CONSISTENCY: a statement that waited for a concurrent writer that then commits is
  restarted instead of failing with an update conflict.
* **Cancelling a running statement** (`FbCommand.Cancel()`, a cancelled `CancellationToken`): the statement
  stops with isc_cancelled ("operation was cancelled", raised by the client as `OperationCanceledException`),
  whether it is reading rows, looping in PSQL or waiting for a lock. Its work is undone and its transaction
  goes on; no WHEN handler catches the cancel, not even WHEN ANY; a cancel with nothing running is ignored.
  Not in the corpus (it needs two threads): `CancelTests` holds the cases, measured on Firebird 5.0.4.
* **Connections served while a statement runs**: a long statement on one connection does not hold up the
  others. Their queries, commits and new attachments are answered at once, two long statements take turns,
  and the running statement still reads the data committed when it started (READ CONSISTENCY), whatever the
  others commit meanwhile. `ConcurrencyTests` holds the cases, measured on Firebird 5.0.4.
* **MON$STATEMENTS** lists the statements the clients prepared, with their attachment, text and state: running
  while they execute (the one reading MON$STATEMENTS included), stalled while a cursor waits for the client to
  fetch more (with its transaction and start time), idle otherwise; a freed statement or an ended attachment
  is gone. Like Firebird, a transaction sees the snapshot of its first read of a MON$ table until it ends.
  `MonitoringTests` holds the cases, measured on Firebird 5.0.4. The other MON$ tables are not there yet.
* **Errors** carry Firebird's status vectors: the same GDS codes and arguments (unique/FK/check/not-null
  violations, string truncation, conversion errors, update conflicts, user exceptions, "unsuccessful
  metadata update / CREATE TABLE T failed / ..."), `At line L, column C` positions, and PSQL stack
  traces (`At procedure 'P' line: 3, col: 5`), so the client builds the same messages and SQLSTATEs, and
  `catch (FbException)` logic and PSQL `WHEN SQLCODE/GDSCODE/SQLSTATE` handlers behave the same.
* **Conversions** are ported from Firebird's: text to numbers (hex `0x..` literals, digits accumulated
  in the target's size, half-away rounding), doubles to text (`%g` with as many digits as fit the
  target), dates and times from text (all of Firebird's formats, two-digit years, month names, time
  zone suffixes), and the text of conversion errors.
* **Arithmetic** is Firebird 5's: the result type is planned at prepare (BIGINT at the larger scale for
  + and -, the sum of the scales for * and /, INT128 when a BIGINT is multiplied or divided and for
  SUM(BIGINT)) and evaluated with the same algorithms (int64 division scaling, overflow checks and
  their error codes). INT128 results are described as BIGINT (DataTypeCompatibility 3.0) and fail at
  fetch when they do not fit; literals that fit in 32 bits are evaluated as INTEGER like Firebird's BLR.
* **Strings** follow Firebird's character sets and ICU collations: `UNICODE`, `UNICODE_CI` and
  `UNICODE_CI_AI` compare and sort like ICU (ORDER BY uses the full-strength sort key, equality the
  collation's strength); LIKE, STARTING, CONTAINING, SIMILAR TO, POSITION and REPLACE honour case and
  accent insensitivity; lengths count code points; SIMILAR TO patterns are validated and translated like
  Firebird's (including `SUBSTRING ... SIMILAR`); character set introducers relabel the literal's bytes;
  OCTETS strings pad and trim with NUL and have no case.
* **Database character sets**: a database's default character set (UTF8 unless set otherwise) is the
  one of the text columns, domains, views and stored routines declared without one; DSQL statements,
  EXECUTE BLOCK, literals and casts in them use the connection's, UTF8. Set it with `ALTER DATABASE SET
  DEFAULT CHARACTER SET WIN1252` (it works over a UTF8 connection, on Firebird too), with
  `server.CreateDatabase(name, charset: "WIN1252")` or with a database's `DefaultCharset`; snapshots and
  `Restore` keep it. ASCII, ISO8859_1 and WIN1252 text is transliterated like Firebird does: a character
  they lack fails with "Cannot transliterate character between character sets" when it is stored,
  compared with their text (the other side moves to their character set), concatenated onto it, or
  matched by LIKE, STARTING or CONTAINING. WIN1252 sorts by its bytes (`€` before `À`), UPPER/LOWER keep
  the characters whose case it lacks (`µ`), lengths count its single-byte characters and a cast to
  OCTETS gives its bytes. Such columns are described to the client in UTF8 (with room for four bytes a
  character), as Firebird describes them to a UTF8 connection.
* **Dates and times**: DATEADD (amounts rounded, Firebird's month-end rule, TIME wrap-around),
  DATEDIFF (calendar-field years/months, truncated time units, milliseconds with one decimal), EXTRACT
  (ISO week, part/type checks when preparing), FIRST_DAY/LAST_DAY, date/time arithmetic with range
  checks (`value exceeds the range for valid dates`) and Firebird's rounding of the numeric operand.
* **Rounding** matches Firebird everywhere: casts and assignments round half away from zero on the
  first dropped digit (doubles with Firebird's epsilon), ROUND returns scaled integers even for doubles
  (`ROUND(1.005e0, 2)` is 1.01), TRUNC of doubles uses `modf`, divisions truncate.
* **Predicates** follow Firebird's three-valued logic, with its quirks: ANY/ALL/IN subqueries are never
  UNKNOWN (NOT of one means "is FALSE", and NOT is pushed through AND/OR like Firebird's DSQL does),
  comparing a BOOLEAN with a number or date fails at run time with a conversion error of the other
  operand (the lower-priority operand of a comparison is the one converted), `''` in CASE/COALESCE gives
  CHAR(0), and MAXVALUE/MINVALUE of string literals hit Firebird's truncation error.
* **Aggregates and grouping** follow Firebird's sort: groups and DISTINCT rows come out in key order
  without ORDER BY; among rows with equal keys ('abc' and 'ABC' under UNICODE_CI, 'abc' and 'abc ') the
  shown value, the order in which MIN/MAX/LIST see the rows, and the DISTINCT survivor follow the bytes of
  Firebird's sort records; SUM/AVG DISTINCT add the values in sorted order; SUM(NULL) is CHAR(1); the
  aggregate errors (nested, in WHERE/GROUP BY, ungrouped columns per clause) carry Firebird's codes.
* **Constraints** behave like Firebird's: a UNIQUE key with some NULL segments still conflicts (only
  all-NULL keys may repeat), adding a CHECK does not check the rows already there, ON DELETE SET DEFAULT
  fails when the default is the deleted key, a named constraint names its index, generated index names
  (RDB$PRIMARYn, RDB$FOREIGNn, RDB$n) share one counter, RDB$CHECK_CONSTRAINTS lists the NOT NULL,
  CHECK and referential-action rows, and the DDL errors (second primary key, duplicate key columns,
  referenced keys, constraint columns changing type, unknown constraints) carry Firebird's codes.
* **Metadata** in the RDB$ tables follows Firebird 5: system columns have Firebird's types and
  nullability; RDB$FIELDS has Firebird's sub types, precisions (0 for plain integers), collation ids
  and NULLs, column defaults sit in RDB$RELATION_FIELDS and domain defaults/checks in RDB$FIELDS, all
  sources keep the text as written (`default 'x'`, `check (value > 0)`, trigger source from AS);
  RDB$VIEW_RELATIONS, RDB$DEPENDENCIES (of views, procedures, functions and triggers: the tables, views
  and procedures and the columns they read or write, NEW/OLD columns, procedures executed, functions
  called, sequences, exceptions, domains and TYPE OF COLUMN), RDB$FUNCTION_ARGUMENTS, COMMENT ON descriptions,
  trigger type codes for multi-event triggers, expression index sources, and field positions that
  keep their gaps after a column is dropped. NUMERIC/DECIMAL take precisions up to 38 (INT128).
  ALTER COLUMN TYPE follows Firebird's rules (no narrowing, no text to number, text keeps its length)
  and the DDL errors (missing or duplicate objects and columns, domains in use, columns used by
  views, bad lengths and scales) carry Firebird's codes. Like Firebird, DROP and RECREATE of a table,
  view, procedure, function, sequence or exception, and ALTER TABLE ... DROP of a column, are refused
  while something in RDB$DEPENDENCIES still depends on it ("cannot delete / COLUMN T.C / there are n
  dependencies": a table's or view's columns are checked one by one, in order, then the object; a
  table's own triggers go with it, but count when one of its columns is dropped), and a column something
  depends on cannot be renamed.
* **Joins and subqueries**: USING/NATURAL columns are COALESCE(left, right) when unqualified (and in
  `*`), the null-extended side of an outer join is described as nullable, ON conditions only see the
  sources joined so far, and ambiguity, alias-conflict, USING, derived-table column list and column count
  errors carry Firebird's codes and arguments (`Ambiguous field name between table R and table L`).
* **Window functions** (Firebird 3-5): ranking, LAG/LEAD (typed by their expression), FIRST_VALUE/
  LAST_VALUE/NTH_VALUE [FROM FIRST | LAST], aggregates over partitions, the default frame, ROWS and RANGE
  frames with offsets (RANGE needs a single ORDER BY value; NULLs frame their NULL peers), named windows
  (`WINDOW w AS (...)`, `OVER w`, `OVER (w ORDER BY ...)`), and Firebird's argument and grammar errors.
* **Ordering and limits**: rows with equal ORDER BY keys come out in Firebird's sort-record order (e.g.
  INTEGER ties by their little-endian bytes, so -1 after 5); NULLs first ascending; UNION orders by
  positions only and keeps the last of duplicate rows; FIRST/SKIP/ROWS/OFFSET/FETCH follow Firebird's
  grammar (FIRST is a column name without a value, OFFSET/FETCH take literals or parameters) and
  runtime (NULL means 0 rows, negative values fail at execute, FIRST/SKIP cannot mix with ROWS/OFFSET).
* **Parameters** are typed from their context (assignment target, other side of a comparison, CAST,
  function arguments); in the select list an operator on an untyped parameter fails like Firebird
  (`Data type unknown`, `Invalid data type for multiplication`). Parameters inside an expression follow
  Firebird's two steps: the expression is first described with them unknown (the known operand wins,
  BIGINT and NUMERIC(10-18) becoming DOUBLE PRECISION), then they take a context's descriptor: a
  system function argument's own (`abs(d - ?)` is DOUBLE PRECISION for a NUMERIC(15,2) `d`), the
  COALESCE/DECODE list type, the other IIF/searched CASE branch, or the assignment target. CAST,
  aggregates and plain select items leave them unknown.
* **Describe information** follows Firebird 5's rules: result types of expressions (NUMERIC vs DECIMAL,
  storage size and scale of arithmetic, CASE/COALESCE/UNION common types, built-in functions), NULLABLE
  flags, and the names, relations and field names clients see (a UNION column is named only when its
  first branch has an alias, a column, a literal or an aggregate there).
* **Client paths verified**: FbConnection/FbCommand/FbDataReader (parameters, blobs, GUIDs,
  booleans, output parameters, multiple open readers), FbTransaction (savepoints, isolation, wait
  options), FbConnection.CreateDatabase/DropDatabase, Dapper, EF Core (EnsureCreated, Migrate with
  the migration lock, queries, SaveChanges, transactions, raw SQL).

## Fail fast

Anything not implemented raises an error such as
`Fakebird: unsupported feature: PACKAGE` instead of silently doing something different.
Not supported: packages, database (ON CONNECT/TRANSACTION) triggers, DDL triggers, events,
the services API (backup/restore), external tables/functions, WHERE CURRENT OF, the DECFLOAT type
(Firebird 4), DML on views.

## Differences from a real server

* DDL is applied immediately (not transactional) and is never cached as a plan. Firebird applies it at
  commit: there a new CHECK or FOREIGN KEY is not enforced until the transaction commits, and a FOREIGN
  KEY or UNIQUE added over violating rows fails at commit, while Fakebird fails the statement. The same
  goes for a DROP that something still depends on: the same error, at the statement instead of the commit.
* Statement results are materialized at execute time (errors of a SELECT are still reported on
  the fetch, like Firebird: an error discards the rows of its fetch batch; WHERE conditions that depend on no table, such as an uncorrelated
  singleton subquery, fail at execute, also like Firebird).
* NO ACTION foreign keys are verified at the end of each statement.
* A cancel (op_cancel) is noticed every 16384 rows read or PSQL loop iterations, and every 100 ms of a lock
  wait. `fb_cancel_abort` (Firebird ends the attachment) closes the connection; FirebirdClient never sends
  it.
* One statement runs at a time per database: a running statement lets the other connections in every
  16384 rows read or PSQL loop iterations (the points where it notices a cancel), so they wait a fraction of
  a millisecond of its work, not for its end. A statement that runs long between those points (a big sort,
  say) still holds them up.
* MON$STATEMENTS lists only statements prepared over the wire (not the in-process `RunScript` and the like),
  and leaves MON$STAT_ID, MON$EXPLAINED_PLAN, MON$STATEMENT_TIMER and MON$COMPILED_STATEMENT_ID null. A cursor
  is stalled until the client fetches its last row; Firebird's server reads a few rows ahead of the client, so
  there a small result whose rows it has all read already is idle.
* DDL fails with `object ... is in use` while a statement of another connection runs, whatever objects the
  statement uses; Firebird 5 refuses only DDL on an object the statement uses (`object TABLE "T" is in use`).
* Connections talk UTF8 (`Charset=UTF8`) or NONE; other connection character sets are refused. A NONE
  connection exchanges the bytes of ASCII/ISO8859_1/WIN1252 text untransliterated, as Firebird does (a binary
  blob moved into a WIN1252 text blob reads back as its original bytes there). Text is kept as Unicode: a NONE value is not its raw bytes (comparing it with WIN1252 text compares
  characters), and WIN1250/WIN1251 are labels only (no transliteration, code point order).
* Time zone rules are the bundled tz data (2026e), which can differ from the ICU data of a Firebird build
  where rules changed since; regenerate it with `tools/gentzdata.py` (see its header) for a newer release.

## Checking against a real Firebird

The corpus in `tests/Fakebird.Tests/Corpus/*.sql` is run against Fakebird and compared with the output
of a real Firebird 5 (configured with `DataTypeCompatibility = 3.0`, session time zone `Etc/UTC` as in the
docker image) recorded in `*.fb5c3.out`: column
names, client types, describe information (size, precision, scale, nullability, base table and column),
values, rows affected, and errors (the whole status vector and the message). The comparison runs in
every `dotnet test`, no server needed. A corpus file looks like this:

```sql
-- @setup                        (run first, each statement committed)
create table t (id integer primary key, s varchar(10));
-- @case                         (one statement per case; PSQL is fine)
select * from t
-- @case params: [1, "abc"]      (positional parameters as a JSON array)
insert into t values (?, ?)
-- @conn B                       (switch connection; cases run on A by default)
-- @tx snapshot nowait           (restart the current connection's transaction with options:
--                                read_committed, snapshot, consistency, wait, nowait, timeout N, read_only)
-- @commit                       (or @rollback)
-- @ddl                          (a case committed at once, like isql's autoddl: its result is the error
drop table t                     of the statement or of the commit, where Firebird checks dependencies)
```

The golden files are text recorded once, so a case must not print the current date or time: compare
it instead (`cast(t as timestamp) = current_date + t`) or describe it with `where 1 = 0`. Nor may it depend
on today's date indirectly: a TIME WITH TIME ZONE of a region read as TIME (DataTypeCompatibility 3.0) is
converted at the current date, so such cases use a region without daylight saving (`Asia/Kolkata`).

To check the golden files against a real server, or to record new ones, run Firebird 5 in docker:

```
docker run -d --name fakebird-fb5c3 -p 127.0.0.1:3053:3050 -e FIREBIRD_ROOT_PASSWORD=masterkey \
  -e FIREBIRD_CONF_DataTypeCompatibility=3.0 firebirdsql/firebird:5
export FAKEBIRD_FB5C3_CS='DataSource=127.0.0.1;Port=3053;Database=/var/lib/firebird/data/{db}.fdb;User=SYSDBA;Password=masterkey;Charset=UTF8'
dotnet test tests/Fakebird.Tests --filter CorpusTests                      # real == golden == Fakebird
FAKEBIRD_RECORD=1 dotnet test tests/Fakebird.Tests --filter CorpusTests    # rewrite the golden files
```

A missing golden file is recorded automatically when the server is configured.

GitHub Actions (`.github/workflows/test.yml`, Ubuntu) runs `dotnet test` on the whole solution for every
push to `main`/`dev` and every pull request, and a second job runs `tests/Fakebird.Tests` again against a
`firebirdsql/firebird:5` service container configured as above, so the golden files are checked against a
real server too.

To explore, put statements in a file (corpus format, or one statement per line run after the setup of
`basics.sql`) and set `FAKEBIRD_PROBE=/path/to/file`: the `Probe` test prints the answers of every
configured server and of Fakebird, marked SAME or DIFF. Besides `FAKEBIRD_FB5C3_CS` it uses
`FAKEBIRD_FB5_CS` (native Firebird 5, e.g. `firebirdsql/firebird:5` without the setting, on port
3052) and `FAKEBIRD_FB3_CS` (e.g. `jacobalberty/firebird:v3`) for comparison.

Error codes, SQLCODEs, SQLSTATEs and message texts come from Firebird's own message files:
`tools/genmsg.py <firebird>/src/include/firebird/impl/msg > src/Fakebird/FbMessages.g.cs` (that
generated file stays under Firebird's Initial Developer's Public License, see its header). The types and
nullability of the system tables' columns come from Firebird's relation definitions:
`tools/gensys.py <firebird>/src/jrd > src/Fakebird/Engine/SystemSchema.g.cs` (same license), and the
time zone list (whose order fixes the zone ids) from its `TimeZones.h`:
`tools/gentz.py <firebird>/src/common/TimeZones.h > src/Fakebird/Types/TimeZoneList.g.cs`. The rules of
those zones come from the IANA tz data compiled by `zic` (its header has the commands):
`tools/gentzdata.py <zoneinfo> > src/Fakebird/Types/TimeZoneData.bin`.

## Loading a real-world schema

`dotnet run --project bench/Fakebird.Bench -- script create.sql patch.sql ...` runs the scripts
in-process, continues past errors and prints the distinct failures with a sample statement each:
the quickest way to find what a new schema needs. `... -- restore create.sql patch.sql ...` builds a
template from the scripts and prints the time and the bytes allocated by a `Restore` of it, the cost
paid before every test.

## Debugging

Set `FAKEBIRD_LOG=1` (stderr) or `FAKEBIRD_LOG=/path/to/file` to log every failed statement with
its SQL text and error, or pass `FakebirdOptions.Log`.

## Layout

```
src/Fakebird/Sql       lexer, AST, recursive-descent parser (DSQL + PSQL)
src/Fakebird/Types     SqlType, Value, conversions and comparisons
src/Fakebird/Compile   binder/compiler: name resolution, type inference, join planning
src/Fakebird/Exec      expression nodes, relational operators, DML pipeline, PSQL runtime
src/Fakebird/Engine    catalog, storage (row versions, indexes, COW), transactions, DDL, RDB$ tables, backups
src/Fakebird/Wire      Firebird wire protocol (versions 10-12) server
tests/Fakebird.Tests   engine, wire, SQL feature, client behaviour, Dapper and EF Core tests
tests/Fakebird.Tests/Corpus   SQL corpus with the golden output of a real Firebird 5
tools/genmsg.py        generates FbMessages.g.cs from Firebird's message files
tools/gensys.py        generates SystemSchema.g.cs (system table columns) from Firebird's relations.h
tools/gentz.py         generates TimeZoneList.g.cs (zone names and ids) from Firebird's TimeZones.h
tools/gentzdata.py     generates TimeZoneData.bin (zone rules) from the IANA tz data
samples/               ASP.NET Core API + WebApplicationFactory tests using Fakebird
bench/                 throughput checks through the real client
.github/workflows      CI: dotnet test, and the corpus against a real Firebird 5
```
