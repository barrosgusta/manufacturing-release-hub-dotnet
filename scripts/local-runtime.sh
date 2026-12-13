require_dotnet() {
    if ! command -v dotnet >/dev/null 2>&1; then
        for sdk_dir in "$HOME/.dotnet" "$HOME/.local/share/manufacturing-release-hub/dotnet"; do
            if [[ -x "$sdk_dir/dotnet" ]]; then
                # Aspire starts native apphosts, which need the runtime location as well as PATH.
                export DOTNET_ROOT="$sdk_dir"
                export PATH="$sdk_dir:$PATH"
                break
            fi
        done
    fi
    command -v dotnet >/dev/null || {
        echo 'Install the .NET 11 SDK and put dotnet on PATH.' >&2
        exit 1
    }
}

find_postgres() {
    if [[ -z "${PG_BIN:-}" ]]; then
        if command -v pg_config >/dev/null 2>&1; then
            PG_BIN=$(pg_config --bindir)
        elif command -v brew >/dev/null 2>&1; then
            PG_BIN="$(brew --prefix postgresql@18)/bin"
        fi
    fi

    if [[ ! -x "${PG_BIN:-}/initdb" || ! -x "${PG_BIN:-}/pg_ctl" ]]; then
        printf '%s\n' 'Install PostgreSQL 18 server binaries or set PG_BIN to their directory.' >&2
        exit 1
    fi
    if [[ $("$PG_BIN/postgres" --version) != *" 18."* ]]; then
        printf '%s\n' 'This demo uses PostgreSQL 18. Set PG_BIN to that version’s bin directory.' >&2
        exit 1
    fi
}

start_postgres() {
    local port="$1"
    find_postgres
    command -v openssl >/dev/null
    PG_WORKSPACE=$(mktemp -d /tmp/release-hub-pg.XXXXXX)
    PG_PASSWORD=$(openssl rand -hex 18)
    printf '%s\n' "$PG_PASSWORD" > "$PG_WORKSPACE/password"
    chmod 600 "$PG_WORKSPACE/password"

    "$PG_BIN/initdb" -D "$PG_WORKSPACE/data" --locale=C -E UTF8 -U release_demo \
        --auth-local=trust --auth-host=scram-sha-256 --pwfile="$PG_WORKSPACE/password" >/dev/null
    "$PG_BIN/pg_ctl" -D "$PG_WORKSPACE/data" -l "$PG_WORKSPACE/postgres.log" \
        -o "-h 127.0.0.1 -p $port -k $PG_WORKSPACE" -w start >/dev/null

    PG_CONNECTION="Host=127.0.0.1;Port=$port;Username=release_demo;Password=$PG_PASSWORD"
}

start_demo_databases() {
    local port="$1" database
    start_postgres "$port"
    for database in release_hub mock_erp; do
        "$PG_BIN/createdb" -h "$PG_WORKSPACE" -p "$port" -U release_demo "$database"
    done
    export ConnectionStrings__hubdb="$PG_CONNECTION;Database=release_hub"
    export ConnectionStrings__erpdb="$PG_CONNECTION;Database=mock_erp"
}

stop_postgres() {
    if [[ -n "${PG_WORKSPACE:-}" ]]; then
        if [[ -f "$PG_WORKSPACE/data/postmaster.pid" ]]; then
            "$PG_BIN/pg_ctl" -D "$PG_WORKSPACE/data" -m fast -w stop >/dev/null || return
        fi
        rm -rf -- "$PG_WORKSPACE"
    fi
}
