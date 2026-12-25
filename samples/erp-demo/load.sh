#!/usr/bin/env sh
# Load (or reload) DocentDemo into the SQL Server container. Usage: ./load.sh [container]
set -eu
cd "$(dirname "$0")/sql"
cat 01_database.sql 02_schema.sql 03_seed.sql 04_views.sql 05_check.sql |
  podman exec -i "${1:-docent-mssql}" sh -c \
  'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -I -f 65001 -W -s "|"'
