#!/usr/bin/env python3
"""Run every q*.sql against DocentDemo and write expected/*.csv. --check compares instead of writing."""
import csv
import io
import pathlib
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
args = [a for a in sys.argv[1:] if a != '--check']
CHECK = '--check' in sys.argv
CONTAINER = args[0] if args else 'docent-mssql'
SQLCMD = ('SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd '
          '-S localhost -U sa -C -b -I -f 65001 -W -s "|" -w 65535 -d DocentDemo')


def run(sql):
    r = subprocess.run(['podman', 'exec', '-i', CONTAINER, 'sh', '-c', SQLCMD],
                       input='SET NOCOUNT ON;\n' + sql + '\nGO\n',
                       capture_output=True, text=True, encoding='utf-8')
    if r.returncode or 'Msg ' in r.stdout:
        raise SystemExit(r.stdout + r.stderr)
    lines = [ln for ln in r.stdout.splitlines() if ln and not ln.startswith('Changed database')]
    # lines[1] is the dashed rule under the header
    return [ln.split('|') for i, ln in enumerate(lines) if i != 1]


differ = []
(HERE / 'expected').mkdir(exist_ok=True)
for f in sorted(HERE.glob('q*.sql')):
    rows = run(f.read_text(encoding='utf-8'))
    buf = io.StringIO()
    csv.writer(buf, lineterminator='\n').writerows(rows)
    out = HERE / 'expected' / (f.stem + '.csv')
    if CHECK:
        if not out.exists() or out.read_text(encoding='utf-8') != buf.getvalue():
            differ.append(f.stem)
    else:
        out.write_text(buf.getvalue(), encoding='utf-8')
    print(f.stem, len(rows) - 1, 'rows')
if differ:
    raise SystemExit('differs: ' + ', '.join(differ))
