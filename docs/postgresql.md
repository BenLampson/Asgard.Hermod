# PostgreSQL

PostgreSQL uses independent protocol and WPF modules, registered by
`AddPostgreSql()` and `AddPostgreSqlUi()`. Npgsql owns the wire protocol; the
existing shared controls provide the wizard, query editor, grid, workspace
windows, connection overlay and field dialogs.

## Connections and databases

The connection wizard supports direct TCP and SSH forwarding. The default port
is 5432 and the initial database is `postgres`. Verified TLS is the default;
system trust or a custom CA and optional client certificate can be configured.
Database and SSH credentials use the existing encrypted configuration storage.
Hosting brands remain display metadata and do not alter the connection route.

Connection failures report a localized cause, actionable checks and a stable
diagnostic code. Where PostgreSQL supplies a valid SQLSTATE, it is shown without
the server's raw message. DNS, network, authentication, database, certificate
and server availability failures are distinguished when the underlying error
provides that evidence. An SSH failure is reported as an SSH-stage failure.
If a server rejects TLS negotiation, authentication has not started. Enable
TLS on the server where possible; disabling TLS is an explicit choice for a
trusted network and leaves database traffic unencrypted. Hermod never silently
retries without TLS. Error diagnostics do not include passwords, connection
strings, certificate paths or raw server responses.

