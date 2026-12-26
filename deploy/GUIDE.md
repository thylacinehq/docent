# Hosting Docent on a Linux server, reached over SSH

```
AI app on a person's computer --ssh--> Linux server: Docent --read-only login--> database
```

The person's AI app runs `ssh` as its MCP command. SSH starts Docent on the server and nothing else.
The person never gets the connection string, the config or the audit log, and gets no shell.

Docent is pre-release and has had no outside security review. See the main README before using real data.

## Use a separate VM if you can

**Preferred: a small VM that runs only Docent.** A mistake or a runaway query then cannot touch anything else.

This kit is also written to sit on a server that runs other live services. It never edits
`/etc/ssh/sshd_config`, never restarts a service, never upgrades the system, and leaves the firewall
and web server alone. It still runs as root and adds accounts, so ask whoever owns the server first.

## Covered

| | |
|---|---|
| Distributions | Debian and Ubuntu (`apt`), RHEL 9 and Fedora (`dnf`). Tested on Ubuntu 24.04 and Fedora 45 containers only |
| Not covered | RHEL 8 and older (no `sshd_config.d`; the installer stops), SUSE, Alpine, Arch, ARM |
| Needs | An SSH server that already works, an x86-64 machine, network access from it to SQL Server, PostgreSQL or MySQL |

## What needs sudo

Everything on the server: `install.sh`, every `docent-admin` command and `uninstall.sh`.
The people who use Docent need no sudo. Someone who already has sudo on the server can read every
secret here; this setup does not protect against them.

## What it changes on the server

| What | Where |
|---|---|
| Program, scripts and third-party licence notices | `/usr/local/lib/docent`, `/usr/local/libexec/docent`, `/usr/local/sbin/docent-admin` |
| Config and keys | `/etc/docent` |
| Audit logs | `/var/lib/docent` |
| SSH rules for Docent people only | `/etc/ssh/sshd_config.d/00-docent.conf`, then `sshd` is **reloaded** |
| One sudo rule per person | `/etc/sudoers.d/docent-<name>` |
| Limits per person | `/etc/systemd/system/user-<id>.slice.d/50-docent.conf`, then `systemctl daemon-reload` |
| Accounts | per person: `<name>` (logs in) and `docent-u-<name>` (runs Docent); groups `docent-ssh`, `docent-l-<level>` |
| Packages | only with `--install-packages`, only missing ones, and it asks first |

## 1. Build (on your own computer)

With the .NET 10 SDK, from the repository:

```sh
dotnet publish src/Docent.Server -c Release -r linux-x64 -p:DebugType=embedded -o dist
scp -r deploy dist/docent admin@server:docent-kit/
```

## 2. Install

Keep a second SSH session to the server open while you do this.

```sh
cd docent-kit
sudo ./deploy/install.sh --binary ./docent --dry-run     # changes nothing
sudo ./deploy/install.sh --binary ./docent               # stops if packages are missing
sudo ./deploy/install.sh --binary ./docent --install-packages
```

Before reloading `sshd`, the installer runs `sshd -t` and checks that the settings for everyone else
are unchanged. If either check fails it removes its file and does not reload.

If your `sshd_config` uses `AllowUsers` or `AllowGroups`, Docent people cannot log in until you add
them (or the group `docent-ssh`) yourself. The installer will not touch that.

## 3. Add an access level

A level is one set of rules: which data, which columns are hidden or masked. **Give every level its
own SQL login and its own config.** Do not share one login between levels.

```sh
sudo docent-admin add-level sales --database ERP --schemas dbo                      # SQL Server
sudo docent-admin add-level sales --engine postgres --database erp --schemas public   # PostgreSQL
sudo docent-admin add-level sales --engine mysql --database erp                      # MySQL
```

A level is one database on one engine. The engine is fixed when the level is made (`engine:` in its
`docent.yaml`); to change it, make a new level.

This creates `/etc/docent/levels/sales/`:

- `docent-login.sql`: replace `CHANGE_ME` with a strong password and have a database admin run it. For
  PostgreSQL run it with `psql -v ON_ERROR_STOP=1`, connected to that database; for MySQL with the
  `mysql` client, and write the password in single quotes. Grant only what this level needs. Then remove
  the password from the file again.
- `docent.yaml`: what is denied and masked. Edit with `sudoedit`. Leave `audit_file` and
  `connection_env` as they are, and keep the file names.
- `docent-dictionary.yaml`: descriptions for the AI.

