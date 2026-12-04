# Zsh profile for the CodeNix environment (Linux / macOS)
# Equivalent of PlanXLab/utils/Microsoft.PowerShell_profile.ps1 for Zsh (ZDOTDIR-isolated).

# Skip non-interactive or redirected shells
[[ -o interactive ]] || return 0
[[ -t 1 ]] || return 0

# Ensure UTF-8 locale when unset
export LANG="${LANG:-en_US.UTF-8}"

# Resolve CodeNix paths without requiring GNU readlink
_CODENIX_ZSH_DIR="${${(%):-%x}:A:h}"
if [[ -n "${VSCODE_PORTABLE:-}" ]]; then
    _CODENIX_DATA="${VSCODE_PORTABLE:A}"
else
    _CODENIX_DATA="${_CODENIX_ZSH_DIR:h:h}"
fi
_CODENIX_ROOT="${_CODENIX_DATA:h}"
[[ -f "$_CODENIX_DATA/env.zsh" ]] && source "$_CODENIX_DATA/env.zsh"
_CODENIX_BIN="$_CODENIX_DATA/bin"
_CODENIX_UV_DIR="$_CODENIX_DATA/lib/uv"
_CODENIX_GLOBAL_VENV="$_CODENIX_DATA/venvs/global"
_CODENIX_CACHE_DIR="$_CODENIX_DATA/cache/zsh-init"
_CODENIX_OMP_CACHE_DIR="$_CODENIX_DATA/cache/oh-my-posh"

if [[ -f "$_CODENIX_DATA/lib/ohmyposh/themes/tos.omp.json" ]]; then
    _CODENIX_OMP_THEME="$_CODENIX_DATA/lib/ohmyposh/themes/tos.omp.json"
else
    _CODENIX_OMP_THEME="$_CODENIX_ZSH_DIR/ohmyposh/themes/tos.omp.json"
fi

export VSCODE_PORTABLE="$_CODENIX_DATA"
export POSH_CACHE_PATH="$_CODENIX_OMP_CACHE_DIR"
export POSH_THEME="$_CODENIX_OMP_THEME"
export BAT_THEME='ansi'

# Prepend CodeNix directories to PATH with automatic deduplication
typeset -U path PATH
_codenix_prepend_paths=(
    "$_CODENIX_BIN"
    "$_CODENIX_GLOBAL_VENV/bin"
    "$_CODENIX_DATA/lib/uv-tools/replx/bin"
    "$_CODENIX_UV_DIR"
)
path=($_codenix_prepend_paths $path)
unset _codenix_prepend_paths

# -------------------------------------------------------------------------
# Unified Static Cache (with Relocation Guard)
# -------------------------------------------------------------------------
_CODENIX_UNIFIED_CACHE="$_CODENIX_CACHE_DIR/codenix-fast-init-v1.zsh"
_CODENIX_EXPECTED_HEADER="# ROOT: $_CODENIX_ROOT"
_codenix_need_rebuild=1

if [[ -f "$_CODENIX_UNIFIED_CACHE" ]]; then
    IFS= read -r _codenix_first_line < "$_CODENIX_UNIFIED_CACHE" || _codenix_first_line=""
    if [[ "$_codenix_first_line" == "$_CODENIX_EXPECTED_HEADER" ]]; then
        _codenix_need_rebuild=0
    fi
    unset _codenix_first_line
fi

