#!/bin/sh
set -eu

REPO="Yabuki0707/pass-the-paper"
VERSION="${NWZL_VERSION:-}"
INSTALL_DIR="${NWZL_INSTALL_DIR:-$HOME/.local/share/nwzl}"
BIN_DIR="${NWZL_BIN_DIR:-$HOME/.local/bin}"
FLAVOR="self-contained"

if [ "${NWZL_NET10:-}" = "1" ] || [ "${NWZL_NET10:-}" = "true" ]; then
    FLAVOR="net10"
fi

err() {
    printf 'Error: %s\n' "$1" >&2
    exit 1
}

need_cmd() {
    command -v "$1" >/dev/null 2>&1
}

fetch_stdout() {
    url="$1"
    if need_cmd curl; then
        curl -fsSL -H "User-Agent: nwzl-installer" -H "Accept: application/vnd.github+json" "$url"
    elif need_cmd wget; then
        wget -qO- --header="User-Agent: nwzl-installer" --header="Accept: application/vnd.github+json" "$url"
    else
        err "Neither curl nor wget is installed."
    fi
}

download_file() {
    url="$1"
    out="$2"
    if need_cmd curl; then
        curl -fsSL -H "User-Agent: nwzl-installer" -o "$out" "$url"
    elif need_cmd wget; then
        wget -qO "$out" --header="User-Agent: nwzl-installer" "$url"
    else
        err "Neither curl nor wget is installed."
    fi
}

sha256_file() {
    file="$1"
    if need_cmd sha256sum; then
        sha256sum "$file" | awk '{print tolower($1)}'
    elif need_cmd shasum; then
        shasum -a 256 "$file" | awk '{print tolower($1)}'
    else
        err "Neither sha256sum nor shasum is installed; cannot verify checksum."
    fi
}

OS="$(uname -s)"
case "$OS" in
    Linux) ;;
    *) err "Unsupported OS '$OS'. This installer targets Linux." ;;
esac

ARCH="$(uname -m)"
case "$ARCH" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) err "Unsupported architecture '$ARCH'." ;;
esac

if [ -z "$VERSION" ]; then
    API_URL="https://api.github.com/repos/$REPO/releases/latest"
    METADATA="$(fetch_stdout "$API_URL")" || err "Failed to fetch latest release metadata from $REPO."
else
    METADATA=""
    if METADATA="$(fetch_stdout "https://api.github.com/repos/$REPO/releases/tags/$VERSION" 2>/dev/null)"; then
        :
    else
        case "$VERSION" in
            v*) err "Could not find release '$VERSION' in $REPO." ;;
            *) METADATA="$(fetch_stdout "https://api.github.com/repos/$REPO/releases/tags/v$VERSION")" || err "Could not find release '$VERSION' in $REPO." ;;
        esac
    fi
fi

# Extract browser_download_url entries without requiring jq.
URLS="$(printf '%s\n' "$METADATA" | tr ',' '\n' | sed -n 's/.*"browser_download_url"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')"
TAG="$(printf '%s\n' "$METADATA" | tr ',' '\n' | sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' | head -n 1)"

ASSET_URL="$(printf '%s\n' "$URLS" | grep "${RID}-${FLAVOR}\.tar\.gz$" | head -n 1 || true)"
ARCHIVE_KIND="tar.gz"
if [ -z "$ASSET_URL" ]; then
    ASSET_URL="$(printf '%s\n' "$URLS" | grep "${RID}-${FLAVOR}\.zip$" | head -n 1 || true)"
    ARCHIVE_KIND="zip"
fi
[ -n "$ASSET_URL" ] || err "Release ${TAG:-unknown} does not contain a ${RID}-${FLAVOR} (.tar.gz or .zip) asset."

SUMS_URL="$(printf '%s\n' "$URLS" | grep '/SHA256SUMS\.txt$' | head -n 1 || true)"
[ -n "$SUMS_URL" ] || err "Release ${TAG:-unknown} is missing SHA256SUMS.txt; aborting unverified install."

