# Market and technical research, 2026-12-20
Tags: V = VERIFIED (read the source or ran it), A = ASSUMED / secondary / from memory.

## Headline
1. The crowded part is "read-only + SELECT gate". The empty part is "SQL Server + arbitrary SELECT + masking that survives attack + India PII + proof for the approver". One brand-new rival (mssql-readonly-mcp) is close on SQL Server safety but has no masking.
2. Do not trust any SQL parser in Node for T-SQL. I ran node-sql-parser on T-SQL: it rejects valid ERP SQL. Use ScriptDom (.NET sidecar) for T-SQL and libpg-query for Postgres.
3. The DB login is the real boundary. The gateway proves it at startup and refuses to run if it can write.

## 1. Competitors (stars via GitHub API, 2026-12-20)
| Tool | License | DBs | Safety | Activity | Gap |
|---|---|---|---|---|---|
| Microsoft SQL MCP Server (in Data API builder) V | MIT | MSSQL (+PG/MySQL via DAB) | RBAC, field-level, OTel, caching. Deliberately NO free-form SQL ("intentionally doesn't support NL2SQL") | 1.6k stars, pushed 12-18 | Needs per-entity JSON config; no ad-hoc SELECT, no masking, no audit file. Great for apps, poor for "ask my ERP anything" |
| DBHub (Bytebase) V | MIT | PG, MySQL, MSSQL, Oracle, MariaDB, SQLite | readonly flag ("a guardrail, not a permission boundary"), row/timeout | 4.2k, active | No masking, no audit (README points to Bytebase) |
| Google MCP Toolbox V | Apache-2.0 | PG, MySQL, MSSQL + GCP | OTel only; README shows no read-only/masking/audit | 17.3k, active | Governance absent; tools defined by YAML |
| Bytebase platform V | NOASSERTION (mixed) | most | per-agent identity, masking, audit, change requests | 14.8k, active | Heavy platform, vendor pitch against raw MCP servers; not a drop-in |
| mssql-readonly-mcp (oguzhanpisgin) V | MIT | MSSQL 2019-2025 | ScriptDom allowlist, refuses to start if login has extra rights, hash-chained audit + verify-audit, row/char/time caps, lock wait + deadlock victim | 0 stars, pushed 12-17, .NET 10, one maintainer | No masking, Windows/non-container untested. Closest threat |
| Calame V | Apache-2.0 + BUSL (ee/) | PG, MySQL, SQLite, MSSQL | read-only default, PII masking, audit export, row scoping, OAuth 2.1 | 5 stars | Profile-based, unclear if free SQL |
| pii-safe-db-mcp V | MIT | MySQL, PG only | 3-layer read-only, AST policy, taint through aliases/CTEs, PAN/Aadhaar(Verhoeff)/GSTIN/IFSC/UPI | small | No SQL Server. Already owns "India PII" on PG/MySQL |
| sql-safe-mcp V | MIT | MSSQL, MySQL, MariaDB | single SELECT, configured PII columns -> tokens | 0 stars | No Aadhaar/PAN recognisers |
| sanitized-db-mcp V | MIT | PG only | pglast AST rewrite, column allowlist, function allowlist, JSON audit | 1 star, stale since 03-26 | PG only |
| Midplane A (npm 0.26.3 MIT V; repo path 404) | MIT | PG | Postgres parser, YAML policy, masks inside query, cloud dashboard invite-only | active on npm | PG only per listings |
| CentralMind gateway V | Apache-2.0 | many | PII plugin | 551, last push 2025-07 | Stale |
| SqlAugur, alyiox/mcp-mssql, coston/mssql-read-only-mcp V/A | MIT/none | MSSQL | AST SELECT-only / hint-based | 2-12 stars | No masking |

NOT done by anyone I found: (a) SQL Server + masking + hash-chained audit + startup write-proof in one tool; (b) PAN/Aadhaar masking on SQL Server; (c) masking that is tested against attacks and ships the attack suite; (d) an exportable "proof pack" for an approver; (e) offline-licensed, zero-egress self-hosted.

