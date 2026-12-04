#!/usr/bin/env sh
# CodeNix one-line bootstrap installer for macOS and Linux.
# Downloads the single-file TUI binary via curl (avoids macOS Gatekeeper quarantine).
# Usage: curl -fsSL https://github.com/PlanXLab/CodeNix/releases/latest/download/install.sh | sh

set -eu

REPO="${CODENIX_REPO:-PlanXLab/CodeNix}"
BASE_URL="https://github.com/${REPO}/releases/latest/download"
OS="$(uname -s)"
ARCH="$(uname -m)"

case "$ARCH" in
    x86_64|amd64)   ARCH_NORM="x64" ;;
    arm64|aarch64)  ARCH_NORM="arm64" ;;
    *)
        printf "Unsupported architecture: %s\n" "$ARCH" >&2
        exit 1
        ;;
esac

case "$OS" in
    Darwin) ASSET="codenix-macos-${ARCH_NORM}" ;;
    Linux)  ASSET="codenix-linux-${ARCH_NORM}" ;;
    *)
        printf "Unsupported operating system: %s\n" "$OS" >&2
        exit 1
        ;;
esac

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/codenix-bootstrap.XXXXXX")"
trap 'rm -rf "$TMP_DIR"' EXIT

printf "Downloading %s...\n" "$ASSET"
curl -fsSL "${BASE_URL}/${ASSET}" -o "${TMP_DIR}/codenix"
chmod +x "${TMP_DIR}/codenix"
if [ "$OS" = "Darwin" ]; then
    xattr -d com.apple.quarantine "${TMP_DIR}/codenix" 2>/dev/null || true
fi

exec "${TMP_DIR}/codenix" "$@"
