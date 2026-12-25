# Docent (working name)

A read-only MCP server that lets AI assistants such as Claude, Codex and Cursor answer questions from a Microsoft SQL Server database. It is built for ERP data, where one wrong query or one leaked column matters.

```
AI assistant  <-- MCP -->  Docent  <-- read-only login -->  SQL Server
```

The assistant never gets the connection string. It sends SQL to Docent, which checks it, runs it, masks the result and records it.

**Version 0.1.1, pre-release.** See the [changelog](CHANGELOG.md). Tested on Linux with a demo database of invented data. It has not been run on Windows or against a real ERP, and has had no outside security review. Do not point it at production data yet.

Docent reduces risk; it does not remove it. Rows you query still go to your AI provider.

## What it does

- Accepts one SELECT per call, checked with Microsoft's T-SQL parser (ScriptDom). What it cannot parse, it rejects.
- Refuses to start if the database login can write.
- Hides the tables and columns you deny, and masks the columns you list. A computed column built from one of them is covered too.
- Refuses a query that SQL Server estimates to be too expensive, and stops one that runs too long.
- Records each tool call in a hash-chained audit log before the reply is sent.
- Explains cryptic ERP names to the AI through a data dictionary, with join paths and example queries.
- Writes a report for whoever approves it, and a live activity page showing what was allowed and refused.

## Try it on the demo database

[`samples/erp-demo`](samples/erp-demo) is a small invented ERP with 35 report queries and 20 month-end questions with expected answers. Its [README](samples/erp-demo/README.md) has the steps to load it into a local SQL Server.

## Install

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) to build, and a SQL Server admin to create one login.

**1. Build one file.** Use `win-x64` or `linux-x64`.

```sh
dotnet publish src/Docent.Server -c Release -r linux-x64 -p:DebugType=embedded -o dist
```

The result is `dist/docent` (`dist\docent.exe` on Windows). The machine that runs it does not need .NET. On Linux it needs ICU (`libicu`), which most distributions already have.

**2. Create the config and login script.**

```sh
docent init --database ERP --schemas dbo --dir my-docent
```

It asks whether to allow `NOLOCK`, then writes `docent.yaml`, `docent-dictionary.yaml` and `docent-login.sql`. Files that already exist are kept.

**3. Create the login.** Open `docent-login.sql`, replace `CHANGE_ME` with a strong password, and have an admin run it in SSMS or `sqlcmd`.

**4. Set the connection string** in an environment variable.

```sh
# Linux
export DOCENT_CONNECTION='Server=db.example.local;Database=ERP;User ID=docent_reader;Password=<password>;Encrypt=True'
```

```powershell
# Windows PowerShell
$env:DOCENT_CONNECTION = 'Server=db.example.local;Database=ERP;User ID=docent_reader;Password=<password>;Encrypt=True'
```

If the server uses a self-signed certificate, the connection fails until you install that certificate. `TrustServerCertificate=True` also gets you connected, but then the server's identity is not checked.

**5. Check it.**

```sh
docent check --config my-docent/docent.yaml
```

Do not go on until it says `RESULT: safe to serve.`

**6. Connect your AI client.** For Claude Code:

```sh
claude mcp add docent -e DOCENT_CONNECTION="$DOCENT_CONNECTION" -- /full/path/docent serve --config /full/path/docent.yaml
```

In PowerShell, write `$env:DOCENT_CONNECTION` in that command. Other clients usually take JSON like this:

```json
{
  "mcpServers": {
    "docent": {
      "command": "/full/path/docent",
      "args": ["serve", "--config", "/full/path/docent.yaml"],
      "env": { "DOCENT_CONNECTION": "Server=...;Password=...;Encrypt=True" }
    }
  }
}
```

Both ways save the password as plain text in the client's settings file, so limit who can read that file.

`claude mcp add` adds the server for the folder you run it in. Add `--scope user` to have it in every folder.

Then ask a question, for example: "Which tables hold sales orders?"

## Configuration

Unknown keys and bad values stop Docent from starting. So does a denied or masked name that the database does not have, because a typo there would protect nothing.

| Key | Default | Meaning |
|---|---|---|
| `connection_env` | `DOCENT_CONNECTION` | Name of the variable with the connection string |
| `audit_file` | `docent-audit.jsonl` | Relative to the config file's folder |
| `dictionary` | none | Data dictionary file |
| `deny_tables` | `[]` | `schema.table`. Views over them are hidden too |
| `deny_columns` | `[]` | `schema.table.column`. Any reference is rejected |
| `mask_columns` | `[]` | Selectable, values come back masked |
| `text_columns` | `[]` | `schema.table.column` holding free text. Selectable as it is and pattern-scanned; no functions, filters, joins or sorting |
| `allow_nolock` | `false` | Permits `WITH (NOLOCK)`, which reads uncommitted data |
| `allow_group_by_masked` | `false` | Permits GROUP BY on a masked column. Reveals how often values occur |
| `max_rows` | `500` | Row cap per query |
| `max_chars` | `100000` | Text cap per query |
| `timeout_ms` | `15000` | Query time limit |
| `lock_timeout_ms` | `3000` | Lock wait limit |
| `query_cost_limit` | `1000` | SQL Server's estimated query cost (`QUERY_GOVERNOR_COST_LIMIT`). Dearer queries are not started. `0` turns it off |
| `pii_packs` | `[india]` | `india`, `uae` |

