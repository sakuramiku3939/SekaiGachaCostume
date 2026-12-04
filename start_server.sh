#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"

# 如本机存在未提交的 .env.local，自动加载本地环境配置（如 SEKAI_PYTHON / SEKAI_MASTER_DIR 等）
if [ -f "$ROOT/.env.local" ]; then
  # shellcheck disable=SC1091
  source "$ROOT/.env.local"
fi

if [ -n "${SEKAI_PYTHON:-}" ]; then
  PYTHON="$SEKAI_PYTHON"
elif [ -x "$ROOT/.venv/bin/python" ]; then
  PYTHON="$ROOT/.venv/bin/python"
elif command -v python3 >/dev/null 2>&1; then
  PYTHON="$(command -v python3)"
else
  echo "错误：未找到 Python 3，请先安装 Python 3.10+ 或创建 .venv 虚拟环境。" >&2
  exit 1
fi

if ! "$PYTHON" -c "import UnityPy, PIL" >/dev/null 2>&1; then
  echo "错误：当前 Python ($PYTHON) 缺少必要依赖（UnityPy / Pillow）。" >&2
  echo "请先运行：\"$PYTHON\" -m pip install -r \"$ROOT/requirements.txt\"" >&2
  exit 1
fi

HOST="${HOST:-127.0.0.1}"
PORT="${PORT:-8790}"

echo "启动 SekaiGachaCostume 本机服务：http://${HOST}:${PORT}/"
exec "$PYTHON" "$ROOT/web_host/server.py" --host "$HOST" --port "$PORT" "$@"