ASSET_NAME="$(basename "$ASSET_URL")"
TMPDIR_WORK="$(mktemp -d)"
trap 'rm -rf "$TMPDIR_WORK"' EXIT INT TERM

ARCHIVE_PATH="$TMPDIR_WORK/$ASSET_NAME"
SUMS_PATH="$TMPDIR_WORK/SHA256SUMS.txt"

printf 'Downloading %s (%s)...\n' "$ASSET_NAME" "${TAG:-latest}"
download_file "$ASSET_URL" "$ARCHIVE_PATH"

printf 'Downloading SHA256SUMS.txt...\n'
download_file "$SUMS_URL" "$SUMS_PATH"

EXPECTED_HASH="$(awk -v target="$ASSET_NAME" '
    {
        if (NF >= 2) {
            name = $2
            sub(/^\*/, "", name)
            n = split(name, parts, "/")
            base = parts[n]
            if (base == target) {
                print tolower($1)
                exit
            }
        }
    }
' "$SUMS_PATH")"

[ -n "$EXPECTED_HASH" ] || err "No SHA-256 entry found for '$ASSET_NAME' in SHA256SUMS.txt."

ACTUAL_HASH="$(sha256_file "$ARCHIVE_PATH")"
if [ "$ACTUAL_HASH" != "$EXPECTED_HASH" ]; then
    err "SHA-256 verification FAILED for $ASSET_NAME! Expected $EXPECTED_HASH, got $ACTUAL_HASH."
fi
printf 'SHA-256 verified: %s\n' "$ACTUAL_HASH"

EXTRACT_DIR="$TMPDIR_WORK/extracted"
mkdir -p "$EXTRACT_DIR"

if [ "$ARCHIVE_KIND" = "tar.gz" ]; then
    need_cmd tar || err "tar is required to extract $ASSET_NAME."
    tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR"
else
    need_cmd unzip || err "unzip is required to extract $ASSET_NAME."
    unzip -q "$ARCHIVE_PATH" -d "$EXTRACT_DIR"
fi

SOURCE_DIR="$EXTRACT_DIR"
if [ ! -f "$SOURCE_DIR/nwzl" ]; then
    FOUND_BIN="$(find "$EXTRACT_DIR" -maxdepth 2 -type f -name nwzl | head -n 1 || true)"
    [ -n "$FOUND_BIN" ] || err "Extracted archive does not contain the 'nwzl' binary."
    SOURCE_DIR="$(dirname "$FOUND_BIN")"
fi

PARENT_DIR="$(dirname "$INSTALL_DIR")"
mkdir -p "$PARENT_DIR" "$BIN_DIR"

STAGE_DIR="${INSTALL_DIR}.new.$$"
rm -rf "$STAGE_DIR"
cp -R "$SOURCE_DIR" "$STAGE_DIR"
chmod +x "$STAGE_DIR/nwzl"

rm -rf "$INSTALL_DIR"
mv "$STAGE_DIR" "$INSTALL_DIR"
ln -sf "$INSTALL_DIR/nwzl" "$BIN_DIR/nwzl"

printf '\nInstalled nwzl %s to %s\n' "${TAG:-}" "$INSTALL_DIR"
printf 'Symlinked %s/nwzl -> %s/nwzl\n\n' "$BIN_DIR" "$INSTALL_DIR"
printf 'Next steps:\n'
printf '  nwzl init --dir ./local\n'
printf '  nwzl doctor --config ./local/nwzl.json\n'

case ":$PATH:" in
    *":$BIN_DIR:"*) ;;
    *)
        printf '\nNote: %s is not in your PATH. Add it with:\n' "$BIN_DIR"
        printf '  export PATH="%s:$PATH"\n' "$BIN_DIR"
        ;;
esac