if (( _codenix_need_rebuild )); then
    mkdir -p "$_CODENIX_CACHE_DIR" "$_CODENIX_OMP_CACHE_DIR" 2>/dev/null || true
    _codenix_tmp="$_CODENIX_UNIFIED_CACHE.$$.tmp"
    {
        print -r -- "$_CODENIX_EXPECTED_HEADER"

        # Pre-generate Oh My Posh init script
        _codenix_omp_bin=""
        if [[ -x "$_CODENIX_BIN/oh-my-posh" ]]; then
            _codenix_omp_bin="$_CODENIX_BIN/oh-my-posh"
        elif (( $+commands[oh-my-posh] )); then
            _codenix_omp_bin="$commands[oh-my-posh]"
        fi

        if [[ -n "$_codenix_omp_bin" && -f "$_CODENIX_OMP_THEME" ]]; then
            # Strip UTF-8 BOM if present
            if [[ "$(head -c 3 "$_CODENIX_OMP_THEME" 2>/dev/null)" == $'\xEF\xBB\xBF' ]]; then
                tail -c +4 "$_CODENIX_OMP_THEME" > "$_CODENIX_OMP_THEME.$$.nobom" && \
                    mv -f "$_CODENIX_OMP_THEME.$$.nobom" "$_CODENIX_OMP_THEME"
            fi
            _codenix_omp_out="$("$_codenix_omp_bin" init zsh --config "$_CODENIX_OMP_THEME" --print 2>/dev/null || true)"
            if [[ -n "$_codenix_omp_out" ]]; then
                print -r -- 'unset POSH_SESSION_ID'
                print -r -- "$_codenix_omp_out"
            fi
            unset _codenix_omp_out
        fi
        unset _codenix_omp_bin

        # Pre-generate Zoxide init script
        _codenix_zoxide_bin=""
        if [[ -x "$_CODENIX_BIN/zoxide" ]]; then
            _codenix_zoxide_bin="$_CODENIX_BIN/zoxide"
        elif (( $+commands[zoxide] )); then
            _codenix_zoxide_bin="$commands[zoxide]"
        fi

        if [[ -n "$_codenix_zoxide_bin" ]]; then
            _codenix_zoxide_out="$("$_codenix_zoxide_bin" init zsh 2>/dev/null || true)"
            if [[ -n "$_codenix_zoxide_out" ]]; then
                print -r -- "$_codenix_zoxide_out"
            fi
            unset _codenix_zoxide_out
        fi
        unset _codenix_zoxide_bin
    } > "$_codenix_tmp" && mv -f "$_codenix_tmp" "$_CODENIX_UNIFIED_CACHE"
    unset _codenix_tmp
fi
unset _codenix_need_rebuild _CODENIX_EXPECTED_HEADER

[[ -f "$_CODENIX_UNIFIED_CACHE" ]] && source "$_CODENIX_UNIFIED_CACHE"

# -------------------------------------------------------------------------
# History, Editing (Emacs mode), and Completion
# -------------------------------------------------------------------------
HISTFILE="$_CODENIX_DATA/user-data/zsh/history"
mkdir -p "${HISTFILE:h}" 2>/dev/null || true
HISTSIZE=10000
SAVEHIST=10000

setopt APPEND_HISTORY
setopt INC_APPEND_HISTORY
setopt SHARE_HISTORY
setopt HIST_IGNORE_ALL_DUPS
setopt HIST_IGNORE_SPACE
setopt HIST_FIND_NO_DUPS
setopt HIST_REDUCE_BLANKS
setopt AUTO_CD
setopt INTERACTIVE_COMMENTS

bindkey -e

# Completion menu & case-insensitive / partial-path matching
mkdir -p "$_CODENIX_CACHE_DIR" 2>/dev/null || true
autoload -Uz compinit
compinit -C -d "$_CODENIX_CACHE_DIR/.zcompdump"

zstyle ':completion:*' menu select
zstyle ':completion:*' matcher-list 'm:{a-zA-Z}={A-Za-z}' 'r:|[._-]=* r:|=*'
zstyle ':completion:*' list-colors "${(s.:.)LS_COLORS}"
zstyle ':completion:*' squeeze-slashes true

# Prefix history search on Up / Down arrows
autoload -Uz up-line-or-beginning-search down-line-or-beginning-search
zle -N up-line-or-beginning-search
zle -N down-line-or-beginning-search

bindkey '^[[A' up-line-or-beginning-search
bindkey '^[[B' down-line-or-beginning-search
bindkey '^[OA' up-line-or-beginning-search
bindkey '^[OB' down-line-or-beginning-search
[[ -n "${terminfo[kcuu1]:-}" ]] && bindkey "${terminfo[kcuu1]}" up-line-or-beginning-search
[[ -n "${terminfo[kcud1]:-}" ]] && bindkey "${terminfo[kcud1]}" down-line-or-beginning-search
[[ -n "${terminfo[kcbt]:-}" ]] && bindkey "${terminfo[kcbt]}" reverse-menu-complete
bindkey '^[[Z' reverse-menu-complete

