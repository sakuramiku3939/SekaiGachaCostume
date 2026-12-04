#!/usr/bin/env python3
"""SekaiGachaCostume 本机服务：托管 WebGL 播放器、换装控制台与官方 CDN 按需 WebGL 转包接口。"""
from __future__ import annotations

import argparse
import json
import mimetypes
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
import traceback
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, quote, urlparse

HERE = Path(__file__).resolve().parent
PROJECT_ROOT = HERE.parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

from bundle_converter import CONVERTER_VERSION, OfficialAssetManager, load_asset_source  # noqa: E402
from costume_catalog import CostumeCatalog  # noqa: E402
from hair_swap_processor import HairSwapProcessor  # noqa: E402

mimetypes.add_type("application/wasm", ".wasm")
mimetypes.add_type("application/javascript", ".js")
mimetypes.add_type("application/octet-stream", ".data")
mimetypes.add_type("application/octet-stream", ".bundle")
mimetypes.add_type("image/webp", ".webp")
mimetypes.add_type("video/mp4", ".mp4")

MAX_RECORDING_UPLOAD_BYTES = 512 * 1024 * 1024  # 512 MB


def find_ffmpeg() -> str | None:
    for cand in (shutil.which("ffmpeg"), "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg"):
        if cand and os.path.isfile(cand) and os.access(cand, os.X_OK):
            return cand
    return None


def detect_videotoolbox(ffmpeg_path: str | None) -> bool:
    if not ffmpeg_path:
        return False
    try:
        proc = subprocess.run(
            [ffmpeg_path, "-hide_banner", "-encoders"],
            capture_output=True,
            text=True,
            timeout=5,
        )
        return proc.returncode == 0 and "h264_videotoolbox" in proc.stdout
    except Exception:
        return False


class AppState:
    def __init__(
        self,
        *,
        master_dir: Path,
        asset_dir: Path,
        webgl_dir: Path,
        cache_dir: Path,
        thumb_cache_dir: Path,
        provider_path: Path | None = None,
    ) -> None:
        self.webgl_dir = webgl_dir
        self.asset_dir = asset_dir
        self.static_dir = HERE / "static"
        source, provider_master_dir = load_asset_source(asset_dir=asset_dir, provider_path=provider_path)
        if not master_dir.is_dir() and provider_master_dir is not None and provider_master_dir.is_dir():
            master_dir = provider_master_dir
        self.master_dir = master_dir
        self.assets = OfficialAssetManager(
            cache_dir,
            thumb_cache_dir=thumb_cache_dir,
            source=source,
            asset_dir=asset_dir,
        )
        self.catalog = CostumeCatalog(self.master_dir, self.assets)
        self.hair_swap = HairSwapProcessor(self.assets, self.catalog, cache_dir.parent / "hair_swap")
        self.ffmpeg_path = find_ffmpeg()
        self.has_videotoolbox = detect_videotoolbox(self.ffmpeg_path)


