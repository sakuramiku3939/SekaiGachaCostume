#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
PID_FILE="$ROOT/.local_cache/server.pid"
TARGET_SCRIPT="$ROOT/web_host/server.py"

collect_pids() {
  local pids=()
  if [ -f "$PID_FILE" ]; then
    local fpid
    fpid="$(tr -dc '0-9' < "$PID_FILE" || true)"
    if [ -n "$fpid" ] && kill -0 "$fpid" 2>/dev/null; then
      local cmd
      cmd="$(ps -p "$fpid" -o command= 2>/dev/null || true)"
      if [[ "$cmd" == *"web_host/server.py"* ]]; then
        pids+=("$fpid")
      fi
    fi
  fi

  while IFS= read -r line; do
    [ -z "$line" ] && continue
    local p="${line%% *}"
    local rest="${line#* }"
    if [[ "$rest" == *"$TARGET_SCRIPT"* ]] || [[ "$rest" == *"web_host/server.py"* && "$rest" == *"--port"* ]]; then
      local dup=0
      for existing in "${pids[@]+"${pids[@]}"}"; do
        if [ "$existing" = "$p" ]; then
          dup=1
          break
        fi
      done
      if [ "$dup" -eq 0 ] && [ "$p" != "$$" ]; then
        pids+=("$p")
      fi
    fi
  done < <(ps -axo pid=,command= 2>/dev/null | grep -F "web_host/server.py" | grep -v grep || true)

  if [ "${#pids[@]}" -gt 0 ]; then
    printf '%s\n' "${pids[@]}"
  fi
}

PIDS=()
while IFS= read -r p; do
  [ -n "$p" ] && PIDS+=("$p")
done < <(collect_pids)

if [ "${#PIDS[@]}" -eq 0 ]; then
  rm -f "$PID_FILE"
  echo "未发现运行中的 SekaiGachaCostume 服务。"
  exit 0
fi

echo "正在停止 SekaiGachaCostume 服务（PID: ${PIDS[*]}）…"
for p in "${PIDS[@]}"; do
  kill -TERM "$p" 2>/dev/null || true
done

is_alive() {
  local p="$1"
  kill -0 "$p" 2>/dev/null || return 1
  local st
  st="$(ps -p "$p" -o stat= 2>/dev/null | tr -d '[:space:]' || true)"
  [ -n "$st" ] && [[ "$st" != Z* ]]
}

# 最多等待 3 秒优雅退出
for _ in $(seq 1 30); do
  alive=0
  for p in "${PIDS[@]}"; do
    if is_alive "$p"; then
      alive=1
      break
    fi
  done
  [ "$alive" -eq 0 ] && break
  sleep 0.1
done

# 若仍有残留则强制结束
for p in "${PIDS[@]}"; do
  if is_alive "$p"; then
    echo "PID $p 未及时响应 SIGTERM，执行 SIGKILL…"
    kill -KILL "$p" 2>/dev/null || true
  fi
done

rm -f "$PID_FILE"
echo "SekaiGachaCostume 服务已关闭。"
