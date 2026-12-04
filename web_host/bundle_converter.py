#!/usr/bin/env python3
"""将本地 3D 服装 AssetBundle（UnityFS）实时转换为 Unity WebGL 可读格式，并支持官方缩略图包按需解图。"""
from __future__ import annotations

import gc
import hashlib
import importlib.util
import os
import re
import sys
import threading
import time
import warnings
from pathlib import Path
from typing import Protocol

import UnityPy
from UnityPy.enums import BuildTarget, TextureFormat

warnings.filterwarnings("ignore")
UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.21f1"

WEBGL_TARGET_PLATFORM = int(BuildTarget.WebGL)
TARGET_UNITY_VERSION = "2022.3.62f2"
CONVERTER_VERSION = "v4"

# Unity TextureFormat: 48..59 / 66..71 为 ASTC，桌面 WebGL2 经常不支持硬件采样，需转 RGBA32。
ASTC_TEXTURE_FORMATS = set(range(48, 60)) | set(range(66, 72))

# 角色 bundle 内只有 ThirdParty.SpringBone（UTJ.*）在 SekaiGacha 中合并进了 Assembly-CSharp；
# Unity.RenderPipelines.Universal.Runtime（SekaiCharacterEye / SekaiCharacterHair / ExtraBone）
# 在 SekaiGacha 中仍通过 Rendering.asmref 编在 Unity.RenderPipelines.Universal.Runtime 内，必须保持原程序集名。
REWRITE_ASSEMBLIES = {
    "ThirdParty.SpringBone",
    "ThirdParty.SpringBone.dll",
}
REWRITE_NAMESPACES = ("UTJ",)


class AssetSource(Protocol):
    """可插拔资源提供器协议：默认读取本地 UnityFS 目录，也支持通过 --provider 扩展自定义来源。"""

    def version_info(self) -> dict[str, str]: ...

    def exists_bundle(self, bundle_name: str) -> bool: ...

    def load_unityfs_bytes(self, bundle_name: str) -> tuple[bytes, str]: ...

    def has_local_thumbnail_bundle(self) -> bool: ...


class LocalDirectoryAssetSource:
    """默认本地目录资源提供器：直接读取用户本地准备好的标准 UnityFS AssetBundle 文件。"""

    def __init__(self, asset_dir: Path, *, asset_version: str = "local") -> None:
        self.asset_dir = asset_dir
        self.asset_version = asset_version
        self._extra_thumb_dir = asset_dir / "thumbnails"

    def version_info(self) -> dict[str, str]:
        return {
            "appVersion": "local",
            "dataVersion": "local",
            "assetVersion": self.asset_version,
            "assetHash": "local",
            "sourceMode": "local_dir",
        }

    def _resolve_file(self, bundle_name: str) -> Path | None:
        clean = bundle_name.strip().lstrip("/")
        if not clean or ".." in Path(clean).parts:
            return None
        for cand in (
            self.asset_dir / clean,
            self.asset_dir / f"{clean}.bundle",
            self.asset_dir / f"{clean}.unity3d",
        ):
            if cand.is_file():
                return cand
        return None

    def exists_bundle(self, bundle_name: str) -> bool:
        return self._resolve_file(bundle_name) is not None

    def load_unityfs_bytes(self, bundle_name: str) -> tuple[bytes, str]:
        path = self._resolve_file(bundle_name)
        if path is None:
            raise FileNotFoundError(
                f"本地资源目录缺少 bundle: {bundle_name}（请将标准 UnityFS 文件放到 {self.asset_dir / bundle_name}）"
            )
        data = path.read_bytes()
        if not data.startswith(b"UnityFS"):
            raise ValueError(f"文件不是标准 UnityFS 格式: {path}")
        return data, str(path)

    def has_local_thumbnail_bundle(self, bundle_name: str = "thumbnail/costume") -> bool:
        return self._resolve_file(bundle_name) is not None

    def find_loose_thumbnail(self, stem: str, *, subdir: str = "thumbnails") -> Path | None:
        base = self.asset_dir / subdir
        if not base.is_dir():
            return None
        for ext in (".webp", ".png", ".jpg"):
            cand = base / f"{stem}{ext}"
            if cand.is_file():
                return cand
        return None