class GachaCostumeHandler(BaseHTTPRequestHandler):
    state: AppState

    def log_message(self, fmt: str, *args: object) -> None:
        msg = fmt % args
        if ('"GET /api/thumb?' in msg or '"GET /api/card-thumb?' in msg) and ' 200 ' in msg:
            return
        print(f"[http] {self.address_string()} - {msg}", flush=True)

    def _send_cors_headers(self) -> None:
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type")

    def _send_json(self, status: int, payload: object) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self._send_cors_headers()
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _send_file(self, path: Path, *, content_type: str | None = None, cache_control: str = "no-cache") -> None:
        if not path.is_file():
            self._send_json(HTTPStatus.NOT_FOUND, {"error": f"file not found: {path.name}"})
            return
        data = path.read_bytes()
        ctype = content_type or mimetypes.guess_type(str(path))[0] or "application/octet-stream"
        self.send_response(HTTPStatus.OK)
        self._send_cors_headers()
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", cache_control)
        self.end_headers()
        self.wfile.write(data)

    def _read_json_body(self) -> dict[str, object]:
        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0:
            return {}
        raw = self.rfile.read(length)
        data = json.loads(raw.decode("utf-8"))
        if not isinstance(data, dict):
            raise ValueError("JSON body must be an object")
        return data

    def do_OPTIONS(self) -> None:
        self.send_response(HTTPStatus.NO_CONTENT)
        self._send_cors_headers()
        self.end_headers()

    def do_GET(self) -> None:
        try:
            parsed = urlparse(self.path)
            path = parsed.path
            query = parse_qs(parsed.query)

            if path == "/health":
                self._send_json(
                    HTTPStatus.OK,
                    {
                        "ok": True,
                        "webglReady": (self.state.webgl_dir / "index.html").is_file(),
                        "webglDir": str(self.state.webgl_dir),
                        "versions": self.state.assets.asset_version_info(),
                    },
                )
                return

            if path == "/" or path == "/index.html":
                self._send_file(self.state.static_dir / "index.html", content_type="text/html; charset=utf-8")
                return

            if path.startswith("/static/"):
                rel = path[len("/static/"):].lstrip("/")
                target = (self.state.static_dir / rel).resolve()
                if self.state.static_dir.resolve() not in target.parents:
                    self._send_json(HTTPStatus.FORBIDDEN, {"error": "invalid path"})
                    return
                self._send_file(target)
                return

            if path == "/webgl" or path.startswith("/webgl/"):
                rel = path[len("/webgl/"):].lstrip("/") if path.startswith("/webgl/") else "index.html"
                if not rel:
                    rel = "index.html"
                target = (self.state.webgl_dir / rel).resolve()
                root = self.state.webgl_dir.resolve()
                if target != root and root not in target.parents:
                    self._send_json(HTTPStatus.FORBIDDEN, {"error": "invalid webgl path"})
                    return
                if not target.is_file():
                    self._send_json(
                        HTTPStatus.NOT_FOUND,
                        {"error": f"WebGL 构建产物缺失：{rel}（请先下载或放入 {self.state.webgl_dir}）"},
                    )
                    return
                self._send_file(target, cache_control="no-cache")
                return

            if path == "/api/status":
                self._send_json(
                    HTTPStatus.OK,
                    {
                        "webglReady": (self.state.webgl_dir / "index.html").is_file(),
                        "ffmpegReady": bool(self.state.ffmpeg_path),
                        "versions": self.state.assets.asset_version_info(),
                        "characterCount": len(self.state.catalog.characters),
                        "costumeCount": len(self.state.catalog.costumes),
                        "cardCount": len(self.state.catalog.cards),
                    },
                )
                return

            if path == "/api/characters":
                self._send_json(HTTPStatus.OK, {"characters": self.state.catalog.list_characters()})
                return

            if path == "/api/costumes":
                cid = int((query.get("characterId") or ["21"])[0])
                unit = str((query.get("unit") or ["piapro"])[0])
                self._send_json(HTTPStatus.OK, self.state.catalog.list_costumes(cid, unit))
                return

            if path == "/api/cards":
                q = str((query.get("q") or [""])[0])
                cid = int((query.get("characterId") or ["0"])[0])
                rarity = str((query.get("rarity") or [""])[0])
                limit = min(2000, max(1, int((query.get("limit") or ["2000"])[0])))
                self._send_json(
                    HTTPStatus.OK,
                    {
                        "cards": self.state.catalog.search_cards(
                            q,
                            character_id=cid,
                            rarity=rarity,
                            limit=limit,
                        )
                    },
                )
                return

            if path == "/api/card-thumb":
                name = str((query.get("name") or [""])[0]).strip()
                trained = str((query.get("trained") or ["0"])[0]) in ("1", "true", "yes")
                if not name:
                    self._send_json(HTTPStatus.BAD_REQUEST, {"error": "missing ?name="})
                    return
                thumb_path = self.state.assets.get_card_thumbnail(name, trained=trained)
                ctype = mimetypes.guess_type(str(thumb_path))[0] or "image/webp"
                self._send_file(
                    thumb_path,
                    content_type=ctype,
                    cache_control="public, max-age=31536000, immutable",
                )
                return

            if path == "/api/thumb":
                name = str((query.get("name") or [""])[0]).strip()
                if not name:
                    self._send_json(HTTPStatus.BAD_REQUEST, {"error": "missing ?name="})
                    return
                thumb_path = self.state.assets.get_costume_thumbnail(name)
                ctype = mimetypes.guess_type(str(thumb_path))[0] or "image/webp"
                self._send_file(
                    thumb_path,
                    content_type=ctype,
                    cache_control="public, max-age=31536000, immutable",
                )
                return

            if path.startswith("/api/hair-swap/bundle/") and path.endswith(".bundle"):
                aid = path[len("/api/hair-swap/bundle/") : -len(".bundle")]
                p = self.state.hair_swap.get_artifact_path("bundle", aid)
                if p is None:
                    self._send_json(HTTPStatus.NOT_FOUND, {"error": f"hair-swap bundle not found: {aid}"})
                    return
                self._send_file(p, content_type="application/octet-stream", cache_control="public, max-age=31536000, immutable")
                return

            if path.startswith("/api/hair-swap/delta/") and path.endswith(".bin"):
                aid = path[len("/api/hair-swap/delta/") : -len(".bin")]
                p = self.state.hair_swap.get_artifact_path("delta", aid)
                if p is None:
                    self._send_json(HTTPStatus.NOT_FOUND, {"error": f"hair-swap delta not found: {aid}"})
                    return
                self._send_file(p, content_type="application/octet-stream", cache_control="public, max-age=31536000, immutable")
                return

            if path.startswith("/api/hair-swap/tex/") and path.endswith(".png"):
                aid = path[len("/api/hair-swap/tex/") : -len(".png")]
                p = self.state.hair_swap.get_artifact_path("tex", aid)
                if p is None:
                    self._send_json(HTTPStatus.NOT_FOUND, {"error": f"hair-swap tex not found: {aid}"})
                    return
                self._send_file(p, content_type="image/png", cache_control="public, max-age=31536000, immutable")
                return

            if path == "/api/bundle":
                name = str((query.get("name") or [""])[0]).strip()
                stamp = str((query.get("stamp") or ["0"])[0]) in ("1", "true", "yes")
                if not name:
                    self._send_json(HTTPStatus.BAD_REQUEST, {"error": "missing ?name="})
                    return
                bundle_path, _stats = self.state.assets.get_webgl_bundle(name, stamp_unity_version=stamp)
                self._send_file(
                    bundle_path,
                    content_type="application/octet-stream",
                    cache_control="public, max-age=31536000, immutable",
                )
                return

            self._send_json(HTTPStatus.NOT_FOUND, {"error": f"unknown route: {path}"})
        except FileNotFoundError as exc:
            self._send_json(HTTPStatus.NOT_FOUND, {"error": str(exc)})
        except ValueError as exc:
            self._send_json(HTTPStatus.BAD_REQUEST, {"error": str(exc)})
        except Exception as exc:
            traceback.print_exc()
            self._send_json(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": str(exc)})

    def do_POST(self) -> None:
        try:
            parsed = urlparse(self.path)
            if parsed.path == "/api/resolve":
                body = self._read_json_body()
                cid = int(body.get("characterId") or 21)
                unit = str(body.get("unit") or "piapro")
                body_id = int(body.get("bodyCostume3dId") or 0)
                hair_id = int(body.get("hairCostume3dId") or 0)
                head_id = int(body.get("headCostume3dId") or 0)
                prepare = bool(body.get("prepare", True))
                stamp = bool(body.get("stampUnityVersion", False))

                hair_swap_cfg = body.get("hairSwap")
                swap_active = isinstance(hair_swap_cfg, dict) and bool(hair_swap_cfg.get("enabled"))
                donor_head_id = int(hair_swap_cfg.get("donorHeadCostume3dId") or 0) if swap_active else 0
                effective_target_head_id = 0 if (swap_active and donor_head_id > 0) else head_id

                resolved = self.state.catalog.resolve_outfit(cid, unit, body_id, hair_id, effective_target_head_id)
                forehead_overrides_face = swap_active and str(hair_swap_cfg.get("foreheadMode") or "rebake") != "raw"

                bundle_urls: dict[str, str] = {}
                bundle_stats: dict[str, object] = {}
                for part_key, bname in resolved["bundles"].items():
                    if not bname:
                        bundle_urls[part_key] = ""
                        continue
                    q = f"name={quote(bname, safe='')}&v={CONVERTER_VERSION}" + ("&stamp=1" if stamp else "")
                    bundle_urls[part_key] = f"/api/bundle?{q}"
                    if prepare and not (part_key == "face" and forehead_overrides_face):
                        _p, st = self.state.assets.get_webgl_bundle(bname, stamp_unity_version=stamp)
                        bundle_stats[part_key] = st

                if swap_active:
                    donor_cid = int(hair_swap_cfg.get("donorCharacterId") or 21)
                    donor_unit = str(hair_swap_cfg.get("donorUnit") or "")
                    donor_hair_id = int(hair_swap_cfg.get("donorHairCostume3dId") or 0)
                    swap_res = self.state.hair_swap.prepare_hair_swap(
                        target_resolved=resolved,
                        donor_cid=donor_cid,
                        donor_unit=donor_unit,
                        donor_hair_id=donor_hair_id,
                        donor_head_id=donor_head_id,
                        dye_enabled=bool(hair_swap_cfg.get("dyeEnabled", True)),
                        strip_donor_acc=bool(hair_swap_cfg.get("stripDonorAcc", True)),
                        forehead_mode=str(hair_swap_cfg.get("foreheadMode") or "rebake"),
                        margin_mm=float(hair_swap_cfg.get("marginMm", 1.8)),
                        eye_align_weight=float(hair_swap_cfg.get("eyeAlignWeight", 0.75)),
                        spatial_weight=float(hair_swap_cfg.get("spatialWeight", 1.0)),
                        hue_shift_deg=float(hair_swap_cfg.get("hueShiftDeg", 0.0)),
                        sat_scale=float(hair_swap_cfg.get("satScale", 1.0)),
                        light_shift=float(hair_swap_cfg.get("lightShift", 0.0)),
                        stamp_unity_version=stamp,
                    )
                    swap_urls = swap_res["bundleUrls"]
                    bundle_urls["donorHair"] = swap_urls["donorHair"]
                    bundle_urls["hairFitDelta"] = swap_urls["hairFitDelta"]
                    bundle_urls["donorHairPosXMain"] = swap_urls["donorHairPosXMain"]
                    bundle_urls["donorHairPosXShadow"] = swap_urls["donorHairPosXShadow"]
                    if swap_urls.get("faceOverride"):
                        bundle_urls["face"] = swap_urls["faceOverride"]
                    resolved["hairSwap"] = {
                        "enabled": True,
                        "cached": swap_res["cached"],
                        "elapsedMs": swap_res["elapsedMs"],
                        "donor": swap_res["donor"],
                        "foreheadMode": swap_res["foreheadMode"],
                        "dyeEnabled": swap_res["dyeEnabled"],
                        "stripDonorAcc": swap_res["stripDonorAcc"],
                        "metrics": swap_res["metrics"],
                        "swatches": swap_res["swatches"],
                    }
                    bundle_stats["donorHair"] = swap_res["stats"]["donor"]
                    if swap_res["stats"]["face"]:
                        bundle_stats["face"] = swap_res["stats"]["face"]

                resolved["bundleUrls"] = bundle_urls
                resolved["prepareStats"] = bundle_stats
                self._send_json(HTTPStatus.OK, resolved)
                return

            if parsed.path == "/api/export-mp4":
                if not self.state.ffmpeg_path:
                    self._send_json(HTTPStatus.SERVICE_UNAVAILABLE, {"error": "本机未找到 ffmpeg，请切换到极速直出模式"})
                    return
                query = parse_qs(parsed.query)
                quality = str((query.get("quality") or ["balanced"])[0])
                crf_map = {"high": "18", "balanced": "21", "small": "25"}
                crf = crf_map.get(quality, "21")
                fps_raw = int((query.get("fps") or ["60"])[0])
                fps = 30 if fps_raw <= 30 else 60
                ext = str((query.get("ext") or ["webm"])[0]).lower()
                if ext not in ("webm", "mp4", "mkv"):
                    ext = "webm"

                length = int(self.headers.get("Content-Length") or 0)
                if length <= 0:
                    self._send_json(HTTPStatus.BAD_REQUEST, {"error": "empty recording body"})
                    return
                if length > MAX_RECORDING_UPLOAD_BYTES:
                    self._send_json(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, {"error": "recording exceeds 512MB limit"})
                    return

                t0 = time.time()
                with tempfile.TemporaryDirectory(prefix="sekai_rec_") as tmp_dir:
                    in_path = Path(tmp_dir) / f"input.{ext}"
                    out_path = Path(tmp_dir) / "output.mp4"
                    remaining = length
                    with in_path.open("wb") as fp:
                        while remaining > 0:
                            chunk = self.rfile.read(min(1024 * 1024, remaining))
                            if not chunk:
                                break
                            fp.write(chunk)
                            remaining -= len(chunk)

                    vt_q_map = {"high": "65", "balanced": "55", "small": "45"}
                    vt_q = vt_q_map.get(quality, "55")
                    base_cmd = [
                        self.state.ffmpeg_path,
                        "-y",
                        "-hide_banner",
                        "-loglevel",
                        "error",
                        "-i",
                        str(in_path),
                        "-vf",
                        "scale='min(1920,trunc(iw/2)*2)':-2",
                        "-fps_mode",
                        "cfr",
                        "-r",
                        str(fps),
                    ]
                    audio_tail = [
                        "-pix_fmt",
                        "yuv420p",
                        "-c:a",
                        "aac",
                        "-b:a",
                        "192k",
                        "-ar",
                        "48000",
                        "-movflags",
                        "+faststart",
                        str(out_path),
                    ]

                    used_encoder = "x264"
                    proc = None
                    if self.state.has_videotoolbox:
                        vt_cmd = base_cmd + ["-c:v", "h264_videotoolbox", "-q:v", vt_q] + audio_tail
                        proc = subprocess.run(vt_cmd, capture_output=True, text=True, timeout=300)
                        if proc.returncode == 0 and out_path.is_file():
                            used_encoder = "videotoolbox"
                        else:
                            print(
                                f"[record] h264_videotoolbox 失败，自动回退 libx264: {(proc.stderr or '').strip()}",
                                flush=True,
                            )
                            proc = None

                    if proc is None:
                        x264_cmd = base_cmd + ["-c:v", "libx264", "-preset", "veryfast", "-crf", crf] + audio_tail
                        proc = subprocess.run(x264_cmd, capture_output=True, text=True, timeout=300)
                        if proc.returncode != 0 or not out_path.is_file():
                            err_msg = (proc.stderr or "").strip().splitlines()[-1:] or ["ffmpeg failed"]
                            self._send_json(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": f"MP4 转码失败: {err_msg[0]}"})
                            return

                    out_bytes = out_path.read_bytes()
                    elapsed_ms = int((time.time() - t0) * 1000)
                    print(
                        f"[record] MP4 导出完成: in={length/1024/1024:.2f}MB -> out={len(out_bytes)/1024/1024:.2f}MB "
                        f"(enc={used_encoder}, quality={quality}, fps={fps}, {elapsed_ms}ms)",
                        flush=True,
                    )
                    self.send_response(HTTPStatus.OK)
                    self._send_cors_headers()
                    self.send_header("Content-Type", "video/mp4")
                    self.send_header("Content-Length", str(len(out_bytes)))
                    self.send_header("Cache-Control", "no-store")
                    self.send_header("X-Transcode-Ms", str(elapsed_ms))
                    self.end_headers()
                    self.wfile.write(out_bytes)
                    return

            self._send_json(HTTPStatus.NOT_FOUND, {"error": f"unknown POST route: {parsed.path}"})
        except FileNotFoundError as exc:
            self._send_json(HTTPStatus.NOT_FOUND, {"error": str(exc)})
        except ValueError as exc:
            self._send_json(HTTPStatus.BAD_REQUEST, {"error": str(exc)})
        except Exception as exc:
            traceback.print_exc()
            self._send_json(HTTPStatus.INTERNAL_SERVER_ERROR, {"error": str(exc)})


def main() -> int:
    default_local_provider = HERE / "local_asset_provider.py"
    env_provider = os.environ.get("SEKAI_ASSET_PROVIDER", "").strip()
    parser = argparse.ArgumentParser(description="SekaiGachaCostume 本机网页服务")
    parser.add_argument("--host", default=os.environ.get("HOST", "127.0.0.1"))
    parser.add_argument("--port", type=int, default=int(os.environ.get("PORT", "8790")))
    parser.add_argument(
        "--master-dir",
        type=Path,
        default=Path(os.environ.get("SEKAI_MASTER_DIR", str(PROJECT_ROOT / "data" / "master"))),
        help="MasterData JSON 目录（包含 gameCharacters.json / costume3ds.json 等）",
    )
    parser.add_argument(
        "--asset-dir",
        type=Path,
        default=Path(os.environ.get("SEKAI_ASSET_DIR", str(PROJECT_ROOT / "data" / "assets"))),
        help="本地标准 UnityFS 资源目录（如 live_pv/model/characterv2/... 与 thumbnail/costume）",
    )
    parser.add_argument(
        "--provider",
        type=Path,
        default=Path(env_provider) if env_provider else (default_local_provider if default_local_provider.is_file() else None),
        help="可选自定义资源提供器 Python 模块路径（参考 web_host/asset_provider.example.py）",
    )
    parser.add_argument(
        "--webgl-dir",
        type=Path,
        default=Path(os.environ.get("SEKAI_WEBGL_DIR", str(PROJECT_ROOT / "build" / "webgl"))),
        help="Unity WebGL 构建产物目录（包含 index.html 与 Build/）",
    )
    parser.add_argument(
        "--cache-dir",
        type=Path,
        default=Path(os.environ.get("SEKAI_CACHE_DIR", str(PROJECT_ROOT / ".local_cache" / "webgl_bundles"))),
    )
    parser.add_argument(
        "--thumb-cache-dir",
        type=Path,
        default=Path(os.environ.get("SEKAI_THUMB_CACHE_DIR", str(PROJECT_ROOT / ".local_cache" / "thumbnails"))),
    )
    parser.add_argument(
        "--no-local-provider",
        action="store_true",
        help="忽略自动发现的 web_host/local_asset_provider.py，强制使用纯本地目录模式",
    )
    args = parser.parse_args()

    provider_path = None if args.no_local_provider else (args.provider.resolve() if args.provider else None)
    state = AppState(
        master_dir=args.master_dir.resolve(),
        asset_dir=args.asset_dir.resolve(),
        webgl_dir=args.webgl_dir.resolve(),
        cache_dir=args.cache_dir.resolve(),
        thumb_cache_dir=args.thumb_cache_dir.resolve(),
        provider_path=provider_path,
    )

    class BoundHandler(GachaCostumeHandler):
        pass

    BoundHandler.state = state
    httpd = ThreadingHTTPServer((args.host, args.port), BoundHandler)

    pid_file = PROJECT_ROOT / ".local_cache" / "server.pid"
    try:
        pid_file.parent.mkdir(parents=True, exist_ok=True)
        pid_file.write_text(f"{os.getpid()}\n", encoding="utf-8")
    except Exception:
        pass

    def _handle_sigterm(_signum: int, _frame: object) -> None:
        raise KeyboardInterrupt()

    signal.signal(signal.SIGTERM, _handle_sigterm)

    vinfo = state.assets.asset_version_info()
    print(f"SekaiGachaCostume 本机服务已启动：http://{args.host}:{args.port}/ (PID={os.getpid()})", flush=True)
    print(f"  资源模式   : {vinfo.get('sourceMode', 'local_dir')}", flush=True)
    print(f"  MasterData : {state.master_dir} ({len(state.catalog.characters)} 角色 / {len(state.catalog.costumes)} 服装)", flush=True)
    print(f"  本地资源池 : {state.asset_dir}", flush=True)
    print(f"  WebGL 目录 : {state.webgl_dir} (ready={(state.webgl_dir / 'index.html').is_file()})", flush=True)
    print(f"  转包缓存   : {args.cache_dir.resolve()}", flush=True)
    print(f"  缩略图缓存 : {args.thumb_cache_dir.resolve()}（按需解码，闲置 {int(state.assets._thumb_idle_ttl)}s 自动释放索引内存）", flush=True)
    print(f"  FFmpeg     : {state.ffmpeg_path or '未检测到（录制将使用浏览器直出）'} (VideoToolbox={state.has_videotoolbox})", flush=True)
    if len(state.catalog.characters) == 0:
        print(
            "  [提示] MasterData 为空，请将 gameCharacters.json / costume3ds.json 等放入 --master-dir 目录。",
            flush=True,
        )
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        httpd.server_close()
        try:
            if pid_file.is_file() and pid_file.read_text(encoding="utf-8").strip() == str(os.getpid()):
                pid_file.unlink()
        except Exception:
            pass
        print("\n服务已停止。", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