# -------------------------------------------------------------------------
# FZF History Search (Ctrl+R) & File Picker (Ctrl+T)
# -------------------------------------------------------------------------
_codenix_fzf_history_widget() {
    if ! (( $+commands[fzf] )); then
        zle history-incremental-search-backward
        return
    fi

    local selected
    selected=$(
        fc -rl 1 |
        awk '{ cmd=$0; sub(/^[[:space:]]*[0-9]+\*?[[:space:]]+/, "", cmd); if (cmd != "" && !seen[cmd]++) print cmd }' |
        fzf --query="$LBUFFER" --no-sort --layout=reverse --height=60% --bind='ctrl-r:toggle-sort'
    )
    local ret=$?
    if [[ -n "$selected" ]]; then
        LBUFFER="$selected"
        RBUFFER=""
    fi
    zle reset-prompt
    return $ret
}
zle -N _codenix_fzf_history_widget
bindkey '^R' _codenix_fzf_history_widget

_codenix_fzf_file_widget() {
    if ! (( $+commands[fzf] )); then
        return
    fi

    local selected
    if (( $+commands[fd] )); then
        selected=$(fd --type f --hidden --follow --exclude .git 2>/dev/null | fzf --layout=reverse --height=60%)
    else
        selected=$(find . -maxdepth 6 -not -path '*/.git*' 2>/dev/null | sed 's|^\./||' | fzf --layout=reverse --height=60%)
    fi
    local ret=$?
    if [[ -n "$selected" ]]; then
        LBUFFER+="${(q-)selected} "
    fi
    zle reset-prompt
    return $ret
}
zle -N _codenix_fzf_file_widget
bindkey '^T' _codenix_fzf_file_widget

# -------------------------------------------------------------------------
# Modern Unix Aliases (dog/dig omitted for cross-platform consistency)
# -------------------------------------------------------------------------
(( $+commands[lsd] ))   && alias ls='lsd' ll='lsd -l' la='lsd -la'
(( $+commands[bat] ))   && alias cat='bat'
(( $+commands[rg] ))    && alias grep='rg'
(( $+commands[fd] ))    && alias find='fd'
(( $+commands[procs] )) && alias ps='procs'
(( $+commands[btm] ))   && alias top='btm'
(( $+commands[dust] ))  && alias du='dust'
(( $+commands[duf] ))   && alias df='duf'
(( $+commands[gping] )) && alias ping='gping'
(( $+commands[xh] ))    && alias http='xh'
(( $+commands[sd] ))    && alias sed='sd'

# -------------------------------------------------------------------------
# Python & replx Integration
# -------------------------------------------------------------------------
_codenix_python_env() {
    local is_activated=0
    local env_dir="$_CODENIX_GLOBAL_VENV"
    if [[ -n "${VIRTUAL_ENV:-}" ]]; then
        is_activated=1
        env_dir="$VIRTUAL_ENV"
    fi

    if [[ ! -f "$env_dir/pyvenv.cfg" ]]; then
        if (( is_activated )); then
            print -u2 -r -- "Not a Python virtual environment: $env_dir"
        else
            print -u2 -r -- "The CodeNix global Python environment is unavailable: $env_dir"
        fi
        return 1
    fi

    local py_exe="$env_dir/bin/python"
    [[ ! -x "$py_exe" && -x "$env_dir/bin/python3" ]] && py_exe="$env_dir/bin/python3"
    if [[ ! -x "$py_exe" ]]; then
        if (( is_activated )); then
            print -u2 -r -- "The active virtual environment is unavailable: $env_dir"
        else
            print -u2 -r -- "The CodeNix global Python interpreter is unavailable: $py_exe"
        fi
        return 1
    fi

    print -r -- "$env_dir"
}

_codenix_py_runner() {
    local file_path="$1"
    local env_dir
    env_dir=$(_codenix_python_env) || return 1

    local first_line=""
    IFS= read -r first_line < "$file_path" || true
    first_line="${first_line%$'\r'}"

    # Match #!replx, #! replx, #!/usr/bin/env replx, #!/usr/bin/env -S replx, etc.
    if [[ "$first_line" =~ '^#![[:space:]]*([^[:space:]]*[\\/])?(env[[:space:]]+(-[^[:space:]][[:space:]]+)?)?replx(\.exe)?([[:space:]]|$)' ]]; then
        local runner="$env_dir/bin/replx"
        if [[ ! -x "$runner" ]]; then
            print -u2 -r -- "replx is not installed in the selected Python environment: $runner"
            return 1
        fi
        print -r -- "$runner"
        return 0
    fi

    if [[ -x "$env_dir/bin/python" ]]; then
        print -r -- "$env_dir/bin/python"
    else
        print -r -- "$env_dir/bin/python3"
    fi
}

