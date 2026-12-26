# Changelog

Versions follow `major.minor.patch`. Before 1.0.0, a minor version may change the config or the commands.

## 0.1.3 (2026-12-26)

- Fixed a serious leak: an XQuery path in `.value()`, such as `sql:column(...)`, could read masked, free-text and denied columns in clear. Only the paths used to join strings are allowed now. All earlier versions are affected.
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
