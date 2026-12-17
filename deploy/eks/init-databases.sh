#!/bin/sh
# Creates the three service databases and their roles on RDS. Safe to run again.
#
# The same isolation as docker/postgres/init-dbs.sh, which cannot run here: it assumes a superuser, and
# the RDS master user is not one. Two things differ for that reason. To create a database owned by
# another role, the master must first be a member of that role, so it joins and then leaves. And it may
# not mention SUPERUSER at all, even to deny it; a new role lacks it by default.
#
# Connection details arrive as PGHOST, PGUSER, PGPASSWORD, PGSSLMODE and PGDATABASE.
set -eu

sql() {
  psql -v ON_ERROR_STOP=1 -qtAc "$1"
}

create_service_database() {
  database="$1"
  role="$2"
  password="$3"

  if [ "$(sql "SELECT 1 FROM pg_roles WHERE rolname = '$role'")" != "1" ]; then
    sql "CREATE ROLE $role"
  fi
  sql "ALTER ROLE $role LOGIN NOCREATEDB NOCREATEROLE PASSWORD '$password'"

  sql "GRANT $role TO CURRENT_USER"
  if [ "$(sql "SELECT 1 FROM pg_database WHERE datname = '$database'")" != "1" ]; then
    sql "CREATE DATABASE $database OWNER $role"
  fi
  # PUBLIC may connect to every new database by default. The owner keeps its own rights.
  sql "REVOKE ALL ON DATABASE $database FROM PUBLIC"
  sql "REVOKE $role FROM CURRENT_USER"

  echo "$database is ready, reachable by $role only"
}

create_service_database agenticshop_catalog  catalog_svc  "$CATALOG_DB_PASSWORD"
create_service_database agenticshop_stock    stock_svc    "$STOCK_DB_PASSWORD"
create_service_database agenticshop_ordering ordering_svc "$ORDERING_DB_PASSWORD"
