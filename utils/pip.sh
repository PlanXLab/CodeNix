#!/usr/bin/env sh
# Run uv pip commands against the active virtual environment or CodeNix's global Python environment.
# POSIX sh equivalent of PlanXLab/utils/pip.ps1 for Linux and macOS.

set -eu

resolve_dir() {
    (
        cd "$1" 2>/dev/null && pwd -P
    )
}

get_portable_data_dir() {
    if [ -n "${VSCODE_PORTABLE:-}" ]; then
        resolved=$(resolve_dir "$VSCODE_PORTABLE" || true)
        if [ -n "$resolved" ]; then
            printf '%s\n' "$resolved"
        else
            printf '%s\n' "${VSCODE_PORTABLE%/}"
        fi
        return 0
    fi

    script_path=$0
    case "$script_path" in
        */*) script_dir=${script_path%/*} ;;
        *)   script_dir="." ;;
    esac
    script_dir=$(resolve_dir "$script_dir" || true)
    if [ -z "$script_dir" ]; then
        printf "Could not determine the CodeNix data directory from '%s'.\n" "$0" >&2
        exit 1
    fi

    # Search parent directories (supports both data/bin/pip and data/lib/<shell>/bin/pip)
    candidate=$script_dir
    depth=0
    while [ "$depth" -lt 4 ]; do
        parent=$(resolve_dir "$candidate/.." || true)
        if [ -z "$parent" ] || [ "$parent" = "$candidate" ]; then
            break
        fi
        if [ -x "$parent/lib/uv/uv" ] || [ -d "$parent/venvs/global" ]; then
            printf '%s\n' "$parent"
            return 0
        fi
        candidate=$parent
        depth=$((depth + 1))
    done

    # Default fallback: <data>/bin/pip -> parent is <data>
    parent=$(resolve_dir "$script_dir/.." || true)
    if [ -z "$parent" ]; then
        printf "Could not determine the CodeNix data directory from '%s'.\n" "$0" >&2
        exit 1
    fi
    printf '%s\n' "$parent"
}

trim_ws() {
    printf '%s' "$1" | sed 's/^[[:space:]]*//; s/[[:space:]]*$//'
}

# Parse an interactive input line into newline-separated arguments, honoring single and double quotes.
# Avoids eval for safety.
parse_interactive_args() {
    awk '
    {
        s = $0
        n = length(s)
        i = 1
        while (i <= n) {
            while (i <= n && substr(s, i, 1) ~ /[ \t\r\n]/) i++
            if (i > n) break
            tok = ""
            while (i <= n) {
                c = substr(s, i, 1)
                if (c ~ /[ \t\r\n]/) break
                if (c == "\"" || c == "\047") {
                    q = c
                    i++
                    while (i <= n && substr(s, i, 1) != q) {
                        tok = tok substr(s, i, 1)
                        i++
                    }
                    if (i <= n) i++
                } else {
                    tok = tok c
                    i++
                }
            }
            print tok
        }
    }'
}

DATA_DIR=$(get_portable_data_dir)
UV_EXE="$DATA_DIR/lib/uv/uv"
GLOBAL_ENV="$DATA_DIR/venvs/global"

if [ -n "${VIRTUAL_ENV:-}" ]; then
    USING_ACTIVE_ENV=1
    PY_ENV=$(resolve_dir "$VIRTUAL_ENV" || printf '%s' "${VIRTUAL_ENV%/}")
else
    USING_ACTIVE_ENV=0
    PY_ENV="$GLOBAL_ENV"
fi

PY_EXE="$PY_ENV/bin/python"
if [ ! -e "$PY_EXE" ] && [ -e "$PY_ENV/bin/python3" ]; then
    PY_EXE="$PY_ENV/bin/python3"
fi
PY_CFG="$PY_ENV/pyvenv.cfg"

if [ ! -f "$UV_EXE" ] || [ ! -x "$UV_EXE" ]; then
    printf "CodeNix uv was not found at '%s'.\n" "$UV_EXE" >&2
    exit 1
fi

COMMAND=${1:-}

# Version output: pip -V / pip --version
if [ "$COMMAND" = "-V" ] || [ "$COMMAND" = "--version" ]; then
    uv_version=$("$UV_EXE" --version)
    printf '%s (python: %s)\n' "$uv_version" "$PY_ENV"
    exit 0
fi

# No arguments or help flags
if [ -z "$COMMAND" ] || [ "$COMMAND" = "-h" ] || [ "$COMMAND" = "--help" ]; then
    exec "$UV_EXE" pip --help
fi

# pip help [subcommand]
if [ "$COMMAND" = "help" ]; then
    shift
    if [ "$#" -gt 0 ]; then
        subcmd=$1
        shift
        exec "$UV_EXE" pip "$subcmd" --help "$@"
    fi
    exec "$UV_EXE" pip --help
fi

# cache command mapping: pip cache -> uv cache
if [ "$COMMAND" = "cache" ]; then
    shift
    exec "$UV_EXE" cache "$@"
fi

# Other top-level flags (e.g., pip -v install ...)
case "$COMMAND" in
    -*)
        exec "$UV_EXE" pip "$@"
        ;;
esac

# Interactive installation support: pip install (with no package arguments)
INTERACTIVE_INSTALL=0
if [ "$COMMAND" = "install" ] && [ "$#" -eq 1 ]; then
    printf 'Enter a package or install target (press Enter to cancel): ' >&2
    if ! IFS= read -r install_input; then
        install_input=""
    fi
    trimmed_input=$(trim_ws "$install_input")
    if [ -z "$trimmed_input" ]; then
        printf 'Install cancelled: no package was specified.\n'
        exit 0
    fi
    INTERACTIVE_INSTALL=1
fi

# Virtual environment integrity verification
if [ ! -x "$PY_EXE" ] || [ ! -f "$PY_CFG" ]; then
    if [ "$USING_ACTIVE_ENV" -eq 1 ]; then
        printf "The active Python virtual environment is missing or incomplete at '%s'.\n" "$PY_ENV" >&2
    else
        printf "CodeNix's global Python environment is missing or incomplete at '%s'. Run the CodeNix installer to repair it.\n" "$GLOBAL_ENV" >&2
    fi
    exit 1
fi

# Execute 'uv pip' command
shift
if [ "$INTERACTIVE_INSTALL" -eq 1 ]; then
    # Populate positional parameters from parsed interactive arguments
    parsed_args=$(printf '%s\n' "$trimmed_input" | parse_interactive_args)
    if [ -z "$parsed_args" ]; then
        printf 'Install cancelled: no package was specified.\n'
        exit 0
    fi
    set --
    old_ifs=$IFS
    IFS='
'
    for arg in $parsed_args; do
        set -- "$@" "$arg"
    done
    IFS=$old_ifs
fi

exec "$UV_EXE" pip "$COMMAND" --no-config --python "$PY_EXE" "$@"
