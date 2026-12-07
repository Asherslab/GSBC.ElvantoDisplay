#!/bin/sh
# Local development, over https (Safari keeps no Secure cookie, and so no session, on plain http):
#   ./dev.sh             start Postgres (Docker, desk-dev-postgres on 55432) and the server on https://localhost:5199
#   ./dev.sh --reset     the same, on an empty database (prints a fresh setup link)
# Needs the .NET dev certificate trusted once: dotnet dev-certs https --trust
# The Elvanto API key comes from ~/.elvanto_key (the key alone) or ELVANTO_KEY; never from the repo.
set -e
cd "$(dirname "$0")"

dotnet dev-certs https --check --trust >/dev/null 2>&1 || {
  echo "The dev certificate isn't trusted. Run: dotnet dev-certs https --trust" >&2; exit 1; }

if [ -z "$ELVANTO_KEY" ]; then
  [ -r "$HOME/.elvanto_key" ] || { echo "Put the Elvanto API key in ~/.elvanto_key or ELVANTO_KEY." >&2; exit 1; }
  ELVANTO_KEY=$(cat "$HOME/.elvanto_key"); export ELVANTO_KEY
fi

if ! docker ps --format '{{.Names}}' | grep -qx desk-dev-postgres; then
  docker start desk-dev-postgres >/dev/null 2>&1 ||
    docker run -d --name desk-dev-postgres -e POSTGRES_PASSWORD=dev -e POSTGRES_DB=desk -p 55432:5432 postgres:17 >/dev/null
  until docker exec desk-dev-postgres pg_isready -U postgres >/dev/null 2>&1; do sleep 1; done
fi

if [ "$1" = "--reset" ]; then
  docker exec desk-dev-postgres psql -U postgres -q -c "drop database if exists desk with (force)" -c "create database desk"
fi

exec dotnet run --project Server --launch-profile https