_codenix_run_py() {
    local file_path="$1"
    shift
    local runner
    runner=$(_codenix_py_runner "$file_path") || return 1
    "$runner" "$file_path" "$@"
}

# Native Zsh suffix alias: allows running `foo.py`, `./foo.py`, `./ch1/foo.py` directly
# while keeping the command unchanged on screen and in history.
alias -s py=_codenix_run_py
alias -s PY=_codenix_run_py

_codenix_python_dispatch() {
    local target_file=""
    local arg
    local idx=0

    for arg in "$@"; do
        (( idx++ ))
        case "$arg" in
            -c|-m|--version|-V|-h|--help)
                break
                ;;
            -*)
                continue
                ;;
            *)
                if (( idx == 1 )) && [[ "${arg:l}" == *.py ]] && [[ -f "$arg" ]]; then
                    target_file="$arg"
                fi
                break
                ;;
        esac
    done

    if [[ -n "$target_file" ]]; then
        shift
        _codenix_run_py "$target_file" "$@"
    else
        local env_dir
        env_dir=$(_codenix_python_env) || return 1
        local py_exe="$env_dir/bin/python"
        [[ ! -x "$py_exe" && -x "$env_dir/bin/python3" ]] && py_exe="$env_dir/bin/python3"
        "$py_exe" "$@"
    fi
}

python()  { _codenix_python_dispatch "$@"; }
python3() { _codenix_python_dispatch "$@"; }
py()      { _codenix_python_dispatch "$@"; }

# -------------------------------------------------------------------------
# Navigation, History Cleanup, and Modern Unix Help (??)
# -------------------------------------------------------------------------
alias ..='cd ..'
alias ...='cd ../..'
alias ....='cd ../../..'

clh() {
    [[ -f "$HISTFILE" ]] && rm -f "$HISTFILE"
    fc -p
    fc -P
    print -r -- "Terminal history cleared."
}

_codenix_show_modern_unix_help() {
    local -A descriptions aliases
    descriptions=(
        bat       "A cat(1) clone with syntax highlighting and Git integration"
        broot     "A tree explorer and a customizable launcher"
        btm       "A customizable cross-platform graphical process/system monitor"
        cheat     "Create and view interactive cheatsheets on the command-line"
        curlie    "The power of curl with the ease of use of httpie (curl frontend)"
        delta     "A viewer for git and diff output"
        duf       "Disk Usage/Free Utility - a better df alternative"
        dust      "A more intuitive version of du in rust"
        fd        "A simple, fast and user-friendly alternative to find"
        fzf       "A command-line fuzzy finder"
        gping     "Ping, but with a graph"
        hyperfine "A command-line benchmarking tool"
        jq        "Command-line JSON processor"
        lsd       "An ls command with a lot of pretty colors and some other stuff"
        procs     "A modern replacement for ps"
        rg        "Recursively searches the current directory for a regex pattern"
        sd        "Intuitive find & replace CLI (sed alternative)"
        xh        "A friendly and fast tool for sending HTTP requests"
        zoxide    "A smarter cd command for your terminal"
    )
    aliases=(
        bat   "cat"
        btm   "top"
        duf   "df"
        dust  "du"
        fd    "find"
        gping "ping"
        lsd   "ls, ll, la"
        procs "ps"
        rg    "grep"
        sd    "sed"
        xh    "http"
        zoxide "z"
    )

    print -P "\n%F{cyan}Modern Unix Commands (CodeNix):%f"
    print -P "%F{240}${(l:80::=:)}%f"

    local name found=0
    for name in ${(ok)descriptions}; do
        if [[ -x "$_CODENIX_BIN/$name" ]] || (( $+commands[$name] )); then
            found=1
            local alias_col=""
            [[ -n "${aliases[$name]:-}" ]] && alias_col="[${aliases[$name]}]"
            printf "  \033[32m%-12s\033[0m\033[33m%-14s\033[0m\033[37m%s\033[0m\n" \
                "$name" "$alias_col" "${descriptions[$name]}"
        fi
    done

    if (( ! found )); then
        print -P "%F{red}No modern Unix tools are currently installed in PATH.%f"
    fi
    print ""
}

alias '??'='_codenix_show_modern_unix_help'