## 2. Parsers (I ran them: node-sql-parser 5.4.0, pgsql-ast-parser 12.0.2, libpg-query 18.3.0) V
- node-sql-parser transactsql: OK on TOP, WITH (NOLOCK), CTE+window, CROSS APPLY, PIVOT, FOR JSON/XML, OFFSET/FETCH, 4-part names. FAILS on OPENROWSET(BULK...), TRY_CAST, STRING_AGG ... WITHIN GROUP, mixed UNION ALL + EXCEPT, EXEC. OPENROWSET(provider form) parses as a plain function in FROM, so you must deny by name. `SELECT INTO` parses (into field populated), `SELECT 1; DROP` parses as 2 statements (good for detection).
- pgsql-ast-parser: FAILS on WITH RECURSIVE, SELECT INTO, dblink in FROM, TABLESAMPLE, COPY, GROUPING SETS. Reject.
- libpg-query (PG's real parser in WASM): parsed all 20 cases including COPY, INTO, dblink. Use it. 13-17 lines are parse-only; 18.x has full API (A, from README search).
- T-SQL: nothing in Node is production-grade. ScriptDom (.NET) is what the rival uses. Ship a self-contained single-file ScriptDom sidecar, talk over stdio JSON. sqlglot tsql dialect via subprocess: A, untested, and Python is an install burden for SMEs.
- Fail-closed rule: parse error = reject, never "run it anyway". Cost: false rejections (node-sql-parser would block TRY_CAST in real ERP reports). ScriptDom fixes that. The parser is layer 1; DB grants are layer 2.

## 3. DB-layer enforcement
Postgres
- default_transaction_read_only is overridable by the session: the SET TRANSACTION docs show a session default of READ ONLY overridden with `SET TRANSACTION READ WRITE` V. So it is a guardrail, not a boundary. Boundary = role has SELECT only (or pg_read_all_data, PG14+ A: page does not state version; V that it grants read-all and does not bypass RLS), no CREATE, no pg_read_server_files/pg_execute_server_program.
- PG15 removed CREATE on public from PUBLIC, upgrades keep old perms, so `REVOKE CREATE ON SCHEMA public FROM PUBLIC` is needed on older/upgraded clusters V.
- Also wrap each query in BEGIN READ ONLY + SET LOCAL statement_timeout; per-role `ALTER ROLE ... SET statement_timeout` A. Audit EXECUTE on write-capable functions (PUBLIC has EXECUTE by default) A.
SQL Server
- No session read-only. ApplicationIntent=ReadOnly is only a routing hint, enforces nothing standalone V (Bytebase page, vendor source).
- Startup proof V/A: HAS_PERMS_BY_NAME(db_name(),'DATABASE','ANY') and per-permission checks (INSERT/UPDATE/DELETE/ALTER/EXECUTE, CONTROL SERVER, UNMASK), IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'), and loop all tables with HAS_PERMS_BY_NAME(...,'INSERT'). HAS_PERMS_BY_NAME returns effective permission (groups, roles, DENY) V. Refuse to start on any hit.
- Resource Governor is Enterprise/Developer only until SQL Server 2025, Standard gets it in 2025 V. SME ERPs are mostly Standard, older: do not rely on it. Enforce in gateway: query timeout + KILL spid, LOCK_TIMEOUT, DEADLOCK_PRIORITY LOW (rival does bounded lock wait V).
- NOLOCK == READ UNCOMMITTED: dirty reads V. SNAPSHOT/RCSI need a DB option change (RCSI change needs exclusive moment) V, which no SME will allow on a live ERP. Default to READ COMMITTED + short lock timeout; NOLOCK as flagged opt-in; best option is pointing at a restored backup/replica.
- OPENROWSET/OPENDATASOURCE ad hoc access is off by default V (Msg 7415). Still deny in parser and verify the server option at startup.

## 4. Masking/denylist bypass classes and defenses (defensive design; A unless noted)
- Bypass classes: functions that rewrap a masked value (concat, substring, row_to_json/to_jsonb, FOR JSON/FOR XML), whole-row references (`SELECT t FROM t`, `t.*` through subquery/CTE alias), inference via WHERE/JOIN/ORDER BY (a masked column used as predicate leaks by yes/no; Bytebase claims it blocks this V as claim), error messages echoing values, views/synonyms/4-part linked-server names/OPENQUERY hiding the base table, stored-prompt injection through data (Supabase case V: prompt injection stays the top risk even read-only; Willison "lethal trifecta" V).
- Defenses, in order: (1) column lineage through CTEs/subqueries/aliases (rival pii-safe-db-mcp does "taint tracking" V); (2) function allowlist, JSON/XML serializers and whole-row refs denied on tables with masked columns (sanitized-db-mcp uses allowed_functions V); (3) masked columns forbidden in WHERE/JOIN/GROUP/ORDER by default; (4) value-pattern masking on the RESULT as a second net (PAN regex, Aadhaar 12-digit + Verhoeff checksum, phone, email) so a missed lineage path still gets caught; (5) sanitize errors; (6) resolve views/synonyms via dependency catalog and treat unresolved objects as denied; deny linked-server names, OPENQUERY, OPENROWSET, OPENDATASOURCE; (7) ship the attack suite as a public test file.
- Honest limit: SQL-layer masking cannot stop an agent that is allowed to filter on an unmasked column and read counts. State it.

## 5. MCP state (spec 2026-07-28 V)
- Transports: stdio + Streamable HTTP only; stateless requests; SSE is not a standard transport. Microsoft's server pins 2025-06-18 V, so support old and new.
- Auth optional. HTTP servers SHOULD follow OAuth 2.1; MUST publish Protected Resource Metadata (RFC 9728); Client ID Metadata Documents preferred, DCR deprecated; audience-bound tokens, RFC 8707. stdio: creds from environment V.
- Annotations are untrusted unless server is trusted V. readOnlyHint exists A (not shown in fetched excerpt). Servers MUST validate inputs, rate-limit, sanitize outputs; clients should log for audit V.
- Reach: Claude custom connectors connect from Anthropic's cloud; private/VPN servers fail unless Anthropic IPs are allowlisted; local stdio via Claude Desktop config works but not in claude.ai/Cowork V. ChatGPT custom connectors need a public HTTPS Streamable HTTP/SSE endpoint, no stdio; tunnels only for dev A (third-party guides, OpenAI page not read). Codex: stdio + Streamable HTTP, OAuth or bearer env var, config.toml V. Cursor: A (mcp.json stdio/HTTP).
- So: primary targets are local clients (Claude Desktop/Code, Codex, Cursor) via stdio/LAN HTTP. ChatGPT on-prem = needs inbound exposure; sell as advanced.
- Registry: official registry only checks namespace ownership (io.github.* via GitHub login, or reverse-DNS via DNS TXT) V. Smithery/Glama requirements not verified.

## 6. Payments (Indian solo founder, USD sales)
- Lemon Squeezy: shutting down. New signups closed 2026-11-16, processing ends 2027-03-31, moving sellers to Stripe Managed Payments V (secondary article of LS announcement). Rumour confirmed. Do not build on it.
- Stripe India: invite-only; needs registered business (not individual), INR payouts, purpose code V. Managed Payments eligibility for India: unverified.
- Polar: MoR; India is in payout countries via Stripe Connect Express, "even where Stripe Payments is invite-only" V. Fees not checked.
- Dodo Payments: India-based MoR; 4% + 40c, +1.5% intl cards, +0.5% subscriptions, license keys included, USD SWIFT payout $25 V.
- Paddle: India seller eligibility NOT confirmed; third-party says payouts not in INR, monthly, $100 min A. Ask support before building.
- Offline keys: sign a license JSON with ed25519 (node:crypto), embed public key, verify offline. Keygen supports offline signed license files (Relay for air-gap) V but pricing unclear and overkill for v1.
- Pick: Dodo or Polar for checkout; webhook -> your own signer.

## 7. What an SME IT/security approver says yes to (A, synthesised; no direct source)
They need evidence, not claims: (a) the login's effective permissions printed from the DB itself; (b) a one-page data-flow ("rows leave your network to the AI vendor", the rival states this V); (c) no outbound calls from the gateway; (d) tamper-evident audit they can verify; (e) a masking test report; (f) kill switch and row/time caps; (g) least-privilege script they can read before running; (h) DPDP angle: Rules notified Nov 2025, "reasonable safeguards" incl. masking, 72h breach notice, main obligations from ~13 May 2027 (secondary law-firm summaries, A).

## What to build better than a basic gateway (ranked)
1. Startup write-proof + refuse-to-start (permission preflight printed as a report). Rival has it on SQL Server; PG needs equivalent. This is table stakes now.
2. ScriptDom sidecar for T-SQL and libpg-query for PG; fail closed. Real parsers are the difference between usable and blocked on TRY_CAST.
3. Masking with lineage + function allowlist + whole-row/serializer denial + masked-column-in-WHERE denial, with result-side pattern masking as backup. Nobody does this on SQL Server.
4. India PII recogniser pack (PAN, Aadhaar+Verhoeff, GSTIN, IFSC, UPI, mobile). Only a PG/MySQL tool has it today.
5. Public attack/bypass test suite that runs against live PG and SQL Server containers in CI. It is both QA and marketing.
6. Hash-chained JSONL audit + `verify-audit` command (rival has it; match it, add per-client identity).
7. "Proof pack" export: permissions report, masking test result, config hash, SBOM, data-flow one-pager, DPDP mapping. Hands the approver what they need.
8. SQL Server-safe execution: lock timeout, low deadlock priority, KILL on timeout, no assumption of Resource Governor; recommend a restored-copy mode.
9. Local-first distribution: stdio + LAN HTTP with bearer/OAuth; treat ChatGPT as a documented tunnel path, not the pitch.
10. Offline ed25519 license, no phone-home, billing via Dodo or Polar (not Lemon Squeezy).

## Gaps
Paddle/Stripe Managed Payments India eligibility; Smithery listing rules; Cursor requirements; ChatGPT rules read only from third-party guides; sqlglot untested; approver evidence list is my synthesis, needs 2-3 real SME IT conversations; masking bypass behaviours listed are design categories, not yet run against any implementation.

## Correction, 2026-12-25
The claims above that nobody does lineage masking or attack-tested masking on SQL Server are wrong: sql-safe-mcp (github.com/proprock/sql-safe-mcp, docs/security-model.md) documents both, with a hostile T-SQL corpus. Its docs/tools.md says it rejects GROUP BY, functions, CTEs and subqueries. Read from its docs, not run.
