#!/bin/bash
# Claude Code Stop 훅(.claude/settings.local.json)이 작업이 끝날 때마다 실행한다.
# 마지막 재시작 뒤 사이트 코드(src/HnPaper.Web, bin·obj 제외)가 바뀌었으면 빌드해 보고,
# 빌드가 되면 launchd 서비스(com.d9.hn-paper-web)를 다시 띄운다. 서비스는 run-site.sh로 Release 게시 후 5080 포트로 뜬다.
# 빌드가 안 되면 떠 있는 사이트를 내리지 않는다.
# 맥미니에서는 이 사이트를 부팅 데몬(com.d9.boot-web)이 tmux 세션 auto-hn-paper(-L svc)로 띄우고,
# 세션 안 루프가 run-site.sh를 다시 돌린다. 그래서 5080을 듣는 프로세스를 끝내는 것으로 다시 띄운다
# (LaunchAgent com.d9.hn-paper-web로 돌 때도 KeepAlive라 같다).
set -uo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
STAMP="$ROOT/.build/.site-restarted"
export PATH="/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# 파일뿐 아니라 폴더도 본다. 파일을 지우면 그 파일은 없지만 담긴 폴더의 수정 시각이 바뀐다.
if [ -f "$STAMP" ] && [ -z "$(find "$ROOT/src/HnPaper.Web" \( -path '*/bin' -o -path '*/obj' \) -prune -o -newer "$STAMP" -print -quit)" ]; then
  exit 0
fi

if ! dotnet build "$ROOT/src/HnPaper.Web" -v q >/dev/null 2>&1; then
  echo '{"systemMessage":"사이트 코드 빌드가 실패해 5080 사이트는 다시 띄우지 않았습니다."}'
  exit 0
fi

mkdir -p "$ROOT/.build"
touch "$STAMP"
if ! tmux -L svc has-session -t "=auto-hn-paper" 2>/dev/null && ! launchctl print "gui/$(id -u)/com.d9.hn-paper-web" >/dev/null 2>&1; then
  echo '{"systemMessage":"5080 사이트를 다시 띄워 줄 tmux 세션(auto-hn-paper)도 launchd 서비스도 없어 다시 띄우지 않았습니다."}'
  exit 0
fi
PID=$(lsof -tiTCP:5080 -sTCP:LISTEN 2>/dev/null | head -1)
[ -n "$PID" ] && kill "$PID"
echo '{"systemMessage":"사이트 코드가 바뀌어 5080 사이트를 다시 띄웠습니다."}'
