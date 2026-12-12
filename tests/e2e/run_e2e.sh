#!/usr/bin/env bash
set -euo pipefail

# One-command local test runner for Calorie Tracker:
#   1. Runs `dotnet test` (unit & SQLite integration tests)
#   2. Builds `CalorieTracker.Web`
#   3. Starts the local Blazor WebAssembly server on a free port
#   4. Runs the full 3-run WebKit E2E QA suite (onboarding, diary, foods, progress,
#      settings, CSV/SQLite exports, cold-restart persistence, zero 404/JS errors)
#   5. Cleanly stops the server on exit
#
# Usage:
#   ./tests/e2e/run_e2e.sh
#   ./tests/e2e/run_e2e.sh --runs 10 --report ignored/e2e-10x-report.md

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
VENV_DIR="$SCRIPT_DIR/.venv"
PORT="${E2E_PORT:-5311}"
URL="http://localhost:${PORT}"
SERVER_PID=""
EXTRA_ARGS=()

while [[ $# -gt 0 ]]; do
    case "$1" in
        --report)
            EXTRA_ARGS+=(--report "$2")
            shift 2
            ;;
        --runs)
            EXTRA_ARGS+=(--runs "$2")
            shift 2
            ;;
        *)
            echo "Unknown argument: $1"
            exit 1
            ;;
    esac
done

cleanup() {
    if [[ -n "$SERVER_PID" ]] && kill -0 "$SERVER_PID" 2>/dev/null; then
        kill "$SERVER_PID" 2>/dev/null || true
        wait "$SERVER_PID" 2>/dev/null || true
    fi
}
trap cleanup EXIT

cd "$ROOT_DIR"

echo "=== 1/4 Running .NET unit & integration tests ==="
dotnet test --nologo

echo ""
echo "=== 2/4 Building CalorieTracker.Web ==="
dotnet build src/CalorieTracker.Web --nologo

echo ""
echo "=== 3/4 Ensuring Playwright + WebKit environment ==="
if [[ ! -x "$VENV_DIR/bin/python" ]]; then
    python3 -m venv "$VENV_DIR"
    "$VENV_DIR/bin/pip" install --quiet playwright
fi
# Ensure WebKit browser is installed (fast no-op if already cached in ~/Library/Caches/ms-playwright)
"$VENV_DIR/bin/playwright" install webkit >/dev/null

echo ""
echo "=== 4/4 Starting local server on $URL and running 3-pass E2E suite ==="
ASPNETCORE_ENVIRONMENT=Development dotnet run \
    --project src/CalorieTracker.Web \
    --no-build \
    --no-launch-profile \
    --urls "$URL" >/tmp/calorie-tracker-e2e-server.log 2>&1 &
SERVER_PID=$!

# Wait up to 20s for the server to listen
for _ in $(seq 1 40); do
    if curl -sSf "$URL" >/dev/null 2>&1; then
        break
    fi
    sleep 0.5
done

if ! curl -sSf "$URL" >/dev/null 2>&1; then
    echo "ERROR: Server failed to start on $URL. Log:"
    cat /tmp/calorie-tracker-e2e-server.log
    exit 1
fi

"$VENV_DIR/bin/python" "$SCRIPT_DIR/e2e_suite.py" --url "$URL" "${EXTRA_ARGS[@]}"