The instance catalog opens script Session workspaces using explicitly included
databases of the same instance. One eligible database is used directly; multiple
databases require selection, with an explicit Select all action. A Session retains
at least one database. Scope changes and removal confirmations follow the shared
[Session rules](mysql.md#database-catalog-and-script-sessions). Databases contain schemas, and
schemas contain tables, views, routines and their metadata. Object identity
includes database, schema, kind and original name. Each expanded branch automatically
fetches all pages; a failed read retains the previous complete branch and offers retry.
Filtering searches loaded objects without scanning the server. Select an object in
the tree with one click, then double-click it or press Enter to open it. Opening a
table by name is available when directory listing is restricted.

Every query tab has a separate physical connection and transaction context.
PostgreSQL connections belong to one database: opening another database creates
a new connection. Changing a tree selection does not change an existing query's
database. Cross-database access requires server-side facilities configured by
the user; Hermod does not emulate MySQL's `USE` statement.

## SQL and results

Ctrl+Enter runs selected SQL or the statement at the caret; Ctrl+Shift+Enter runs
the document. The parser handles PostgreSQL double-quoted identifiers, escape
strings, tagged dollar quotes, nested block comments and SQL `BEGIN ATOMIC`
bodies. String escaping follows the connected server's
`standard_conforming_strings` setting. SQL files are local documents; saving a
file does not execute it.

Completion uses PostgreSQL keywords and the current database's loaded metadata.
The execution-plan action requests `EXPLAIN (FORMAT JSON)` for one statement;
it does not add `ANALYZE`. Plans and query results use the existing result view.

Results preserve duplicate names by column ordinal. Query previews are bounded
to 1,000 rows or 10 MiB. Table pages use an explicit page size and a parameterized
filter, shown on demand from the table toolbar. Removing a filter respects
unsaved changes and collapses its editor. Reaching a query preview limit stops
the remaining batch. Cancellation
does not undo completed statements; an explicit transaction can be rolled back.
No connection silently reconnects or replays SQL.

Table browsing permits edits only with a verified base table, a complete primary
key, supported complete values and UPDATE permission. Views and arbitrary SQL
results remain read-only. Changes stay in the local grid until explicitly saved
through a dedicated writer connection. Saving locks and compares the original
row before applying changes in one transaction. Conflicts retain drafts. An
unconfirmed dispatched write blocks retries until reconnect-and-verify resolves
the outcome. SQL NULL, empty text and binary bytes remain distinct.

The optional independent assistant shares the separate Agent module and local system
settings with MySQL. The caption Agent action restores a separate nonmodal window
bound to its original script Session. Its X hides it while retaining conversation,
draft, task and position. Switching the active Session cannot redirect an existing
window. New conversation keeps a bounded in-memory history; source closure leaves
history readable and disables new actions. The database explorer
can be collapsed and restored while retaining expanded branches and selection.
Conversations belong to script Sessions, including their
object views. It receives PostgreSQL dialect and bounded metadata only for databases
in the current Session, along with explicitly selected editor SQL and result samples.
Changing scope invalidates earlier execution suggestions and stops forwarding old
scope conversation to the model; visible history is retained until confirmed clearing. Suggested SQL can be inserted into the editor or explicitly executed
through the active query session. API keys are held only in process memory.

## Compare and sync databases

Open **Database → Compare and sync databases**. Choose the source connection, database
and schema on the left and the target on the right. Both sides can belong to the same
PostgreSQL instance. The arrow at the top shows the chosen direction. Use the swap
button to reverse it.

Choose **Options** to set the comparison scope and click **Compare**. Check the
tables, column additions and per-table data changes to sync. **Preview selected
changes** shows only those operations and their DDL or row counts. Use **Back** to
adjust the selection or **Sync to target** to confirm and execute it. The result
page reports the outcome and offers a fresh comparison.

On the connection page, **Save profile** and **Load profile** reuse the endpoints,
schemas and options. Returning there after selecting changes also lets you save the
checked objects. Loading a profile leaves comparison and execution under user control.

Structure sync creates ordinary heap tables with supported built-in column types,
primary keys and unique constraints. It can reproduce identity definitions and
their sequence options, and append selected eligible nullable columns. Selected columns are appended in source order within each batch. A column skipped and appended later can have a different physical position on the target.
Differences involving existing column types, foreign keys, standalone indexes,
computed columns or user-defined expressions require review in SQL. Before applying
structural changes, Hermod locks the existing target tables and rechecks their
definitions. All reviewed PostgreSQL DDL runs in one transaction. A failure
rolls back every structural change in that batch.

Data sync matches rows by the complete primary key, including composite keys.
Applying a preview inserts missing rows and updates changed values. Rows present
only on the target are retained. Data comparison requires matching structures.
For a table created or extended by structure sync, compare again to preview its
rows. Each side of a table comparison is limited to 1,000 rows and 10 MiB.

A data write reacquires table locks and rechecks the reviewed rows in one target
transaction. Tables with row security, triggers, identity or serial columns, or
keys whose values cannot be matched unambiguously are excluded from automatic
data writes. Temporal values, intervals, JSON and arbitrary-precision decimals
use PostgreSQL's text input and output with fixed session settings so values
such as timestamp infinity and microseconds survive the transfer.

## Verification

The xUnit v3 protocol tests cover syntax boundaries, configuration, safe errors
and filters; WPF tests cover workspace context and interaction. Optional live
tests use a disposable local PostgreSQL server selected explicitly through
`HERMOD_POSTGRESQL_TEST_PORT`. Do not point these tests at production data.
Run the solution Release build, format verification and related tests before
committing. All application text is provided in English and Simplified Chinese.

PostgreSQL lexical behavior follows the official
[SQL lexical structure documentation](https://www.postgresql.org/docs/current/sql-syntax-lexical.html).


The production Agent confirms explicit SQL execution inside the original suggestion
card with a single-use approval. It shows the full statement and frozen original Session/target, remains
expanded while pending and keeps the task busy. Decline, Insert into editor,
Stop, source closure or a database/scope change cannot dispatch that operation.
The original Session validates its revision again after confirmation and owns
the query cancellation. A stop after dispatch leaves an unknown-outcome record;
an uncooperative late result cannot replace it or automatically repeat the SQL.

SQL suggestion approval now expands inside the original suggestion card. The same
card retains the frozen target, execution status, safe result summary and bounded
first-result preview. Successful execution is labeled Executed; subsequent dispatch
uses Run again and always requires a fresh approval. Rejected, canceled, failed and
unknown outcomes remain distinct. Unknown outcomes cannot be retried from that
suggestion. Approval and completion do not append chat messages or scroll to the
conversation end. New chat messages follow the end only while the reader is already
there; reading earlier messages preserves the viewport.
