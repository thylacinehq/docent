# Docent v1 design

Target: 2027-01-01. SQL Server only, .NET 10, MCP over stdio. It reduces risk; it does not remove it.

## Request path
MCP tool call -> gate (ScriptDom, fail closed) -> runner (rollback-only) -> masker -> audit (on disk) -> reply with rows and a receipt (SQL, tables used). Rejections are audited too.

Contracts: `src/Docent.Core/Contracts.cs`.

## Parts
| Project | Holds |
|---|---|
| Docent.Gate | query gate, column rules, result masker, PII packs |
| Docent.SqlServer | catalog, preflight, runner, least-privilege script |
| Docent.Server | CLI, config, MCP tools, audit log, data dictionary |
| tests/Docent.Attack.Tests | bypass and canary tests written from the rules, not from the code |

## Gate rules
- One statement, SELECT only. No INTO, OPENROWSET, OPENQUERY, OPENDATASOURCE, linked-server or cross-database names.
- Locking hints are rejected. NOLOCK is rejected unless `allow_nolock: true`.
- Functions come from an allowlist.
- Denied tables are rejected anywhere, including through views and synonyms. Unresolved objects are rejected.
- Denied columns reject any reference, including `*`.
- Masked columns are allowed only as bare projections. Opt-in `allow_group_by_masked` also allows GROUP BY when the column is projected; values then come back as stable keyed labels. This reveals frequency, so use deny for low-variety columns.
- Supported SQL Server versions are the ones CI runs (aim: 2017, 2019, 2022, 2025).

## CLI
- `docent serve --config docent.yaml` (refuses to start unless preflight passes)
- `docent check --config docent.yaml` (prints the permission report)
- `docent init` (prints the least-privilege login script)
- `docent verify-audit <file>`

The connection string comes from the environment variable named in the config (default `DOCENT_CONNECTION`).

## Why someone would switch
The goal is a commercial product that beats what SQL Server users can get today, on one ground: safe free-form querying of an ERP, with proof for the person who approves it.

- Masking that holds up against a published attack suite, with India (and UAE) PII recognisers.
- Real ERP SQL is not falsely rejected.
- `docent report`: a proof pack for the approver (permission report, policy hash, masking self-test, data-flow note, audit verification).
- Install in minutes: one self-contained binary for Windows and Linux, and `docent init` writes the config and login script.
- Right answers: a hand-edited data dictionary and a receipt on every reply.

No claim of "better than X" is published until it has been run against X.

## Done means
`dotnet test` passes, including live tests against SQL Server 2022 in a container; the canary PII never appears in any reply or error; Claude Code answers a question on a demo database.

## Not in v1
Postgres, MySQL, HTTP mode, OAuth, Docker image, licence keys, payments, website.
