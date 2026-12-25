# Changelog

Versions follow `major.minor.patch`. Before 1.0.0, a minor version may change the config or the commands.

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
