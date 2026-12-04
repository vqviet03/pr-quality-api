# Sourced inside the workspace's network namespace and unprivileged UID.
data_dir=$1
db_port=$2
backend_port=$3
mkdir -p -- "$data_dir" || return

stop_services() {
  local pid
  for pid in $(jobs -pr); do kill "$pid" 2>/dev/null || true; done
}
trap stop_services EXIT

wait_port() {
  local port=$1 pid=$2 attempt
  for ((attempt=0; attempt<100; attempt++)); do
    kill -0 "$pid" 2>/dev/null || return 1
    if ( : >"/dev/tcp/127.0.0.1/$port" ) 2>/dev/null; then return 0; fi
    sleep 0.2
  done
  return 1
}

start_sqlite() {
  (umask 077; touch -- "$data_dir/app.sqlite") || return
  echo '[local-stack] SQLite is ready.'
}

start_postgres() {
  local pg_bin wrapper uid gid pid
  for pg_bin in /usr/lib/postgresql/*/bin; do
    if [ -x "$pg_bin/initdb" ]; then break; fi
  done
  if [ ! -x "$pg_bin/initdb" ]; then echo '[local-stack] PostgreSQL binaries are missing.' >&2; return 1; fi
  mkdir -p -m 700 -- "$data_dir/postgres" || return

  # PostgreSQL resolves its OS user by UID. Sandbox UIDs deliberately have no host passwd entry.
  local -a identity=()
  uid=$(id -u); gid=$(id -g)
  if ! getent passwd "$uid" >/dev/null; then
    wrapper=$(dpkg-query -L libnss-wrapper | awk '/\/libnss_wrapper\.so$/ { print; exit }')
    if [ ! -r "$wrapper" ]; then echo '[local-stack] PostgreSQL needs libnss-wrapper for the workspace UID.' >&2; return 1; fi
    { cat /etc/passwd; printf 'runbox:x:%s:%s:Runbox:%s:/bin/bash\n' "$uid" "$gid" "$HOME"; } > "$data_dir/passwd" || return
    { cat /etc/group; printf 'runbox:x:%s:\n' "$gid"; } > "$data_dir/group" || return
    identity=(env "LD_PRELOAD=$wrapper" "NSS_WRAPPER_PASSWD=$data_dir/passwd" "NSS_WRAPPER_GROUP=$data_dir/group")
  fi
  if [ ! -s "$data_dir/postgres/PG_VERSION" ]; then
    "${identity[@]}" "$pg_bin/initdb" -D "$data_dir/postgres" -U runbox --auth=trust --encoding=UTF8 --locale=C >/dev/null || return
  fi
  "${identity[@]}" "$pg_bin/postgres" -D "$data_dir/postgres" -h 127.0.0.1 -p "$db_port" -k '' &
  pid=$!
  wait_port "$db_port" "$pid" || { echo '[local-stack] PostgreSQL did not start.' >&2; return 1; }
  local exists
  exists=$("$pg_bin/psql" -h 127.0.0.1 -p "$db_port" -U runbox -d postgres -Atqc "select 1 from pg_database where datname = 'runbox'") || return
  if [ "$exists" != 1 ]; then "$pg_bin/createdb" -h 127.0.0.1 -p "$db_port" -U runbox runbox || return; fi
  echo '[local-stack] PostgreSQL is ready.'
}

run_setup() {
  echo "[local-stack] Running $1."
  bash -c "$2"
}

start_backend() {
  echo '[local-stack] Starting the repository backend.'
  HOST=127.0.0.1 PORT="$backend_port" bash -c "$1" &
  wait_port "$backend_port" "$!" || { echo '[local-stack] Backend did not start.' >&2; return 1; }
  echo '[local-stack] Backend is listening.'
}