The login script also enforces `deny_tables` and `deny_columns` in the database, so fill those in first,
then rewrite the login script and run it:

```sh
sudo rm /etc/docent/levels/sales/docent-login.sql
sudo docent-admin add-level sales --database ERP --schemas dbo    # same values as before, --engine too
```

Then enter the connection string. It is not shown and does not land in your shell history:

```sh
sudo docent-admin set-connection sales
# SQL Server: Server=db.example.local;Database=ERP;User ID=docent_sales;Password=...;Encrypt=True
# PostgreSQL: Host=db.example.local;Database=erp;Username=docent_sales;Password=...;SSL Mode=VerifyFull
# MySQL:      Server=db.example.local;Database=erp;User ID=docent_sales;Password=...;SslMode=VerifyFull
```

If the database server has a self-signed certificate, install it on this server. SQL Server's
`TrustServerCertificate=True` also connects, but then nothing checks you are talking to the right server.

On the database side, allow this login only from the Docent server if your network lets you.

## 4. Add a person

The person makes a key on their own computer and sends you **only the `.pub` file**:

```sh
ssh-keygen -t ed25519 -f ~/.ssh/docent_ed25519
```

On the server:

```sh
sudo docent-admin add-user alice sales alice.pub
sudo docent-admin check alice          # must end with: RESULT: safe to serve.
```

Use a new name, not an existing account. Run `add-user` again to change their level or key.
`--dry-run` before any command shows what it would do.

Give the person your server's host key fingerprint (`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`)
so they can check it on first connect.

## 5. Connect the AI app

On the person's computer, connect once by hand to accept the host key. No prompt appears; a line
saying `docent: serving ...` means it works. Press Ctrl+C.

```sh
ssh -T -i ~/.ssh/docent_ed25519 alice@server.example.com
```

Claude Code:

```sh
claude mcp add docent -- ssh -T -o BatchMode=yes -o IdentitiesOnly=yes -i ~/.ssh/docent_ed25519 alice@server.example.com
```

Claude Desktop, Cursor and most others: [clients/mcp.json](clients/mcp.json). Codex:
[clients/codex.toml](clients/codex.toml). Use the full path to the key in these files.
`BatchMode` cannot ask for a passphrase, so load a protected key into `ssh-agent` first.

## Who did what

Each person has their own log, `/var/lib/docent/<name>/audit/docent-audit.jsonl`. Entries read
`"client":"docent-u-alice via <app> <version>"`, so the name is in every line. The person cannot read it.

```sh
sudo docent-admin verify-audit alice
```

Run that command, not `docent verify-audit` as root, which can leave a root-owned lock file behind.
If it says the last line is incomplete, `sudo docent-admin repair-audit alice` removes that piece and records that it did.
The logs are never rotated or trimmed; watch the disk, and copy them somewhere else now and then.

## Limits per person

- 3 sessions at once.
- 1 GB memory, half of one CPU, 256 tasks (`/etc/docent/limits.conf`; run `add-user` again after editing).
- The .NET heap is capped at 512 MB per session, at low CPU priority.

These are per person: ten people can use ten times as much. Database load is limited by the level's
`query_cost_limit` (not on MySQL, which has none), `timeout_ms` and `max_rows`, not by these.

## Update, remove, roll back

```sh
sudo ./deploy/install.sh --binary ./docent     # update; open sessions keep the old version
sudo docent-admin remove-user alice            # ends their sessions; the audit log stays
sudo /usr/local/lib/docent/uninstall.sh --dry-run
sudo /usr/local/lib/docent/uninstall.sh        # keeps config and audit logs
sudo /usr/local/lib/docent/uninstall.sh --purge
```

Uninstall leaves installed packages alone. `--purge` does not drop the database logins.

**If SSH misbehaves after installing**, undo only the SSH part from your second session:

```sh
sudo rm /etc/ssh/sshd_config.d/00-docent.conf
sudo sshd -t && sudo systemctl reload ssh      # the service is called sshd on RHEL and Fedora
```

Docent people then cannot log in (they have no password and no key outside `/etc/docent/keys`). If
your server fetches SSH keys from elsewhere (`AuthorizedKeysCommand`), remove the Docent people first.

## What this does not protect against

- Anyone with root or sudo on the server.
- A person who has the database password or another database login from elsewhere.
- Query results reaching the AI provider. That is how the tool works.
- A fault in `sshd`, `sudo` or Docent itself.
