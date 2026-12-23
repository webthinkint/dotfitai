#!/usr/bin/env bash
# runtime/deploy/release-live.sh <tag> — put a tagged version live.
#
#   1. build and test exactly what the tag holds, not this checkout
#   2. install it, root-owned, as /opt/dotfit/releases/<tag>
#   3. point /opt/dotfit/current at it, restart dotfit-live, wait for /healthz, and go
#      back to the previous release if it does not answer
#
# Before the switch it also refreshes ~/.local/bin/dotfit-turn-log from this checkout,
# not from the tag, so a rollback never brings back an older viewer.
#
# A tag that is already installed skips to step 3, so releasing the previous tag is
# the rollback. Run it as yourself: it asks for sudo, and only the install and the
# switch use it. The account and /etc/dotfit/live.env are set up once, by hand:
# runtime/README.md, "Live".

set -euo pipefail

SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)
REPO_ROOT=$(cd "$SCRIPT_DIR/../.." && pwd)
LIVE=/opt/dotfit
ETC=/etc
LIVE_ENV="$ETC/dotfit/live.env"
ACCOUNT=dotfit-live
UNIT=dotfit-live.service
JOURNAL_CONF=journald@dotfit-live.conf
HEALTHZ=http://127.0.0.1:5300/healthz

fail() { echo "ERROR: $*" >&2; exit 1; }

[ $# -eq 1 ] || fail "usage: release-live.sh <tag>"
[ "$(id -u)" -ne 0 ] || fail "run it as yourself, not with sudo: the build must not run as root"
TAG=$1
[[ $TAG =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || fail "'$TAG' is not a usable tag name"
COMMIT=$(git -C "$REPO_ROOT" rev-parse --verify --quiet "refs/tags/$TAG^{commit}") \
    || fail "no tag '$TAG' here (git tag -a $TAG, then git push origin $TAG)"
RELEASE="$LIVE/releases/$TAG"

# --- 0. what must already be there --------------------------------------------
id "$ACCOUNT" > /dev/null 2>&1 || fail "no $ACCOUNT account: see runtime/README.md, \"Live\""
sudo test -f "$LIVE_ENV" || fail "$LIVE_ENV is missing: see runtime/README.md, \"Live\""
# Names only: this must never print a value.
for name in AZURE_SEARCH_ADMIN_KEY DOTFIT_SERVICE_AUTH; do
    if sudo grep -qE "^[[:space:]]*(export[[:space:]]+)?$name[[:space:]]*=[[:space:]]*[^[:space:]#]" "$LIVE_ENV"; then
        fail "$LIVE_ENV sets $name, which live must not have"
    fi
done

# --- 1 and 2. build, test, install --------------------------------------------
if sudo test -d "$RELEASE"; then
    [ "$(sudo cat "$RELEASE/COMMIT")" = "$COMMIT" ] \
        || fail "$TAG is installed from another commit; use a new tag rather than moving one"
    echo "$TAG is already installed"
else
    BUILD=$(mktemp -d)
    trap 'rm -rf "$BUILD"' EXIT
    mkdir "$BUILD/src" "$BUILD/release"
    git -C "$REPO_ROOT" archive "$COMMIT" runtime assistant pipeline-output/aliases \
        | tar -x -C "$BUILD/src"

    echo "testing $TAG (${COMMIT:0:9})…"
    dotnet test "$BUILD/src/runtime" > "$BUILD/test.log" 2>&1 \
        || { grep -vE '^ +at |^ +Stack Trace:' "$BUILD/test.log" | tail -n 20 >&2; fail "the tests fail at $TAG"; }
    echo "building…"
    dotnet publish "$BUILD/src/runtime/src/DotFit.Assistant.Service" -c Release \
        -o "$BUILD/release/service" > "$BUILD/publish.log" 2>&1 \
        || { tail -n 30 "$BUILD/publish.log" >&2; fail "the build fails at $TAG"; }

    mkdir -p "$BUILD/release/assistant" "$BUILD/release/pipeline-output/aliases" "$BUILD/release/deploy"
    cp -r "$BUILD/src/assistant/prompt" "$BUILD/src/assistant/references" \
        "$BUILD/src/assistant/sources.yaml" "$BUILD/release/assistant/"
    cp "$BUILD/src/pipeline-output/aliases/alias_table.json" "$BUILD/release/pipeline-output/aliases/"
    cp "$BUILD/src/runtime/deploy/$UNIT" "$BUILD/src/runtime/deploy/$JOURNAL_CONF" "$BUILD/release/deploy/"
    ln -s "$LIVE_ENV" "$BUILD/release/.env"
    echo "$COMMIT" > "$BUILD/release/COMMIT"

    # Unpacked beside its final name and then renamed, so a release directory is
    # either whole or absent.
    sudo rm -rf "$RELEASE.partial"
    sudo mkdir -p "$RELEASE.partial"
    tar -C "$BUILD/release" --owner=0 --group=0 --mode='u=rwX,go=rX' -c . \
        | sudo tar -x -p -C "$RELEASE.partial"
    sudo mv -T "$RELEASE.partial" "$RELEASE"
    echo "installed $RELEASE"
fi

# --- the turn-log command on PATH ---------------------------------------------
# Before the switch, so a failure here leaves live untouched.
mkdir -p "$HOME/.local/bin"
install -m 0755 "$SCRIPT_DIR/turn-log" "$HOME/.local/bin/dotfit-turn-log"
echo "installed ~/.local/bin/dotfit-turn-log"

# --- 3. switch ----------------------------------------------------------------
switch_to() {
    local release=$1
    if ! sudo cmp -s "$release/deploy/$JOURNAL_CONF" "$ETC/systemd/$JOURNAL_CONF"; then
        sudo install -m 644 "$release/deploy/$JOURNAL_CONF" "$ETC/systemd/$JOURNAL_CONF"
        sudo systemctl try-restart systemd-journald@dotfit-live.service
    fi
    sudo install -m 644 "$release/deploy/$UNIT" "$ETC/systemd/system/$UNIT"
    # A rename, so there is no moment without a current release.
    sudo ln -sfn "$release" "$LIVE/current.new"
    sudo mv -T "$LIVE/current.new" "$LIVE/current"
    sudo systemctl daemon-reload
    sudo systemctl enable --quiet "$UNIT"
    sudo systemctl reset-failed "$UNIT" 2> /dev/null || true
    # Answers already streaming get up to 30 seconds to finish first.
    sudo systemctl restart "$UNIT"
}

healthy() {
    for _ in $(seq 1 30); do
        curl -sf "$HEALTHZ" > /dev/null 2>&1 && return 0
        sleep 1
    done
    return 1
}

PREVIOUS=$(readlink "$LIVE/current" || true)
echo "switching to ${TAG}…"
switch_to "$RELEASE"
if healthy; then
    echo "live: $TAG${PREVIOUS:+ (was $(basename "$PREVIOUS"))}"
    echo "healthz: $(curl -s "$HEALTHZ")"
    exit 0
fi

echo "$TAG did not answer. Its log:" >&2
sudo journalctl --namespace=dotfit-live -u "$UNIT" -n 20 --no-pager >&2 || true
if [ -z "$PREVIOUS" ] || [ "$PREVIOUS" = "$RELEASE" ]; then
    fail "$TAG is not running and there is no other release to go back to"
fi
echo "going back to $(basename "$PREVIOUS")…" >&2
switch_to "$PREVIOUS"
healthy || fail "$(basename "$PREVIOUS") does not answer either: live is DOWN"
fail "$TAG was not released; $(basename "$PREVIOUS") is live again"
