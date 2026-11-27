#!/usr/bin/env bash
# Drops and recreates the local dev database, applies migrations and seeds demo data.
set -euo pipefail
PGPORT=${PGPORT:-5433}
psql -h localhost -p "$PGPORT" -U postgres -c "DROP DATABASE IF EXISTS prq WITH (FORCE);" -c "CREATE DATABASE prq OWNER prq;"
cd "$(dirname "$0")/../src/PrQuality.Api"
ASPNETCORE_ENVIRONMENT=Development dotnet run -- --migrate --seed-demo
