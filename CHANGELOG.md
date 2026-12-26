# Changelog

Versions follow `major.minor.patch`. Before 1.0.0, a minor version may change the config or the commands.

## 0.3.2 (unreleased)

Existing configs and audit logs need no change.

- The report now shows `allow_index_order_leak: true` as a weakened protection, and its policy hash includes it. A policy without it hashes as before; one with it gets a new hash. `docent check` names the affected tables when the key is on, instead of saying nothing.
- The report no longer says Docent is started on the machine it runs on: it covers both a local start and SSH.
- The report and README say what prompt injection from database text can do, and that Docent cannot enforce its untrusted-data marking.
- Third-party licence notices are in `deploy/THIRD-PARTY-NOTICES.txt`. Publishing copies the file beside the program, and `install.sh` installs it.

## 0.3.1 (unreleased)

Fixes from a stress test. Existing configs and audit logs need no change.

- SQL Server: a login blocked from viewing definitions is now refused, and hidden permission rows no longer hide a column it can change.
- Memory: every value and column name, empty or NULL, now counts at least 4 against `max_chars`, so results made of them are cut off like any other. New key `max_columns` (default 500) refuses wider results, and a reply that is too large once written as JSON is not sent and is recorded as failed. A result can now be cut a few rows earlier than before.
- A query is recorded twice: an intent entry before it runs and its outcome after. If the intent cannot be written, the query is not run. Both carry the same `call` value, and the activity page shows them as one.
- One writer per server writes waiting entries together, and reading the log (`dashboard --watch`, `verify-audit`) no longer holds the write lock while it reads.
- A write that fails (a full disk) is removed again, so it no longer stops every later call. For a line left incomplete by a killed process there is `docent repair-audit <log>` (`docent-admin repair-audit <name>` in the install kit). It removes only that piece, keeps its bytes beside the log and records the repair.
- `serve` handles SIGTERM and SIGHUP: running queries are cancelled and recorded before it exits. The same happens when the client closes its input.
- New key `max_concurrent_queries` (default 8). One more query is refused as busy instead of waiting.
- A refused query is stored as its first 2,000 characters and the SHA-256 of the whole. A request line over 1 MiB is not read.
- SQL Server: faster start on large schemas. Columns are read once, and the permission check asks about single columns only where one has a permission of its own.

## 0.3.0 (unreleased)

- MySQL 8.0.19 and newer is supported: set `engine: mysql`, or run `docent init --engine mysql`. It is the newest and weaker than the SQL Server support; the README lists where. MariaDB is not supported and is refused. Existing configs need no change.
- MySQL has the protections listed under 0.2.0: changed tables stop queries until a restart, tables indexed or partitioned on a protected column are refused, and `UNION ALL` and grouping over protected columns cannot turn row order or a type conversion into a way to read them.
- On every database, rows that are reordered to hide masked values now count values as tied ignoring accents and character width, as well as case.
- Unsigned integers are scanned like other integers, as amounts and not as text.

## 0.2.0 (unreleased)

- PostgreSQL 15 and newer is supported: set `engine: postgres`, or run `docent init --engine postgres`. It is newer than the SQL Server support and weaker in places; the README lists where. Without `engine:` a config still means SQL Server, and existing configs need no change.
- `docent init` takes `--engine`, and `docent-admin add-level` in the install kit does too.
- Fixed a serious leak: masks are applied by column position from the schema read at startup, so after columns changed, `SELECT *` could return a masked column in clear. A query on anything changed since startup now returns nothing until Docent is restarted.
- Fixed a serious leak (SQL Server): `UNION ALL` with a column of another type could return a free-text mobile number in full, or the end of a masked binary value.
- Fixed leaks through row order (an index on a protected column, ties in `UNION ALL`, groups of a masked column). New key `allow_index_order_leak`; by default such tables are refused on SQL Server.
- Where a result is cut at `max_chars` no longer depends on how long masked values are.
- `docent serve` no longer writes object names, paths or server details to stderr; they go to `docent-serve.log` beside the audit log.

## 0.1.3 (2026-12-26)

- Fixed a serious leak: an XQuery path in `.value()`, such as `sql:column(...)`, could read masked, free-text and denied columns in clear. Only the paths used to join strings are allowed now.
- `GO` is refused, because SQL Server would run it as a procedure call.
- The install kit's `docent-admin` refuses names that contain a line break.

## 0.1.2 (2026-12-26)

- Fixed a leak: `SELECT DISTINCT` inside `EXISTS`, followed by `OFFSET`, showed whether rows shared a masked or free-text value. `DISTINCT` on such columns is now rejected there too.
- The login script now also denies the denied tables and columns in SQL Server. `docent init` writes it from the deny lists in an existing `docent.yaml`. Because of this, a synonym over a table with a denied column can no longer be queried.
- `docent check` lists where the database's `DENY`s no longer match the config.
- The AI is told how to count rows of a table with a denied column, and to state period, exclusions and units and to ask about ambiguous words.
- Demo data: no godown goes below zero, purchase bills are spread through the month, and the closing stock answer (q15) is no longer 2 paise short.

## 0.1.1 (2026-12-25)

- Fixed: on SQL Server 2019 and earlier, a view over a graph table listed hidden columns, which could move a mask onto the wrong column.
- Added the demo database's `docent.yaml`, which 0.1.0 left out.
- Fixed a test that needed SQL Server 2022.

## 0.1.0 (2026-12-25)

First version. Pre-release: not run on Windows or against a real ERP.

- MCP server over stdio for Microsoft SQL Server, with `list_tables`, `describe_table` and `run_readonly_query`.
- Query check on ScriptDom; denied, masked and free-text columns.
- Refuses to start if the database login can write.
- Row, size, time, lock and estimated-cost limits.
- Hash-chained audit log, approver report and activity page.
- Data dictionary with join paths and example queries.
- Demo ERP database with report queries and month-end questions.
