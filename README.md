# Docent (working name)

Read-only MCP gateway that lets AI assistants (Claude, Codex, Cursor) query company databases, starting with SQL Server.

Status: early spike. Nothing here is usable yet.

Planned v1:
- one SELECT per call, checked by Microsoft's T-SQL parser (ScriptDom), rejecting anything it cannot parse
- refuses to start if the database login can write
- restricted tables, masked columns, row and time limits
- tamper-evident audit log
- a plain-language data dictionary for cryptic ERP schemas

Docent reduces risk; it does not remove it. Rows you query still go to your AI provider.

License: proprietary, all rights reserved. See LICENSE.