def load_asset_source(
    *,
    asset_dir: Path,
    provider_path: Path | None = None,
) -> tuple[AssetSource, Path | None]:
    """加载资源提供器：若传入 --provider 或存在本地扩展模块则加载之，否则使用本地目录模式。"""
    if provider_path is not None and provider_path.is_file():
        spec = importlib.util.spec_from_file_location("sekai_custom_asset_provider", str(provider_path))
        if spec is None or spec.loader is None:
            raise RuntimeError(f"无法加载自定义资源提供器: {provider_path}")
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
        factory = getattr(mod, "create_asset_source", None)
        if not callable(factory):
            raise RuntimeError(f"自定义资源提供器缺少 create_asset_source(): {provider_path}")
        source = factory(asset_dir=asset_dir)
        default_master = None
        master_fn = getattr(mod, "default_master_dir", None)
        if callable(master_fn):
            cand = master_fn()
            if cand is not None:
                default_master = Path(cand)
        print(f"[asset] 已加载自定义资源提供器: {provider_path.name}", flush=True)
        return source, default_master

    return LocalDirectoryAssetSource(asset_dir), None


class OfficialAssetManager:
    """管理 3D 服装 WebGL 转包缓存与服装缩略图按需解码缓存。"""

    def __init__(
        self,
        cache_dir: Path,
        *,
        thumb_cache_dir: Path | None = None,
        source: AssetSource | None = None,
        asset_dir: Path | None = None,
    ) -> None:
        self.cache_dir = cache_dir
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.thumb_cache_dir = thumb_cache_dir or (cache_dir.parent / "thumbnails")
        self.thumb_cache_dir.mkdir(parents=True, exist_ok=True)
        self.source: AssetSource = source or LocalDirectoryAssetSource(asset_dir or (cache_dir.parent / "assets"))
        self._bundle_locks_guard = threading.Lock()
        self._bundle_locks: dict[str, threading.Lock] = {}
        self._thumb_load_lock = threading.Lock()
        self._thumb_decode_locks: dict[str, threading.Lock] = {}
        self._thumb_caches: dict[str, tuple[tuple[str, str], object, dict[str, object]]] = {}
        self._thumb_last_used: dict[str, float] = {}
        self._thumb_idle_ttl = max(10.0, float(os.environ.get("SEKAI_THUMB_IDLE_TTL", "60")))
        self._reaper_started = False

    def _lock_for(self, key: str) -> threading.Lock:
        with self._bundle_locks_guard:
            lock = self._bundle_locks.get(key)
            if lock is None:
                lock = threading.Lock()
                self._bundle_locks[key] = lock
            return lock

    def asset_version_info(self) -> dict[str, str]:
        return self.source.version_info()

    def _asset_version_key(self) -> tuple[str, str]:
        info = self.asset_version_info()
        return str(info.get("assetVersion") or "local"), str(info.get("assetHash") or "local")

    def exists_bundle(self, bundle_name: str) -> bool:
        if not bundle_name:
            return False
        return self.source.exists_bundle(bundle_name)

    def convert_unityfs_for_webgl(
        self,
        unityfs_bytes: bytes,
        *,
        rewrite_assemblies: bool = True,
        stamp_unity_version: bool = False,
        texture_overrides: dict[str, object] | None = None,
        make_meshes_readable: bool = False,
    ) -> tuple[bytes, dict[str, object]]:
        env = UnityPy.load(unityfs_bytes)
        converted_textures = 0
        overridden_textures = 0
        inlined_meshes = 0
        readable_meshes = 0
        rewritten_scripts = 0
        shader_count = 0

        # 收集包内 .resS 原始数据，用于把新版 Mesh 的外部 m_StreamData 顶点缓冲内联进 m_VertexData，
        # 避免 WebGL AssetBundle.LoadFromMemory 下外部流式顶点读取异常导致画面异常或黑屏。
        ress_map: dict[str, bytes] = {}
        for f in env.files.values():
            if hasattr(f, "files"):
                for fname, fobj in f.files.items():
                    if fname.endswith(".resS") and hasattr(fobj, "bytes"):
                        ress_map[fname] = bytes(fobj.bytes)

        for obj in env.objects:
            tname = obj.type.name
            if tname == "Texture2D":
                data = obj.read()
                override_img = texture_overrides.get(data.m_Name) if texture_overrides else None
                if override_img is not None:
                    data.set_image(override_img, target_format=TextureFormat.RGBA32)
                    data.save()
                    overridden_textures += 1
                    converted_textures += 1
                else:
                    fmt = int(data.m_TextureFormat)
                    if fmt in ASTC_TEXTURE_FORMATS:
                        img = data.image
                        data.set_image(img, target_format=TextureFormat.RGBA32)
                        data.save()
                        converted_textures += 1
            elif tname == "Mesh" and (ress_map or make_meshes_readable):
                tree = obj.read_typetree()
                dirty = False
                if ress_map:
                    sd = tree.get("m_StreamData")
                    vd = tree.get("m_VertexData")
                    if (
                        isinstance(sd, dict)
                        and isinstance(vd, dict)
                        and int(sd.get("size") or 0) > 0
                        and len(vd.get("m_DataSize") or b"") == 0
                    ):
                        sd_path = str(sd.get("path") or "")
                        ress_name = sd_path.rsplit("/", 1)[-1]
                        ress_bytes = ress_map.get(ress_name)
                        if ress_bytes is not None:
                            off = int(sd.get("offset") or 0)
                            sz = int(sd.get("size") or 0)
                            if 0 <= off and off + sz <= len(ress_bytes):
                                vd["m_DataSize"] = ress_bytes[off : off + sz]
                                sd["offset"] = 0
                                sd["size"] = 0
                                sd["path"] = ""
                                inlined_meshes += 1
                                dirty = True
                if make_meshes_readable and not tree.get("m_IsReadable", False):
                    tree["m_IsReadable"] = True
                    readable_meshes += 1
                    dirty = True
                if dirty:
                    obj.save_typetree(tree)
            elif tname == "MonoScript" and rewrite_assemblies:
                data = obj.read()
                asm = getattr(data, "m_AssemblyName", "") or ""
                ns = getattr(data, "m_Namespace", "") or ""
                if asm in REWRITE_ASSEMBLIES and any(ns == p or ns.startswith(p + ".") for p in REWRITE_NAMESPACES):
                    data.m_AssemblyName = "Assembly-CSharp"
                    data.save()
                    rewritten_scripts += 1
            elif tname == "Shader":
                shader_count += 1

        out_bytes = None
        for f in env.files.values():
            if hasattr(f, "files"):
                if stamp_unity_version and hasattr(f, "version_engine"):
                    f.version_engine = TARGET_UNITY_VERSION
                for sf in f.files.values():
                    if hasattr(sf, "_m_target_platform"):
                        sf._m_target_platform = WEBGL_TARGET_PLATFORM
                    if hasattr(sf, "target_platform"):
                        sf.target_platform = BuildTarget.WebGL
                        if stamp_unity_version:
                            sf.unity_version = TARGET_UNITY_VERSION
                        if hasattr(sf, "mark_changed"):
                            sf.mark_changed()
                        elif hasattr(sf, "is_changed"):
                            sf.is_changed = True
                out_bytes = f.save(packer="lz4")
                break

        if not out_bytes or not out_bytes.startswith(b"UnityFS"):
            raise RuntimeError("repacked bundle is not valid UnityFS")

        stats = {
            "convertedTextures": converted_textures,
            "overriddenTextures": overridden_textures,
            "inlinedMeshes": inlined_meshes,
            "readableMeshes": readable_meshes,
            "rewrittenScripts": rewritten_scripts,
            "shaders": shader_count,
            "outputBytes": len(out_bytes),
        }
        del env, ress_map
        gc.collect()
        return out_bytes, stats

    def get_webgl_bundle(
        self,
        bundle_name: str,
        *,
        stamp_unity_version: bool = False,
    ) -> tuple[Path, dict[str, object]]:
        clean = bundle_name.strip().lstrip("/")
        if not (
            clean.startswith("live_pv/model/characterv2/")
            or clean.startswith("live_pv/model/character/")
            or clean.startswith("character/motion/costume_setting/")
        ):
            raise ValueError(f"unsupported bundle prefix: {clean}")

        ver, _ahash = self._asset_version_key()
        cache_key = f"{CONVERTER_VERSION}|{ver}|stamp={int(stamp_unity_version)}|{clean}"
        digest = hashlib.sha1(cache_key.encode("utf-8")).hexdigest()
        out_path = self.cache_dir / f"{digest}.bundle"

        if out_path.exists():
            return out_path, {"cached": True, "bundleName": clean, "outputBytes": out_path.stat().st_size}

        with self._lock_for(digest):
            if out_path.exists():
                return out_path, {"cached": True, "bundleName": clean, "outputBytes": out_path.stat().st_size}

            unityfs_bytes, source_ref = self.source.load_unityfs_bytes(clean)
            if not unityfs_bytes.startswith(b"UnityFS"):
                raise ValueError(f"bundle is not valid UnityFS: {source_ref}")

            webgl_bytes, stats = self.convert_unityfs_for_webgl(
                unityfs_bytes,
                rewrite_assemblies=True,
                stamp_unity_version=stamp_unity_version,
            )
            tmp_path = out_path.with_name(f"{out_path.name}.{os.getpid()}.{threading.get_ident()}.tmp")
            tmp_path.write_bytes(webgl_bytes)
            tmp_path.replace(out_path)
            stats["cached"] = False
            stats["bundleName"] = clean
            stats["sourceRef"] = source_ref
            print(
                f"[webgl-pack] {clean} -> {out_path.name} "
                f"(tex={stats['convertedTextures']}, mesh={stats['inlinedMeshes']}, "
                f"scripts={stats['rewrittenScripts']}, bytes={stats['outputBytes']})",
                flush=True,
            )
            return out_path, stats

    def has_local_thumbnail_bundle(self, bundle_name: str = "thumbnail/costume") -> bool:
        fn = getattr(self.source, "has_local_thumbnail_bundle", None)
        if not callable(fn):
            return False
        try:
            return bool(fn(bundle_name))
        except TypeError:
            return bool(fn()) if bundle_name == "thumbnail/costume" else False

    def _start_thumb_reaper_locked(self) -> None:
        if self._reaper_started:
            return
        self._reaper_started = True

        def _loop() -> None:
            while True:
                time.sleep(min(15.0, max(2.0, self._thumb_idle_ttl / 3.0)))
                self._evict_idle_thumbnail_bundles()

        threading.Thread(target=_loop, name="thumb-idle-reaper", daemon=True).start()

    def _evict_idle_thumbnail_bundles(self) -> int:
        now = time.monotonic()
        evicted: list[str] = []
        with self._thumb_load_lock:
            for bname in list(self._thumb_caches.keys()):
                last = self._thumb_last_used.get(bname, 0.0)
                if now - last < self._thumb_idle_ttl:
                    continue
                dlock = self._thumb_decode_locks.get(bname)
                if dlock is not None and not dlock.acquire(blocking=False):
                    continue
                try:
                    if now - self._thumb_last_used.get(bname, 0.0) >= self._thumb_idle_ttl:
                        self._thumb_caches.pop(bname, None)
                        self._thumb_last_used.pop(bname, None)
                        evicted.append(bname)
                finally:
                    if dlock is not None:
                        dlock.release()
        if evicted:
            gc.collect()
            print(
                f"[thumb] 缩略图包闲置超过 {int(self._thumb_idle_ttl)}s，已自动释放内存: {', '.join(evicted)}",
                flush=True,
            )
        return len(evicted)

    def _ensure_bundle_thumb_index(self, bundle_name: str) -> tuple[str, dict[str, object]]:
        ver, ahash = self._asset_version_key()
        key = (ver, ahash)
        cached = self._thumb_caches.get(bundle_name)
        if cached is not None and cached[0] == key and cached[2]:
            self._thumb_last_used[bundle_name] = time.monotonic()
            return ver, cached[2]
        with self._thumb_load_lock:
            cached = self._thumb_caches.get(bundle_name)
            if cached is not None and cached[0] == key and cached[2]:
                self._thumb_last_used[bundle_name] = time.monotonic()
                return ver, cached[2]
            t0 = time.time()
            unityfs_bytes, source_ref = self.source.load_unityfs_bytes(bundle_name)
            env = UnityPy.load(unityfs_bytes)
            del unityfs_bytes
            by_pid = {obj.path_id: obj for obj in env.objects if obj.type.name == "Texture2D"}
            index: dict[str, object] = {}
            for obj in env.objects:
                if obj.type.name == "AssetBundle":
                    ab = obj.read()
                    for container_key, asset_info in ab.m_Container:
                        stem = Path(container_key).stem.lower()
                        pid = asset_info.asset.path_id
                        tex_obj = by_pid.get(pid)
                        if tex_obj is not None:
                            index[stem] = tex_obj
                    break
            self._thumb_caches[bundle_name] = (key, env, index)
            self._thumb_last_used[bundle_name] = time.monotonic()
            self._thumb_decode_locks.setdefault(bundle_name, threading.Lock())
            self._start_thumb_reaper_locked()
            print(
                f"[thumb] 已按需载入缩略图包 {source_ref} ({len(index)} 张缩略图, 耗时 {time.time() - t0:.2f}s, "
                f"闲置 {int(self._thumb_idle_ttl)}s 后自动释放)",
                flush=True,
            )
            return ver, index

    def _extract_bundle_thumbnail(
        self,
        *,
        bundle_name: str,
        stems: list[str],
        cache_subdir: str = "",
        loose_subdir: str = "thumbnails",
    ) -> Path:
        loose_fn = getattr(self.source, "find_loose_thumbnail", None)
        if callable(loose_fn):
            for st in stems:
                try:
                    loose_path = loose_fn(st, subdir=loose_subdir)
                except TypeError:
                    loose_path = loose_fn(st) if loose_subdir == "thumbnails" else None
                if loose_path is not None:
                    return loose_path

        ver, _ahash = self._asset_version_key()
        base_dir = (self.thumb_cache_dir / cache_subdir / ver) if cache_subdir else (self.thumb_cache_dir / ver)
        for st in stems:
            cand = base_dir / f"{st}.webp"
            if cand.is_file():
                return cand

        decode_lock = self._thumb_decode_locks.setdefault(bundle_name, threading.Lock())
        with decode_lock:
            for st in stems:
                cand = base_dir / f"{st}.webp"
                if cand.is_file():
                    return cand

            ver, index = self._ensure_bundle_thumb_index(bundle_name)
            self._thumb_last_used[bundle_name] = time.monotonic()
            base_dir = (self.thumb_cache_dir / cache_subdir / ver) if cache_subdir else (self.thumb_cache_dir / ver)
            chosen_stem = None
            tex_obj = None
            for st in stems:
                cand = base_dir / f"{st}.webp"
                if cand.is_file():
                    return cand
                obj = index.get(st)
                if obj is not None:
                    chosen_stem = st
                    tex_obj = obj
                    break

            if tex_obj is None or chosen_stem is None:
                raise FileNotFoundError(f"thumbnail not found in {bundle_name}: {stems[0]}")

            out_path = base_dir / f"{chosen_stem}.webp"
            base_dir.mkdir(parents=True, exist_ok=True)
            img = tex_obj.read().image
            tmp_path = out_path.with_name(f"{out_path.name}.{os.getpid()}.{threading.get_ident()}.tmp")
            img.save(tmp_path, format="WEBP", quality=85)
            tmp_path.replace(out_path)
            self._thumb_last_used[bundle_name] = time.monotonic()
            return out_path

    def get_costume_thumbnail(self, name: str) -> Path:
        clean = name.strip()
        if not clean or not re.fullmatch(r"[A-Za-z0-9_.-]+", clean):
            raise ValueError(f"invalid thumbnail name: {name}")
        return self._extract_bundle_thumbnail(
            bundle_name="thumbnail/costume",
            stems=[clean.lower()],
            cache_subdir="",
            loose_subdir="thumbnails",
        )

    def get_card_thumbnail(self, assetbundle_name: str, *, trained: bool = False) -> Path:
        clean = assetbundle_name.strip()
        if not clean or not re.fullmatch(r"[A-Za-z0-9_.-]+", clean):
            raise ValueError(f"invalid card thumbnail name: {assetbundle_name}")
        base = clean.lower()
        if base.endswith("_normal") or base.endswith("_after_training"):
            stems = [base]
        elif trained:
            stems = [f"{base}_after_training", f"{base}_normal"]
        else:
            stems = [f"{base}_normal", f"{base}_after_training"]
        return self._extract_bundle_thumbnail(
            bundle_name="thumbnail/chara",
            stems=stems,
            cache_subdir="chara",
            loose_subdir="card_thumbnails",
        )
