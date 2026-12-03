#!/usr/bin/env bash
# Keeps downloads.tkvsc.dev in step with GitHub releases. Run it on the download server every few minutes
# (see tkvsc-downloads-sync.timer). It needs no GitHub login and nothing opened on the router.
#
# It asks GitHub which release is latest (pre-releases never are), downloads that release's four VSIXs into the
# download folder next to the older ones, then points the four "Redirect 302 /tkvsc/latest/..." lines in .htaccess
# at the new version. Other lines in .htaccess are left alone. When nothing changed it exits without writing.
#
# Settings (environment variables, normally from /etc/default/tkvsc-downloads-sync):
#   DOWNLOAD_DIR  folder served as https://downloads.tkvsc.dev/tkvsc/  (required)
#   HTACCESS      the .htaccess holding the /tkvsc/latest redirects     (required)
#   REPO          GitHub repository                                     (default BladesawStudios/totk-vscode)
set -euo pipefail

REPO="${REPO:-BladesawStudios/totk-vscode}"
DOWNLOAD_DIR="${DOWNLOAD_DIR:?set DOWNLOAD_DIR to the folder served as /tkvsc/}"
HTACCESS="${HTACCESS:?set HTACCESS to the .htaccess with the /tkvsc/latest redirects}"
TARGETS=(win32-x64 linux-x64 darwin-x64 darwin-arm64)

log() { echo "$(date -u +%FT%TZ) $*"; }

# Only one run at a time, in case a download outlasts the timer interval.
if command -v flock >/dev/null; then
    exec 9>"${TMPDIR:-/tmp}/tkvsc-downloads-sync.lock"
    rc=0; flock -n -E 200 9 || rc=$?
    if [ "$rc" -eq 200 ]; then log "another run is still going"; exit 0; fi
    if [ "$rc" -ne 0 ]; then log "could not take the lock (flock exit $rc)"; exit 1; fi
fi

[ -d "$DOWNLOAD_DIR" ] || { log "DOWNLOAD_DIR $DOWNLOAD_DIR does not exist"; exit 1; }
[ -f "$HTACCESS" ] || { log "HTACCESS $HTACCESS does not exist"; exit 1; }

# github.com/<repo>/releases/latest redirects to .../releases/tag/<tag>; that needs no API token and has no rate limit.
latest_url=$(curl -fsS -o /dev/null -w '%{redirect_url}' "https://github.com/$REPO/releases/latest")
tag="${latest_url##*/tag/}"
version="${tag#v}"
if ! [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    log "could not read the latest release from '$latest_url'"
    exit 1
fi

line_re='^(Redirect[[:space:]]+30[12][[:space:]]+/tkvsc/latest/[^[:space:]]+[[:space:]]+[^[:space:]]*/totk-vscode-(win32-x64|linux-x64|darwin-x64|darwin-arm64)-)[^[:space:]/]+(\.vsix)[[:space:]]*$'
current=$(grep -cE "$line_re" "$HTACCESS" || true)
if [ "$current" -ne 4 ]; then
    log "expected 4 /tkvsc/latest redirect lines in $HTACCESS, found $current; not changing anything"
    exit 1
fi

missing=()
for target in "${TARGETS[@]}"; do
    [ -s "$DOWNLOAD_DIR/totk-vscode-$target-$version.vsix" ] || missing+=("$target")
done
up_to_date=$(grep -E "$line_re" "$HTACCESS" | grep -c -- "-$version\.vsix" || true)
if [ "${#missing[@]}" -eq 0 ] && [ "$up_to_date" -eq 4 ]; then
    exit 0
fi

log "syncing $tag"
for target in "${missing[@]}"; do
    name="totk-vscode-$target-$version.vsix"
    part="$DOWNLOAD_DIR/.$name.part"
    log "downloading $name"
    if ! curl -fsSL --retry 3 -o "$part" "https://github.com/$REPO/releases/download/$tag/$name"; then
        rm -f "$part"
        log "download failed for $name; the release may still be uploading, so this is retried next run"
        exit 1
    fi
    # A VSIX is a zip: anything else (an error page, a cut-off file) is not published.
    if [ "$(head -c 2 "$part")" != "PK" ] || [ "$(wc -c < "$part")" -lt 1000000 ]; then
        rm -f "$part"
        log "$name is not a valid VSIX; not publishing it"
        exit 1
    fi
    chmod 644 "$part"
    mv -f "$part" "$DOWNLOAD_DIR/$name"
done

# Only switch the redirects once all four files are in place, so /latest never points at a missing file.
new="$HTACCESS.new.$$"
sed -E "s#$line_re#\\1$version\\3#" "$HTACCESS" > "$new"
if [ "$(grep -E "$line_re" "$new" | grep -c -- "-$version\.vsix")" -ne 4 ]; then
    rm -f "$new"
    log "rewriting $HTACCESS did not update all 4 redirects; left it as it was"
    exit 1
fi
chmod --reference="$HTACCESS" "$new" 2>/dev/null || chmod 644 "$new"
mv -f "$new" "$HTACCESS"
log "/tkvsc/latest now points at $version"