Outside masked columns, Docent looks for email addresses, and with `india` for PAN, GSTIN, Aadhaar and Indian mobile numbers. With `uae` it looks for Emirates ID and UAE mobile numbers. It does not recognise names, addresses, bank accounts or IBANs, so mask those columns.

List remarks, narration and other free-text columns under `text_columns`. That is the protection for IDs typed into free text: without it, SQL functions can rewrite such a value so the result scan no longer recognises it.

A computed column takes its rule from what it reads. A column that is only a copy of a masked or free-text column is treated like that column. Anything else computed from a denied, masked or free-text column is denied, including through views. `docent check` lists the columns this applies to.

The cost limit uses the server's estimate, which can be far from the real cost, especially for queries that shred XML. If a good query is refused, raise the limit; the time limit still applies.

## Data dictionary

```yaml
tables:
  dbo.VBAK:
    description: Sales order header
    columns:
      ERDAT: Date the order was created
```

You can also say how tables join, and give example queries you approve:

```yaml
joins:
  - from: dbo.VBAP
    to: dbo.VBAK
    columns: { VBELN: VBELN }    # column of `from`: column of `to`
    note: Lines to their order
examples:
  - question: How many orders were created today?
    sql: SELECT COUNT(*) FROM dbo.VBAK WHERE ERDAT = CAST(GETDATE() AS date)
```

The AI gets descriptions from `list_tables` and `describe_table`, and the joins and up to 5 examples for a table from `describe_table`. A description or join note that names a denied table or column is left out, and so is a join that uses a hidden, masked or free-text column; `docent check` tells you which. Every example must pass the same check as the AI's own queries, and must not name a denied table or column. If one fails, Docent does not start.

## For the person who approves it

```sh
docent report --config docent.yaml --out docent-report.md
```

The report holds the permission check, the policy and its hash, a masking self-test with invented values, where the data goes, and the audit log check.

```sh
docent verify-audit docent-audit.jsonl
```

This finds edited, removed and reordered lines. Keep `docent-audit.jsonl.head` with the log, since it is how lines cut from the end are found. The hashes have no secret key, so a person who can rewrite both files can rebuild them. To catch that, save the head hash somewhere else from time to time.

## Activity page

```sh
docent dashboard --config docent.yaml --watch
```

This writes `docent-dashboard.html` next to the config (or to `--out`) for showing on a screen: whether the audit chain verifies, how many queries were allowed and refused, the newest 200 entries with their SQL, and what the policy protects. With `--watch` it is rewritten when the log changes, and the open page reloads itself every 3 seconds. Without it you get one snapshot, and the exit code is 2 if the log fails its check.

It needs no database connection, starts no server, and the page loads nothing from the network. It never holds result rows, but it does show SQL text, so a value typed into a WHERE clause will be on the screen. The file is readable by your user only, like the audit log.

## Limits

- The database schema is read once at startup. Restart Docent after changing tables, views or synonyms.
- Masking covers the columns you list and the patterns the packs recognise. Other personal data goes through as it is.
- Computed columns are covered; copies the database keeps by other means are not. If a trigger, a job, replication or your application writes a sensitive value into a second column or table (audit and history tables are the usual cases), deny or mask that one as well.
- Grouping by a masked column (`allow_group_by_masked`) reveals how often each value occurs. With few possible values, or other columns in the same result, that can identify them. Deny such a column instead.
- An ID inside a free-text column can be reshaped past the result scan (split, spaced out or re-encoded by the query) unless the column is masked. Listing it under `text_columns` blocks reshaping by the query, but the scan still misses an ID that is already stored in a format it does not recognise. Mask the column if that matters.
- The audit log stores SQL text, so a value typed into a WHERE clause is in the log. It never stores result rows.
- Use a local disk for the audit log. Its write lock is not reliable on network shares.

## Tests

```sh
dotnet test Docent.slnx
```

Tests that need SQL Server are skipped unless `DOCENT_TEST_SA` holds an administrator connection string for a throwaway server. CI runs the suite against SQL Server 2017, 2019, 2022 and 2025.

## License

Proprietary, all rights reserved. The source is public to read; see [LICENSE](LICENSE).
