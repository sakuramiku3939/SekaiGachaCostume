#!/usr/bin/env python3
"""跨角色 3D 发型移植处理引擎（面向 Unity WebGL 实时渲染与物理模拟）：
1. 从官方/本地 UnityFS face bundle 提取 3D 网格（Face / Hair / Acc）、蒙皮头骨权重与贴图；
2. 计算 3D 颅骨球面差值 + 眼位垂直联动 + 耳后封口平滑 + 防穿模安全外推，输出紧凑 SHFD 二进制顶点位移场；
   （躯干/肩部避让交由 Unity 端原生 UTJ SpringBone 与 CL_* 碰撞体在实时动作中动态解算）
3. 空间感知三区 OKLab 自动染发（支持单色、5 段发根→发尾渐变、双色源归一化、可选左右拼色与 Acc 压痕清理），
   直接写入转换后的供体 WebGL AssetBundle，并自动置位 Mesh m_IsReadable = True；
4. 清理目标角色 B 额头旧刘海烘焙阴影，并按供体新刘海 3D 轮廓重烘焙柔和投影回目标 Face WebGL AssetBundle。
"""
from __future__ import annotations

import hashlib
import io
import json
import math
import os
import struct
import threading
import time
from collections import Counter, OrderedDict
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np
from PIL import Image, ImageDraw, ImageFilter
import UnityPy

try:
    from UnityPy.helpers.MeshHelper import MeshHandler
except ImportError:  # pragma: no cover
    from UnityPy.export.MeshExporter import MeshHandler

from bundle_converter import CONVERTER_VERSION, OfficialAssetManager
from costume_catalog import CostumeCatalog, body_group_for_figure

PROCESSOR_VERSION = f"hairswap-v4-{CONVERTER_VERSION}"
SHFD_MAGIC = 0x44464853  # ASCII "SHFD" little-endian
SKULL_CENTER = np.array([0.0, 0.084, 0.002], dtype=np.float64)


@dataclass
class ExtractedSubMesh:
    material_name: str
    material_kind: str
    indices: np.ndarray  # uint32 (3*T,)
    tex_main: str | None
    tex_shadow: str | None


@dataclass
class ExtractedMesh:
    name: str
    positions_unity: np.ndarray  # float32 (N, 3) Unity LH
    uv0: np.ndarray              # float32 (N, 2)
    head_weights: np.ndarray     # float32 (N,)
    submeshes: list[ExtractedSubMesh]


@dataclass
class ParsedFaceModel:
    bundle_name: str
    meshes: dict[str, ExtractedMesh]
    textures: dict[str, Image.Image]


class _LRUCache:
    def __init__(self, max_items: int = 48) -> None:
        self.max_items = max_items
        self._data: OrderedDict[str, Any] = OrderedDict()
        self._lock = threading.Lock()

    def get(self, key: str) -> Any | None:
        with self._lock:
            val = self._data.get(key)
            if val is not None:
                self._data.move_to_end(key)
            return val

    def put(self, key: str, value: Any) -> None:
        with self._lock:
            self._data[key] = value
            self._data.move_to_end(key)
            while len(self._data) > self.max_items:
                self._data.popitem(last=False)


def _classify_material_kind(mat_name: str, smr_name: str) -> str:
    lower = (mat_name or "").lower()
    if lower.endswith(" (instance)"):
        lower = lower[: -len(" (instance)")]
    smr_lower = (smr_name or "").lower()
    if "ehl" in lower or "eyelight" in lower:
        return "eyelight"
    if "eyelash" in lower:
        return "eyelash"
    if "eyebrow" in lower:
        return "eyebrow"
    if "eye" in lower:
        return "eye"
    if "hair" in lower or smr_lower == "hair":
        return "hair"
    if "acc" in lower or smr_lower == "acc":
        return "accessory"
    return "face"


def parse_unityfs_face_model(bundle_name: str, unityfs_bytes: bytes) -> ParsedFaceModel:
    env = UnityPy.load(unityfs_bytes)

    transforms: dict[int, tuple[str, int]] = {}
    smr_objs: list[Any] = []
    textures: dict[str, Image.Image] = {}
    tex_by_pid: dict[int, str] = {}
    mat_by_pid: dict[int, Any] = {}

    for obj in env.objects:
        t = obj.type.name
        if t == "Transform":
            tr = obj.read()
            go_name = "?"
            if tr.m_GameObject.path_id:
                try:
                    go_name = tr.m_GameObject.read().m_Name
                except Exception:
                    go_name = "?"
            transforms[obj.path_id] = (go_name, tr.m_Father.path_id)
        elif t == "SkinnedMeshRenderer":
            smr_objs.append(obj)
        elif t == "Material":
            mat_by_pid[obj.path_id] = obj.read()
        elif t == "Texture2D":
            tx = obj.read()
            tex_by_pid[obj.path_id] = tx.m_Name
            try:
                textures[tx.m_Name] = tx.image.convert("RGBA")
            except Exception:
                pass

    def root_info(pid: int) -> tuple[int, str]:
        seen: set[int] = set()
        last = pid
        while pid and pid in transforms and pid not in seen:
            seen.add(pid)
            last = pid
            pid = transforms[pid][1]
        return last, (transforms[last][0] if last in transforms else "?")

    smrs_by_root: dict[int, tuple[str, list[Any]]] = {}
    for obj in smr_objs:
        s = obj.read()
        if not s.m_GameObject.path_id or not s.m_Mesh.path_id:
            continue
        go = s.m_GameObject.read()
        t_pid = 0
        for comp in go.m_Component:
            c_pid = comp.component.path_id
            if c_pid in transforms:
                t_pid = c_pid
                break
        if not t_pid:
            continue
        r_pid, r_name = root_info(t_pid)
        smrs_by_root.setdefault(r_pid, (r_name, []))[1].append((go.m_Name, s))

    chosen_root_pid = None
    for r_pid, (r_name, _lst) in smrs_by_root.items():
        if r_name.lower() == "face":
            chosen_root_pid = r_pid
            break
    if chosen_root_pid is None and smrs_by_root:
        chosen_root_pid = next(iter(smrs_by_root.keys()))
    if chosen_root_pid is None:
        raise RuntimeError(f"face bundle 缺少有效 SkinnedMeshRenderer: {bundle_name}")

    extracted_meshes: dict[str, ExtractedMesh] = {}
    for go_name, s in smrs_by_root[chosen_root_pid][1]:
        mesh = s.m_Mesh.read()
        mh = MeshHandler(mesh)
        mh.process()

        verts = np.asarray(mh.m_Vertices, dtype=np.float32).reshape(-1, 3)
        n_verts = verts.shape[0]
        uv0_arr = np.asarray(mh.m_UV0, dtype=np.float32) if mh.m_UV0 else None
        if uv0_arr is not None and uv0_arr.size >= n_verts * 2:
            uv0 = uv0_arr.reshape(-1, 2)[:n_verts]
        else:
            uv0 = np.zeros((n_verts, 2), dtype=np.float32)

        head_bone_indices: set[int] = set()
        for bi, bp in enumerate(s.m_Bones):
            tr_info = transforms.get(bp.path_id)
            if tr_info and tr_info[0] in ("Head", "Neck"):
                head_bone_indices.add(bi)

        head_weights = np.ones((n_verts,), dtype=np.float32)
        bw_list = getattr(mh, "m_BoneWeights", None)
        bi_list = getattr(mh, "m_BoneIndices", None)
        if bw_list and bi_list and len(bw_list) == n_verts and head_bone_indices:
            hw = np.zeros((n_verts,), dtype=np.float32)
            bw_arr = np.asarray(bw_list, dtype=np.float32)
            bi_arr = np.asarray(bi_list, dtype=np.int32)
            for h_idx in head_bone_indices:
                hw += np.where(bi_arr == h_idx, bw_arr, 0.0).sum(axis=1)
            head_weights = np.clip(hw, 0.0, 1.0)

        submesh_tris = mh.get_triangles()
        submeshes: list[ExtractedSubMesh] = []
        for si, tris in enumerate(submesh_tris):
            idx_arr = np.asarray(tris, dtype=np.uint32).reshape(-1)
            mat_name = f"mat_{si}"
            tex_main = tex_shadow = None
            if si < len(s.m_Materials):
                mp = s.m_Materials[si]
                if mp.file_id == 0 and mp.path_id in mat_by_pid:
                    mat = mat_by_pid[mp.path_id]
                    mat_name = mat.m_Name
                    for k, v in dict(mat.m_SavedProperties.m_TexEnvs).items():
                        tx_pptr = v.m_Texture
                        if tx_pptr.file_id == 0 and tx_pptr.path_id in tex_by_pid:
                            tname = tex_by_pid[tx_pptr.path_id]
                            if k == "_MainTex":
                                tex_main = tname
                            elif k == "_ShadowTex":
                                tex_shadow = tname
            submeshes.append(
                ExtractedSubMesh(
                    material_name=mat_name,
                    material_kind=_classify_material_kind(mat_name, go_name),
                    indices=idx_arr,
                    tex_main=tex_main,
                    tex_shadow=tex_shadow,
                )
            )

        extracted_meshes[go_name] = ExtractedMesh(
            name=go_name,
            positions_unity=verts,
            uv0=uv0,
            head_weights=head_weights,
            submeshes=submeshes,
        )

    return ParsedFaceModel(bundle_name=bundle_name, meshes=extracted_meshes, textures=textures)


# ---------------------------------------------------------------------------
# 3D 颅骨贴合 + 五官眼位联动（Unity LH 空间）
# ---------------------------------------------------------------------------

def _smoothstep(edge0: float, edge1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - edge0) / max(edge1 - edge0, 1e-6), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def _extract_face_anatomy(face_mesh: ExtractedMesh) -> dict[str, Any]:
    v = face_mesh.positions_unity.astype(np.float64)
    skin_indices = []
    eye_ys = []
    brow_ys = []
    for sm in face_mesh.submeshes:
        idx = np.unique(sm.indices)
        if len(idx) == 0:
            continue
        if sm.material_kind == "face":
            skin_indices.append(idx)
        elif sm.material_kind == "eye":
            eye_ys.append(float(v[idx, 1].mean()))
        elif sm.material_kind == "eyebrow":
            brow_ys.append(float(v[idx, 1].mean()))

    skin_verts = v[np.unique(np.concatenate(skin_indices))] if skin_indices else v
    mid = skin_verts[(skin_verts[:, 1] >= 0.055) & (skin_verts[:, 1] <= 0.125)]
    if len(mid) < 20:
        mid = skin_verts
    half_w = float(np.percentile(np.abs(mid[:, 0]), 98.5))
    y_max = float(np.percentile(skin_verts[:, 1], 99.5))
    y_min = float(np.percentile(skin_verts[:, 1], 2.0))
    forehead = skin_verts[
        (skin_verts[:, 1] >= 0.095)
        & (skin_verts[:, 1] <= 0.145)
        & (np.abs(skin_verts[:, 0]) <= 0.045)
    ]
    z_forehead = float(np.percentile(forehead[:, 2], 95.0)) if len(forehead) >= 10 else float(np.percentile(skin_verts[:, 2], 95.0))
    return {
        "skinVerts": skin_verts,
        "metrics": {
            "halfWidth": half_w,
            "yMax": y_max,
            "yMin": y_min,
            "zForehead": z_forehead,
            "eyeY": float(np.mean(eye_ys)) if eye_ys else 0.0785,
            "browY": float(np.mean(brow_ys)) if brow_ys else 0.0970,
        },
    }


def _build_spherical_skull_envelope(
    face_verts: np.ndarray,
    center: np.ndarray = SKULL_CENTER,
    n_az: int = 72,
    n_el: int = 36,
) -> tuple[np.ndarray, np.ndarray]:
    rel = face_verts - center[None, :]
    r = np.linalg.norm(rel, axis=1)
    az = np.arctan2(rel[:, 0], rel[:, 2])
    el = np.arcsin(np.clip(rel[:, 1] / np.maximum(r, 1e-7), -1.0, 1.0))

    az_idx = np.clip(((az + math.pi) / (2.0 * math.pi) * n_az).astype(np.int32), 0, n_az - 1)
    el_idx = np.clip(((el + math.pi * 0.5) / math.pi * n_el).astype(np.int32), 0, n_el - 1)

    grid = np.zeros((n_el, n_az), dtype=np.float64)
    valid = np.zeros((n_el, n_az), dtype=np.float64)
    for e_i, a_i, rv in zip(el_idx, az_idx, r):
        if rv > grid[e_i, a_i]:
            grid[e_i, a_i] = rv
            valid[e_i, a_i] = 1.0

    filled = grid.copy()
    v_dil = valid.copy()
    for _ in range(2):
        g_pad = np.pad(filled, ((1, 1), (0, 0)), mode="edge")
        v_pad = np.pad(v_dil, ((1, 1), (0, 0)), mode="edge")
        best = filled.copy()
        vbest = v_dil.copy()
        for de in (-1, 0, 1):
            for da in (-1, 0, 1):
                shifted_g = np.roll(g_pad[1 + de : 1 + de + n_el, :], da, axis=1)
                shifted_v = np.roll(v_pad[1 + de : 1 + de + n_el, :], da, axis=1)
                mask = (vbest < 0.5) & (shifted_v > 0.5)
                best = np.where(mask, np.maximum(best, shifted_g), best)
                vbest = np.where(mask, 1.0, vbest)
        filled, v_dil = best, vbest

    smooth = filled.copy()
    for _ in range(2):
        g_pad = np.pad(smooth, ((1, 1), (0, 0)), mode="edge")
        v_pad = np.pad(v_dil, ((1, 1), (0, 0)), mode="edge")
        acc = np.zeros_like(smooth)
        wacc = np.zeros_like(smooth)
        for de, we in ((-1, 0.25), (0, 0.5), (1, 0.25)):
            for da, wa in ((-1, 0.25), (0, 0.5), (1, 0.25)):
                w = we * wa
                sg = np.roll(g_pad[1 + de : 1 + de + n_el, :], da, axis=1)
                sv = np.roll(v_pad[1 + de : 1 + de + n_el, :], da, axis=1)
                acc += sg * sv * w
                wacc += sv * w
        smooth = np.where(wacc > 1e-6, np.maximum(smooth, acc / np.maximum(wacc, 1e-6)), smooth)

    return smooth, v_dil


def _sample_spherical_grid(
    grid: np.ndarray,
    valid: np.ndarray,
    pts: np.ndarray,
    center: np.ndarray = SKULL_CENTER,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    n_el, n_az = grid.shape
    rel = pts - center[None, :]
    r_pt = np.linalg.norm(rel, axis=1)
    unit_dir = rel / np.maximum(r_pt[:, None], 1e-7)

    az = np.arctan2(rel[:, 0], rel[:, 2])
    el = np.arcsin(np.clip(rel[:, 1] / np.maximum(r_pt, 1e-7), -1.0, 1.0))

    fa = (az + math.pi) / (2.0 * math.pi) * n_az - 0.5
    fe = (el + math.pi * 0.5) / math.pi * n_el - 0.5

    a0 = np.floor(fa).astype(np.int32)
    e0 = np.floor(fe).astype(np.int32)
    ta = fa - a0
    te = fe - e0

    a0_w = a0 % n_az
    a1_w = (a0 + 1) % n_az
    e0_c = np.clip(e0, 0, n_el - 1)
    e1_c = np.clip(e0 + 1, 0, n_el - 1)

    g00, g01 = grid[e0_c, a0_w], grid[e0_c, a1_w]
    g10, g11 = grid[e1_c, a0_w], grid[e1_c, a1_w]
    v00, v01 = valid[e0_c, a0_w], valid[e0_c, a1_w]
    v10, v11 = valid[e1_c, a0_w], valid[e1_c, a1_w]

    w00 = (1.0 - te) * (1.0 - ta)
    w01 = (1.0 - te) * ta
    w10 = te * (1.0 - ta)
    w11 = te * ta

    v_sum = w00 * v00 + w01 * v01 + w10 * v10 + w11 * v11
    g_sum = w00 * g00 * v00 + w01 * g01 * v01 + w10 * g10 * v10 + w11 * g11 * v11
    r_surf = np.where(v_sum > 0.25, g_sum / np.maximum(v_sum, 1e-6), 0.0)
    return r_pt, r_surf, v_sum, unit_dir


def _skin_border(face_mesh: ExtractedMesh) -> tuple[np.ndarray, np.ndarray]:
    """保留开放边的端点以及连接关系，供顶点匹配和线段投影共用。"""
    edge_counts: Counter[tuple[int, int]] = Counter()
    for sm in face_mesh.submeshes:
        if sm.material_kind != "face":
            continue
        tris = sm.indices.reshape(-1, 3)
        for i0, i1, i2 in tris:
            a0, a1, a2 = int(i0), int(i1), int(i2)
            edge_counts[(a0, a1) if a0 < a1 else (a1, a0)] += 1
            edge_counts[(a1, a2) if a1 < a2 else (a2, a1)] += 1
            edge_counts[(a2, a0) if a2 < a0 else (a0, a2)] += 1
    edges = np.asarray(sorted(e for e, count in edge_counts.items() if count == 1), dtype=np.intp).reshape(-1, 2)
    pts = face_mesh.positions_unity[np.unique(edges)].astype(np.float64)
    _, uidx = np.unique(np.round(pts, 5), axis=0, return_index=True)
    return pts[uidx], face_mesh.positions_unity[edges].astype(np.float64)


def _nearest_border(points: np.ndarray, edges: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """到开放边线段的最近点和距离（米）；仅用于少量耳际控制点。"""
    start = edges[:, 0]
    vec = edges[:, 1] - start
    length_sq = np.maximum((vec * vec).sum(axis=1), 1e-12)
    t = ((points[:, None, :] - start) * vec).sum(axis=2) / length_sq
    projected = start + np.clip(t, 0.0, 1.0)[:, :, None] * vec
    dist_sq = ((projected - points[:, None, :]) ** 2).sum(axis=2)
    idx = np.arange(len(points)), dist_sq.argmin(axis=1)
    return projected[idx], np.sqrt(dist_sq[idx])


@dataclass
class _EarFit:
    indices: np.ndarray
    positions: np.ndarray
    gap_mm: float | None = None
    alternative: np.ndarray | None = None
    alternative_gap_mm: float | None = None


def _fit_ear_seam(
    hair_raw: np.ndarray, pts: np.ndarray, hw: np.ndarray,
    face_a_mesh: ExtractedMesh, face_b_mesh: ExtractedMesh,
    m_a: dict[str, float], m_b: dict[str, float],
) -> _EarFit:
    ba, edges_a = _skin_border(face_a_mesh)
    bb, edges_b = _skin_border(face_b_mesh)
    y_cap_a = m_a["browY"] + 0.008
    y_cap_b = m_b["browY"] + 0.012
    ba_side = ba[(np.abs(ba[:, 0]) >= 0.024) & (ba[:, 1] >= m_a["yMin"] + 0.015) & (ba[:, 1] <= y_cap_a) & (ba[:, 2] <= 0.028)]
    bb_side = bb[(np.abs(bb[:, 0]) >= 0.024) & (bb[:, 1] >= m_b["yMin"] + 0.015) & (bb[:, 1] <= y_cap_b) & (bb[:, 2] <= 0.032)]
    if len(ba_side) < 6 or len(bb_side) < 6:
        return _EarFit(np.empty(0, dtype=np.intp), pts)

    y, z = hair_raw[:, 1], hair_raw[:, 2]
    da_mat = np.linalg.norm(hair_raw[:, None, :] - ba_side[None, :, :], axis=2)
    min_ia = np.argmin(da_mat, axis=1)
    min_da = da_mat[np.arange(len(hair_raw)), min_ia]
    seam_mask = (
        (min_da < 0.0045)
        & (hw >= 0.5)
        & (np.abs(hair_raw[:, 0]) >= 0.024)
        & (y >= m_a["yMin"] + 0.015)
        & (y <= y_cap_a)
        & (z <= 0.026)
    )
    seam_indices = np.where(seam_mask)[0]
    if not len(seam_indices):
        return _EarFit(seam_indices, pts)

    seam_raw_pts = hair_raw[seam_indices]
    _, u_sel = np.unique(np.round(seam_raw_pts, 5), axis=0, return_index=True)
    ctrl_idx = seam_indices[u_sel]
    ctrl_pts = hair_raw[ctrl_idx]
    ctrl_da = min_da[ctrl_idx]
    src_bp = ba_side[min_ia[ctrl_idx]]
    matched = np.empty_like(src_bp)
    for k, sp in enumerate(src_bp):
        same_side = bb_side[np.sign(bb_side[:, 0]) == np.sign(sp[0])]
        if len(same_side) == 0:
            same_side = bb_side
        diff = same_side - sp[None, :]
        dist2 = diff[:, 0] ** 2 + (diff[:, 1] * 0.85) ** 2 + (diff[:, 2] * 1.25) ** 2
        matched[k] = same_side[np.argmin(dist2)]

    def warp(target: np.ndarray) -> np.ndarray:
        # 保留原有发际线咬合量和同侧插值，让两个方案只改变边界对应关系。
        ctrl_targets = target + (ctrl_pts - src_bp)
        tuck = 1.0 - _smoothstep(0.0015, 0.0045, ctrl_da)
        inward = SKULL_CENTER - ctrl_targets
        inward[:, 1] = 0.0
        inward /= np.maximum(np.linalg.norm(inward, axis=1, keepdims=True), 1e-6)
        ctrl_targets += inward * (0.0010 * tuck[:, None])
        ctrl_targets[:, 1] -= 0.0007 * tuck
        ctrl_corr = ctrl_targets - pts[ctrl_idx]
        cmag = np.linalg.norm(ctrl_corr, axis=1, keepdims=True)
        ctrl_corr = np.where(cmag > 0.011, ctrl_corr * (0.011 / np.maximum(cmag, 1e-6)), ctrl_corr)

        # 左右侧独立做 Shepard IDW 插值（严格满足凸包保界，零振荡过冲）
        eps = 0.0020
        total_corr = np.zeros_like(pts)
        for side_sign in (-1.0, 1.0):
            s_ctrl = np.where(np.sign(ctrl_pts[:, 0]) == side_sign)[0]
            s_hair = np.where(np.sign(hair_raw[:, 0]) == side_sign)[0]
            if len(s_ctrl) == 0 or len(s_hair) == 0:
                continue
            c_p = ctrl_pts[s_ctrl]
            c_y = ctrl_corr[s_ctrl]
            D_hc = np.linalg.norm(hair_raw[s_hair][:, None, :] - c_p[None, :, :], axis=2)
            W = 1.0 / (np.power(D_hc, 2.5) + eps ** 2.5)
            eval_corr = (W @ c_y) / np.maximum(W.sum(axis=1, keepdims=True), 1e-12)

            d_min = D_hc.min(axis=1)
            falloff = np.exp(-0.5 * (np.maximum(0.0, d_min - 0.002) / 0.022) ** 2)
            side_gate = _smoothstep(0.020, 0.032, np.abs(hair_raw[s_hair, 0]))
            eff = falloff * np.clip(hw[s_hair], 0.0, 1.0) * side_gate
            total_corr[s_hair] = eval_corr * eff[:, None]
        return pts + total_corr

    result = _EarFit(seam_indices, warp(matched))
    # 只检查原本焊在皮肤边上的点，排除发束设计上就有的间隙。
    _, native_dist = _nearest_border(seam_raw_pts, edges_a)
    welded = seam_indices[native_dist < 0.0001]
    if not len(welded):
        return result

    def gap_mm(candidate: np.ndarray) -> float:
        return float(_nearest_border(candidate[welded], edges_b)[1].max()) * 1000.0

    result.gap_mm = gap_mm(result.positions)
    if result.gap_mm <= 3.0:
        return result

    projected, edge_dist = _nearest_border(src_bp, edges_b)
    vertex_dist = np.linalg.norm(matched - src_bp, axis=1)
    replace = (
        (ctrl_da < 0.0001) & (vertex_dist > 0.0045)
        & (edge_dist + 0.001 < vertex_dist) & (src_bp[:, 0] * projected[:, 0] > 0)
    )
    if np.any(replace):
        candidate = warp(np.where(replace[:, None], projected, matched))
        new_gap = gap_mm(candidate)
        if new_gap <= result.gap_mm - 0.5:
            result.alternative = candidate
            result.alternative_gap_mm = new_gap
    return result


def _measure_head_clipping_mm(
    hair_pts: np.ndarray,
    face_b_grid: np.ndarray,
    face_b_valid: np.ndarray,
    face_b_metrics: dict[str, float],
    orig_clear_a: np.ndarray | None = None,
) -> np.ndarray:
    r_pt, r_surf, cov, _ = _sample_spherical_grid(face_b_grid, face_b_valid, hair_pts)
    y_top_limit = max(face_b_metrics["yMax"], face_b_metrics["browY"] + 0.035) + 0.025
    in_head_band = (
        (cov > 0.5)
        & (hair_pts[:, 1] >= face_b_metrics["yMin"] + 0.010)
        & (hair_pts[:, 1] <= y_top_limit)
        & (hair_pts[:, 2] >= -0.045)
    )
    if orig_clear_a is not None:
        # 原本在来源角色自身头部就嵌在耳廓投影内侧的耳根贴合顶点不计入假穿模
        in_head_band = in_head_band & (orig_clear_a > -0.0015)
    pen_m = np.where(in_head_band, np.maximum(0.0, r_surf - r_pt), 0.0)
    return (pen_m * 1000.0).astype(np.float32)


def compute_hair_fit_delta(
    hair_mesh: ExtractedMesh,
    face_a_mesh: ExtractedMesh,
    face_b_mesh: ExtractedMesh,
    *,
    margin_mm: float = 1.8,
    delta_transfer_weight: float = 0.75,
    pushout_weight: float = 1.0,
    tip_protect: float = 0.85,
    eye_align_weight: float = 0.75,
) -> dict[str, Any]:
    hair_raw = hair_mesh.positions_unity.astype(np.float64)
    anat_a = _extract_face_anatomy(face_a_mesh)
    anat_b = _extract_face_anatomy(face_b_mesh)
    m_a = anat_a["metrics"]
    m_b = anat_b["metrics"]

    grid_a, valid_a = _build_spherical_skull_envelope(anat_a["skinVerts"])
    grid_b, valid_b = _build_spherical_skull_envelope(anat_b["skinVerts"])

    # 先测每个发型顶点在来源角色 A 自身头骨上的原始有符号间隙：
    # 防止耳廓外缘在球面网格中膨胀后把原本紧贴耳根/太阳穴的发际线顶点误判为穿模并向外炸飞。
    r_raw_a, r_a_orig, cov_a_orig, _ = _sample_spherical_grid(grid_a, valid_a, hair_raw)
    orig_clear_a = np.where(cov_a_orig > 0.35, r_raw_a - r_a_orig, 0.010)

    clip_before = _measure_head_clipping_mm(hair_raw, grid_b, valid_b, m_b, orig_clear_a)

    sx = float(np.clip(m_b["halfWidth"] / max(m_a["halfWidth"], 1e-4), 0.88, 1.18))
    # 改用全角色一致的解剖地标（browY / eyeY）计算纵向头冠对齐，
    # 避免部分角色隐藏头皮网格截断高度（yMax 127mm vs 141mm）把发顶误拉低造成皇冠浮空。
    dy_brow = m_b["browY"] - m_a["browY"]
    dy_eye = m_b["eyeY"] - m_a["eyeY"]
    dy_upper = float(np.clip(0.55 * dy_brow + 0.45 * dy_eye, -0.008, 0.010))
    dz_forehead = float(np.clip(m_b["zForehead"] - m_a["zForehead"], -0.008, 0.012))
    eye_delta_y = float(np.clip(dy_eye, -0.006, 0.008))

    y = hair_raw[:, 1]
    z = hair_raw[:, 2]
    hw = hair_mesh.head_weights.astype(np.float64)

    y_region = _smoothstep(0.010, 0.075, y)
    skull_follow = y_region * (1.0 - tip_protect + tip_protect * np.clip(hw * 1.15, 0.15, 1.0))

    anchor = np.array([0.0, 0.088, 0.004], dtype=np.float64)
    pts = hair_raw.copy()

    # 1) 全局头宽平滑对齐 + 解剖基准纵向对齐 + 耳后过渡
    back_seam_smooth = 0.72 + 0.28 * _smoothstep(-0.070, -0.010, z)
    width_blend = np.clip((0.35 + 0.65 * skull_follow) * back_seam_smooth, 0.0, 1.0)
    pts[:, 0] = anchor[0] + (pts[:, 0] - anchor[0]) * (1.0 + (sx - 1.0) * width_blend)

    upper_mask = _smoothstep(0.065, 0.120, y)
    pts[:, 1] += dy_upper * 0.75 * upper_mask * np.clip(0.4 + 0.6 * hw, 0.0, 1.0)
    front_mask = _smoothstep(0.010, 0.055, z) * upper_mask
    pts[:, 2] += dz_forehead * 0.55 * front_mask

    # 2) 眼位垂直联动（温和对齐前刘海下缘，避免与步骤 1 叠加过量）
    if abs(eye_delta_y) > 0.0005 and eye_align_weight > 0.01:
        bang_z = _smoothstep(0.022, 0.052, z)
        bang_x = 1.0 - _smoothstep(0.036, 0.060, np.abs(hair_raw[:, 0]))
        bang_y_lo = _smoothstep(m_a["eyeY"] - 0.024, m_a["eyeY"] - 0.004, y)
        bang_y_hi = 1.0 - _smoothstep(m_a["browY"] + 0.016, m_a["browY"] + 0.040, y)
        bang_mask = bang_z * bang_x * bang_y_lo * bang_y_hi
        pts[:, 1] += (eye_delta_y - dy_upper * 0.50) * eye_align_weight * bang_mask

    # 3) 球面差值形变 + 耳后衰减
    r_pt, r_b, cov_b, udir = _sample_spherical_grid(grid_b, valid_b, pts)
    _, r_a, cov_a, _ = _sample_spherical_grid(grid_a, valid_a, hair_raw)
    rear_fade = _smoothstep(-0.048, -0.012, z)
    both_valid = (cov_a > 0.5) & (cov_b > 0.5) & (y >= m_b["yMin"] + 0.008) & (z >= -0.048)
    dist_from_skull_a = np.maximum(0.0, r_pt - r_a)
    prox_weight = np.exp(-((dist_from_skull_a / 0.028) ** 2))
    delta_r = np.clip(r_b - r_a, -0.006, 0.016)
    shift_delta = np.where(both_valid, delta_r * delta_transfer_weight * prox_weight * skull_follow * rear_fade, 0.0)
    pts = pts + udir * shift_delta[:, None]

    # 耳际点参与封口，不参与前后两次头颅穿模统计。
    ear = _fit_ear_seam(hair_raw, pts, hw, face_a_mesh, face_b_mesh, m_a, m_b)
    clip_before[ear.indices] = 0.0
    original_depth = np.maximum(-orig_clear_a * 1000.0, 0.0)

    # 4) 相对间隙保持的颅骨防穿模推离（严禁把耳根贴合顶点误推成耳上缝隙）
    margin_m = max(0.0, margin_mm) * 0.001
    orig_pos_gate = _smoothstep(-0.0005, 0.0018, orig_clear_a)
    req_clear = (
        np.where(orig_clear_a < 0.0, orig_clear_a, np.minimum(margin_m, np.maximum(0.0006, orig_clear_a)))
        * orig_pos_gate
        + orig_clear_a * (1.0 - orig_pos_gate)
    )

    def push_out(pts: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        r_pt2, r_b2, cov_b2, udir2 = _sample_spherical_grid(grid_b, valid_b, pts)
        y_top_limit = max(m_b["yMax"], m_b["browY"] + 0.035) + 0.025
        in_check = (
            (cov_b2 > 0.5)
            & (pts[:, 1] >= m_b["yMin"] + 0.010)
            & (pts[:, 1] <= y_top_limit)
            & (pts[:, 2] >= -0.045)
            & (orig_clear_a > -0.0015)
        )
        in_check[ear.indices] = False

        need_push = np.where(in_check, np.maximum(0.0, (r_b2 + req_clear) - r_pt2), 0.0)
        need_push = np.minimum(need_push, 0.018) * pushout_weight
        pts = pts + udir2 * need_push[:, None]

        if float(need_push.max()) > 0.0005:
            r_pt3, r_b3, cov_b3, udir3 = _sample_spherical_grid(grid_b, valid_b, pts)
            final_fix = np.where(in_check & (cov_b3 > 0.5), np.maximum(0.0, (r_b3 + req_clear * 0.85) - r_pt3), 0.0)
            pts = pts + udir3 * np.minimum(final_fix, 0.016)[:, None]

        clip_after = _measure_head_clipping_mm(pts, grid_b, valid_b, m_b, orig_clear_a)
        clip_after[ear.indices] = 0.0
        return pts, clip_after

    pts, clip_after = push_out(ear.positions)
    used_projection = False
    if ear.alternative is not None:
        # 两个方案都走完同一套避让，再检查是否会让其他区域产生更多穿模。
        candidate, candidate_clip = push_out(ear.alternative)
        if (np.count_nonzero(candidate_clip > 0.25) <= np.count_nonzero(clip_after > 0.25)
                and np.count_nonzero(candidate_clip - original_depth > 0.25)
                <= np.count_nonzero(clip_after - original_depth > 0.25)):
            pts, clip_after = candidate, candidate_clip
            used_projection = True
    seam_gap = ear.alternative_gap_mm if used_projection else ear.gap_mm
    extra_depth = np.maximum(clip_after - original_depth, 0.0)
    delta_unity = (pts - hair_raw).astype(np.float32)

    # 打包 SHFD v1 二进制位移场（供 Unity GachaHairSwapper.TryParseFitDelta 读取）
    pivot = (0.0, float(anchor[1]), float(anchor[2]))
    header = struct.pack("<IIIfff", SHFD_MAGIC, 1, int(len(delta_unity)), pivot[0], pivot[1], pivot[2])
    delta_bytes = header + np.ascontiguousarray(delta_unity, dtype="<f4").tobytes()

    return {
        "fittedPositionsUnity": pts.astype(np.float32),
        "deltaBytes": delta_bytes,
        "metrics": {
            "widthRatio": round(sx, 4),
            "foreheadDeltaMm": round(dy_upper * 1000.0, 2),
            "eyeDeltaMm": round((m_b["eyeY"] - m_a["eyeY"]) * 1000.0, 2),
            "clipBeforeMaxMm": round(float(clip_before.max()) if len(clip_before) else 0.0, 2),
            "clipBeforeCount": int((clip_before > 0.25).sum()),
            "clipAfterMaxMm": round(float(clip_after.max()) if len(clip_after) else 0.0, 2),
            "clipAfterCount": int((clip_after > 0.25).sum()),
            "clipExtraCount": int((extra_depth > 0.25).sum()),
            "clipExtraMaxMm": round(float(extra_depth.max(initial=0.0)), 2),
            "earSeamSnapped": int(len(ear.indices)),
            "earSeamMaxMm": round(seam_gap, 2) if seam_gap is not None else None,
            "earSeamProjected": used_projection,
            "vertexCount": int(len(hair_raw)),
        },
    }


# ---------------------------------------------------------------------------
# 额头旧刘海阴影清理 + 按新供体刘海 3D 轮廓重烘焙柔和投影
# ---------------------------------------------------------------------------

def _hex_to_rgb255(hex_str: str, fallback: tuple[int, int, int] = (228, 197, 204)) -> np.ndarray:
    s = (hex_str or "").strip().lstrip("#")
    if len(s) == 6:
        try:
            return np.array([int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16)], dtype=np.float64)
        except ValueError:
            pass
    return np.array(fallback, dtype=np.float64)


def process_face_forehead_texture(
    img: Image.Image,
    face_mesh: ExtractedMesh,
    fitted_hair_pts: np.ndarray,
    hair_mesh: ExtractedMesh,
    skin_shadow_hex: str,
    mode: str = "rebake",
) -> Image.Image:
    if mode == "raw":
        return img.copy()

    arr = np.asarray(img.convert("RGBA"), dtype=np.uint8)
    h, w, _ = arr.shape
    v = face_mesh.positions_unity.astype(np.float64)
    uv = face_mesh.uv0
    if v is None or uv is None or len(v) == 0:
        return img.copy()

    anat = _extract_face_anatomy(face_mesh)
    brow_y = anat["metrics"]["browY"]
    eye_y = anat["metrics"]["eyeY"]
    y_max = anat["metrics"]["yMax"]

    face_tris_list = [sm.indices.reshape(-1, 3) for sm in face_mesh.submeshes if sm.material_kind == "face"]
    if not face_tris_list:
        return img.copy()
    face_tris = np.concatenate(face_tris_list, axis=0)
    face_idx = np.unique(face_tris)

    clean_v = (
        (v[face_idx, 1] >= brow_y - 0.014)
        & (v[face_idx, 1] <= brow_y - 0.001)
        & (np.abs(v[face_idx, 0]) <= 0.018)
        & (v[face_idx, 2] >= 0.035)
    )
    sample_pts = face_idx[clean_v]
    if len(sample_pts) >= 4:
        px = np.clip((uv[sample_pts, 0] % 1.0) * w, 0, w - 1).astype(np.int32)
        py = np.clip((1.0 - (uv[sample_pts, 1] % 1.0)) * h, 0, h - 1).astype(np.int32)
        skin_samples = arr[py, px, :3].astype(np.float64)
        luma = skin_samples @ np.array([0.299, 0.587, 0.114])
        top_half = skin_samples[luma >= np.percentile(luma, 55.0)]
        clean_skin = np.median(top_half if len(top_half) else skin_samples, axis=0)
    else:
        clean_skin = np.median(
            arr[int(0.76 * h) : int(0.84 * h), int(0.20 * w) : int(0.30 * w), :3].reshape(-1, 3), axis=0
        )

    mask_img = Image.new("L", (w, h), 0)
    draw = ImageDraw.Draw(mask_img)
    for i0, i1, i2 in face_tris:
        y_mean = float(v[i0, 1] + v[i1, 1] + v[i2, 1]) / 3.0
        z_mean = float(v[i0, 2] + v[i1, 2] + v[i2, 2]) / 3.0
        if y_mean <= brow_y + 0.0015 or z_mean < -0.005:
            continue
        t = max(0.0, min(1.0, (y_mean - (brow_y + 0.0015)) / 0.011))
        val = int(round(t * t * (3.0 - 2.0 * t) * 255.0))
        if val <= 0:
            continue
        u0, v0 = float(uv[i0, 0]) % 1.0, float(uv[i0, 1]) % 1.0
        u1, v1 = float(uv[i1, 0]) % 1.0, float(uv[i1, 1]) % 1.0
        u2, v2 = float(uv[i2, 0]) % 1.0, float(uv[i2, 1]) % 1.0
        if max(abs(u0 - u1), abs(u1 - u2), abs(u0 - u2)) > 0.35:
            continue
        draw.polygon([(u0 * w, (1.0 - v0) * h), (u1 * w, (1.0 - v1) * h), (u2 * w, (1.0 - v2) * h)], fill=val)

    mask_img = mask_img.filter(ImageFilter.GaussianBlur(radius=max(3.0, w * 0.008)))
    w_map = np.asarray(mask_img, dtype=np.float64) / 255.0

    rgb = arr[:, :, :3].astype(np.float64)
    diff = np.linalg.norm(rgb - clean_skin[None, None, :], axis=2)
    shadow_strength = np.clip((diff - 4.0) / 18.0, 0.0, 1.0)
    blend = w_map * shadow_strength * 0.94

    clean_rgb = rgb * (1.0 - blend[:, :, None]) + clean_skin[None, None, :] * blend[:, :, None]
    clean_arr = arr.copy()
    clean_arr[:, :, :3] = np.clip(clean_rgb + 0.5, 0.0, 255.0).astype(np.uint8)
    if mode == "clean":
        return Image.fromarray(clean_arr, mode="RGBA")

    # 按新供体 Hair A 贴合后的前刘海 3D 轮廓重烘焙柔和投影
    proj_size = 256
    x_min_p, x_max_p = -0.075, 0.075
    y_min_p, y_max_p = eye_y - 0.006, y_max + 0.025
    shift_x, shift_y = 0.0018, -0.0050

    proj_img = Image.new("L", (proj_size, proj_size), 0)
    pdraw = ImageDraw.Draw(proj_img)
    hp = fitted_hair_pts.astype(np.float64)
    for sm in hair_mesh.submeshes:
        htris = sm.indices.reshape(-1, 3)
        for i0, i1, i2 in htris:
            z_mean = (hp[i0, 2] + hp[i1, 2] + hp[i2, 2]) / 3.0
            y_mean = (hp[i0, 1] + hp[i1, 1] + hp[i2, 1]) / 3.0
            if z_mean < 0.018 or y_mean < eye_y - 0.005:
                continue
            pts_2d = []
            for idx_v in (i0, i1, i2):
                px_p = (hp[idx_v, 0] + shift_x - x_min_p) / (x_max_p - x_min_p) * proj_size
                py_p = (1.0 - (hp[idx_v, 1] + shift_y - y_min_p) / (y_max_p - y_min_p)) * proj_size
                pts_2d.append((px_p, py_p))
            pdraw.polygon(pts_2d, fill=255)

    proj_soft = proj_img.filter(ImageFilter.GaussianBlur(radius=5.5))
    proj_arr = np.asarray(proj_soft, dtype=np.float64) / 255.0

    shad_uv_img = Image.new("L", (w, h), 0)
    sdraw = ImageDraw.Draw(shad_uv_img)
    for i0, i1, i2 in face_tris:
        y_mean = float(v[i0, 1] + v[i1, 1] + v[i2, 1]) / 3.0
        z_mean = float(v[i0, 2] + v[i1, 2] + v[i2, 2]) / 3.0
        x_mean = float(v[i0, 0] + v[i1, 0] + v[i2, 0]) / 3.0
        if y_mean < brow_y - 0.004 or z_mean < 0.012:
            continue
        px_f = int(np.clip((x_mean - x_min_p) / (x_max_p - x_min_p) * proj_size, 0, proj_size - 1))
        py_f = int(np.clip((1.0 - (y_mean - y_min_p) / (y_max_p - y_min_p)) * proj_size, 0, proj_size - 1))
        occ = proj_arr[py_f, px_f]
        if occ <= 0.02:
            continue
        v_fade = max(0.0, min(1.0, (y_mean - (brow_y - 0.004)) / 0.012))
        val = int(round(occ * v_fade * 255.0))
        if val <= 2:
            continue
        u0, v0 = float(uv[i0, 0]) % 1.0, float(uv[i0, 1]) % 1.0
        u1, v1 = float(uv[i1, 0]) % 1.0, float(uv[i1, 1]) % 1.0
        u2, v2 = float(uv[i2, 0]) % 1.0, float(uv[i2, 1]) % 1.0
        if max(abs(u0 - u1), abs(u1 - u2), abs(u0 - u2)) > 0.35:
            continue
        sdraw.polygon([(u0 * w, (1.0 - v0) * h), (u1 * w, (1.0 - v1) * h), (u2 * w, (1.0 - v2) * h)], fill=val)

    shad_uv_img = shad_uv_img.filter(ImageFilter.GaussianBlur(radius=max(4.0, w * 0.007)))
    shad_uv = (np.asarray(shad_uv_img, dtype=np.float64) / 255.0) * 0.44

    shadow_tint = _hex_to_rgb255(skin_shadow_hex)
    clean_luma = float(clean_skin @ np.array([0.299, 0.587, 0.114]))
    tint_luma = float(shadow_tint @ np.array([0.299, 0.587, 0.114]))
    if clean_luma < tint_luma * 0.96:
        shadow_tint = shadow_tint * (clean_luma / max(tint_luma, 1.0)) * 0.90

    rebaked_rgb = clean_rgb * (1.0 - shad_uv[:, :, None]) + shadow_tint[None, None, :] * shad_uv[:, :, None]
    rebaked_arr = clean_arr.copy()
    rebaked_arr[:, :, :3] = np.clip(rebaked_rgb + 0.5, 0.0, 255.0).astype(np.uint8)
    return Image.fromarray(rebaked_arr, mode="RGBA")


# ---------------------------------------------------------------------------
# 空间感知三区 OKLab 染发 + Acc 接触阴影清理
# ---------------------------------------------------------------------------

def _srgb_to_linear(c: np.ndarray) -> np.ndarray:
    return np.where(c <= 0.04045, c / 12.92, np.power(np.clip((c + 0.055) / 1.055, 0.0, None), 2.4))


def _linear_to_srgb(c: np.ndarray) -> np.ndarray:
    c = np.clip(c, 0.0, 1.0)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1.0 / 2.4) - 0.055)


def _srgb_to_oklab(rgb: np.ndarray) -> np.ndarray:
    lin = _srgb_to_linear(rgb)
    r, g, b = lin[..., 0], lin[..., 1], lin[..., 2]
    l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b
    m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b
    s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b
    l_, m_, s_ = np.cbrt(np.clip(l, 0.0, None)), np.cbrt(np.clip(m, 0.0, None)), np.cbrt(np.clip(s, 0.0, None))
    L = 0.2104542553 * l_ + 0.7936177850 * m_ - 0.0040720468 * s_
    a = 1.9779984951 * l_ - 2.4285922050 * m_ + 0.4505937099 * s_
    b_ = 0.0259040371 * l_ + 0.7827717662 * m_ - 0.8086757660 * s_
    return np.stack([L, a, b_], axis=-1)


def _oklab_to_srgb(lab: np.ndarray) -> np.ndarray:
    L, a, b = lab[..., 0], lab[..., 1], lab[..., 2]
    l_ = L + 0.3963377774 * a + 0.2158037573 * b
    m_ = L - 0.1055613458 * a - 0.0638541728 * b
    s_ = L - 0.0894841775 * a - 1.2914855480 * b
    l, m, s = l_ * l_ * l_, m_ * m_ * m_, s_ * s_ * s_
    r = +4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s
    g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s
    b_ = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s
    return _linear_to_srgb(np.stack([r, g, b_], axis=-1))


def _rasterize_mesh_uv_mask(
    mesh: ExtractedMesh | None,
    width: int,
    height: int,
    dilate_px: int = 6,
) -> np.ndarray | None:
    if mesh is None or mesh.uv0 is None or len(mesh.uv0) == 0 or not mesh.submeshes:
        return None
    mask_img = Image.new("L", (width, height), 0)
    draw = ImageDraw.Draw(mask_img)
    uv = mesh.uv0
    for sm in mesh.submeshes:
        for i0, i1, i2 in sm.indices.reshape(-1, 3):
            u0, v0 = float(uv[i0, 0]) % 1.0, float(uv[i0, 1]) % 1.0
            u1, v1 = float(uv[i1, 0]) % 1.0, float(uv[i1, 1]) % 1.0
            u2, v2 = float(uv[i2, 0]) % 1.0, float(uv[i2, 1]) % 1.0
            if max(abs(u0 - u1), abs(u1 - u2), abs(u0 - u2)) > 0.45:
                continue
            if max(abs(v0 - v1), abs(v1 - v2), abs(v0 - v2)) > 0.45:
                continue
            draw.polygon(
                [(u0 * width, (1.0 - v0) * height), (u1 * width, (1.0 - v1) * height), (u2 * width, (1.0 - v2) * height)],
                fill=255,
            )
    if dilate_px > 0:
        mask_img = mask_img.filter(ImageFilter.MaxFilter(size=min(dilate_px * 2 + 1, 15)))
    m = np.asarray(mask_img, dtype=np.uint8) > 127
    return m if int(m.sum()) >= 50 else None


def _rasterize_hair_spatial_maps(
    mesh: ExtractedMesh | None,
    width: int,
    height: int,
) -> tuple[np.ndarray | None, np.ndarray | None]:
    if mesh is None or mesh.uv0 is None or len(mesh.uv0) == 0 or not mesh.submeshes:
        return None, None
    sw, sh = 256, 256
    x_img = Image.new("L", (sw, sh), 128)
    ty_img = Image.new("L", (sw, sh), 128)
    x_draw = ImageDraw.Draw(x_img)
    ty_draw = ImageDraw.Draw(ty_img)

    v = mesh.positions_unity.astype(np.float64)
    uv = mesh.uv0
    y_max = float(np.percentile(v[:, 1], 98.0))
    y_min = float(np.percentile(v[:, 1], 2.0))
    y_span = max(y_max - y_min, 0.08)

    for sm in mesh.submeshes:
        for i0, i1, i2 in sm.indices.reshape(-1, 3):
            u0, v0 = float(uv[i0, 0]) % 1.0, float(uv[i0, 1]) % 1.0
            u1, v1 = float(uv[i1, 0]) % 1.0, float(uv[i1, 1]) % 1.0
            u2, v2 = float(uv[i2, 0]) % 1.0, float(uv[i2, 1]) % 1.0
            if max(abs(u0 - u1), abs(u1 - u2), abs(u0 - u2)) > 0.45:
                continue
            if max(abs(v0 - v1), abs(v1 - v2), abs(v0 - v2)) > 0.45:
                continue
            xm = float(v[i0, 0] + v[i1, 0] + v[i2, 0]) / 3.0
            ym = float(v[i0, 1] + v[i1, 1] + v[i2, 1]) / 3.0
            x_byte = int(np.clip((xm / 0.15 * 0.5 + 0.5) * 255.0, 0, 255))
            ty_byte = int(round(float(np.clip((y_max - ym) / y_span, 0.0, 1.0)) * 255.0))
            pts = [(u0 * sw, (1.0 - v0) * sh), (u1 * sw, (1.0 - v1) * sh), (u2 * sw, (1.0 - v2) * sh)]
            x_draw.polygon(pts, fill=x_byte)
            ty_draw.polygon(pts, fill=ty_byte)

    x_img = x_img.filter(ImageFilter.GaussianBlur(radius=1.5)).resize((width, height), Image.Resampling.BILINEAR)
    ty_img = ty_img.filter(ImageFilter.GaussianBlur(radius=1.8)).resize((width, height), Image.Resampling.BILINEAR)
    x_map = (np.asarray(x_img, dtype=np.float64) / 255.0 - 0.5) * 0.30
    ty_map = np.asarray(ty_img, dtype=np.float64) / 255.0
    return x_map, ty_map


def _extract_hair_region_mask(arr: np.ndarray, hair_mesh: ExtractedMesh | None = None) -> tuple[np.ndarray, np.ndarray]:
    h, w, _ = arr.shape
    alpha_ok = arr[..., 3] > 20
    rgb_sum = arr[..., 0].astype(np.int32) + arr[..., 1].astype(np.int32) + arr[..., 2].astype(np.int32)
    not_empty = rgb_sum > 12

    uv_exact = _rasterize_mesh_uv_mask(hair_mesh, w, h, dilate_px=0)
    uv_dilated = _rasterize_mesh_uv_mask(hair_mesh, w, h, dilate_px=6)
    if uv_exact is not None and uv_dilated is not None:
        return (uv_exact & alpha_ok & not_empty), uv_dilated

    fallback = np.zeros((h, w), dtype=bool)
    fallback[:, w // 2 :] = True
    return (fallback & alpha_ok & not_empty), fallback


def _compute_oklab_anchors(lab_pixels: np.ndarray) -> dict[str, np.ndarray]:
    L = lab_pixels[:, 0]
    hist, edges = np.histogram(L, bins=64, range=(0.0, 1.0))
    kernel = np.array([1.0, 2.0, 3.0, 2.0, 1.0], dtype=np.float64)
    smooth = np.convolve(hist.astype(np.float64), kernel, mode="same")
    peak_idx = int(np.argmax(smooth[4:62])) + 4
    base_L_est = float(0.5 * (edges[peak_idx] + edges[peak_idx + 1]))

    band = np.abs(L - base_L_est) <= 0.045
    if int(band.sum()) < 40:
        band = np.ones(len(L), dtype=bool)
    base_lab = np.median(lab_pixels[band], axis=0)

    dark_mask = L <= np.percentile(L, 12.0)
    hi_mask = L >= np.percentile(L, 90.0)
    dark_lab = np.median(lab_pixels[dark_mask], axis=0) if int(dark_mask.sum()) >= 10 else base_lab.copy()
    hi_lab = np.median(lab_pixels[hi_mask], axis=0) if int(hi_mask.sum()) >= 10 else base_lab.copy()

    dark_lab[0] = min(dark_lab[0], base_lab[0] - 0.015)
    hi_lab[0] = max(hi_lab[0], base_lab[0] + 0.015)
    return {"dark": dark_lab, "base": base_lab, "hi": hi_lab}


def _analyze_spatial_profile(
    lab_all: np.ndarray,
    sample_mask: np.ndarray,
    hair_mesh: ExtractedMesh | None,
    x_map: np.ndarray | None,
    ty_map: np.ndarray | None,
) -> dict[str, Any]:
    global_anc = _compute_oklab_anchors(lab_all[sample_mask])
    info: dict[str, Any] = {
        "global": global_anc,
        "isSplitLR": False,
        "negX": global_anc,
        "posX": global_anc,
        "isGradientY": False,
        "bandCenters": np.array([0.08, 0.30, 0.52, 0.74, 0.92], dtype=np.float64),
        "bandDeltas": np.zeros((5, 3), dtype=np.float64),
        "bandBaseL": np.full((5,), global_anc["base"][0], dtype=np.float64),
    }

    if hair_mesh is not None and len(hair_mesh.positions_unity) > 30:
        h, w, _ = lab_all.shape
        v = hair_mesh.positions_unity
        uv = hair_mesh.uv0
        px = np.clip((uv[:, 0] % 1.0) * w, 0, w - 1).astype(np.int32)
        py = np.clip((1.0 - (uv[:, 1] % 1.0)) * h, 0, h - 1).astype(np.int32)
        v_lab = lab_all[py, px]
        vn_mask = v[:, 0] < -0.015
        vp_mask = v[:, 0] > 0.015
        if int(vn_mask.sum()) >= 30 and int(vp_mask.sum()) >= 30:
            anc_n = _compute_oklab_anchors(v_lab[vn_mask])
            anc_p = _compute_oklab_anchors(v_lab[vp_mask])
            if float(np.linalg.norm(anc_n["base"] - anc_p["base"])) > 0.14:
                info["isSplitLR"] = True
                info["negX"] = anc_n
                info["posX"] = anc_p

    if x_map is None or ty_map is None:
        return info

    edges = [(0.0, 0.22), (0.20, 0.42), (0.40, 0.64), (0.62, 0.84), (0.80, 1.01)]
    band_medians = np.zeros((5, 3), dtype=np.float64)
    for k, (lo, hi) in enumerate(edges):
        bm = sample_mask & (ty_map >= lo) & (ty_map < hi)
        if int(bm.sum()) >= 80:
            band_medians[k] = _compute_oklab_anchors(lab_all[bm])["base"]
        else:
            band_medians[k] = global_anc["base"]
    de_y = float(np.linalg.norm(band_medians[0] - band_medians[4]))
    chroma_de_y = float(np.hypot(band_medians[0, 1] - band_medians[4, 1], band_medians[0, 2] - band_medians[4, 2]))
    info["bandBaseL"] = band_medians[:, 0]
    if (de_y > 0.065 or chroma_de_y > 0.032) and not info["isSplitLR"]:
        info["isGradientY"] = True
        deltas = band_medians - global_anc["base"][None, :]
        deltas[:, 0] = np.clip(deltas[:, 0], -0.14, 0.11)
        info["bandDeltas"] = deltas

    return info


def _cleanup_acc_contact_shadow(
    arr: np.ndarray,
    hair_mesh: ExtractedMesh,
    acc_mesh: ExtractedMesh | None,
    base_L: float,
) -> tuple[np.ndarray, int]:
    if acc_mesh is None or len(acc_mesh.positions_unity) == 0:
        return arr, 0
    hv = hair_mesh.positions_unity.astype(np.float64)
    av = acc_mesh.positions_unity.astype(np.float64)
    min_d = np.full((len(hv),), 99.0, dtype=np.float64)
    for start in range(0, len(hv), 256):
        chunk = hv[start : start + 256]
        d2 = np.sum((chunk[:, None, :] - av[None, :, :]) ** 2, axis=2)
        min_d[start : start + 256] = np.sqrt(np.min(d2, axis=1))
    contact_v = min_d < 0.0085
    n_contact = int(contact_v.sum())
    if n_contact == 0:
        return arr, 0

    h, w, _ = arr.shape
    uv = hair_mesh.uv0
    c_img = Image.new("L", (w, h), 0)
    cdraw = ImageDraw.Draw(c_img)
    for sm in hair_mesh.submeshes:
        for i0, i1, i2 in sm.indices.reshape(-1, 3):
            if not (contact_v[i0] or contact_v[i1] or contact_v[i2]):
                continue
            u0, v0 = float(uv[i0, 0]) % 1.0, float(uv[i0, 1]) % 1.0
            u1, v1 = float(uv[i1, 0]) % 1.0, float(uv[i1, 1]) % 1.0
            u2, v2 = float(uv[i2, 0]) % 1.0, float(uv[i2, 1]) % 1.0
            if max(abs(u0 - u1), abs(u1 - u2), abs(u0 - u2)) > 0.45:
                continue
            cdraw.polygon([(u0 * w, (1.0 - v0) * h), (u1 * w, (1.0 - v1) * h), (u2 * w, (1.0 - v2) * h)], fill=255)
    c_img = c_img.filter(ImageFilter.GaussianBlur(radius=4.0))
    c_mask = np.asarray(c_img, dtype=np.float64) / 255.0

    rgb = arr[:, :, :3].astype(np.float64) / 255.0
    lab = _srgb_to_oklab(rgb)
    dark_deficit = np.clip((base_L - 0.10) - lab[..., 0], 0.0, 0.25)
    lab[..., 0] = np.clip(lab[..., 0] + dark_deficit * c_mask * 0.72, 0.02, 0.99)
    out = arr.copy()
    out[:, :, :3] = np.clip(_oklab_to_srgb(lab) * 255.0 + 0.5, 0.0, 255.0).astype(np.uint8)
    return out, n_contact


def dye_hair_texture_oklab(
    src_img: Image.Image,
    tgt_img: Image.Image,
    *,
    src_hair_mesh: ExtractedMesh | None = None,
    tgt_hair_mesh: ExtractedMesh | None = None,
    src_acc_mesh: ExtractedMesh | None = None,
    force_target_side: str | None = None,  # None | "negX" | "posX"
    strength: float = 1.0,
    spatial_weight: float = 1.0,
    hue_shift_deg: float = 0.0,
    sat_scale: float = 1.0,
    light_shift: float = 0.0,
) -> tuple[Image.Image, dict[str, Any]]:
    src_arr = np.asarray(src_img.convert("RGBA"), dtype=np.uint8)
    tgt_arr = np.asarray(tgt_img.convert("RGBA"), dtype=np.uint8)
    h, w, _ = src_arr.shape
    th, tw, _ = tgt_arr.shape

    src_sample_mask, src_apply_mask = _extract_hair_region_mask(src_arr, src_hair_mesh)
    tgt_sample_mask, _ = _extract_hair_region_mask(tgt_arr, tgt_hair_mesh)
    if int(src_sample_mask.sum()) < 50 or int(tgt_sample_mask.sum()) < 50:
        return src_img.copy(), {
            "sourceHex": "#888888",
            "targetHex": "#888888",
            "resultHex": "#888888",
            "modeLabel": "fallback",
            "targetSplitLR": False,
            "targetGradientY": False,
            "accContactVerts": 0,
        }

    src_x_map, src_ty_map = _rasterize_hair_spatial_maps(src_hair_mesh, w, h)
    tgt_x_map, tgt_ty_map = _rasterize_hair_spatial_maps(tgt_hair_mesh, tw, th)

    src_lab_all = _srgb_to_oklab(src_arr[:, :, :3].astype(np.float64) / 255.0)
    tgt_lab_all = _srgb_to_oklab(tgt_arr[:, :, :3].astype(np.float64) / 255.0)

    prof_s = _analyze_spatial_profile(src_lab_all, src_sample_mask, src_hair_mesh, src_x_map, src_ty_map)
    prof_t = _analyze_spatial_profile(tgt_lab_all, tgt_sample_mask, tgt_hair_mesh, tgt_x_map, tgt_ty_map)

    acc_contact_verts = 0
    if src_acc_mesh is not None and src_hair_mesh is not None:
        src_arr, acc_contact_verts = _cleanup_acc_contact_shadow(
            src_arr, src_hair_mesh, src_acc_mesh, float(prof_s["global"]["base"][0])
        )
        src_lab_all = _srgb_to_oklab(src_arr[:, :, :3].astype(np.float64) / 255.0)

    apply_lab = src_lab_all[src_apply_mask]
    L, a, b = apply_lab[..., 0], apply_lab[..., 1], apply_lab[..., 2]

    if prof_s["isSplitLR"] and src_x_map is not None:
        wx_s = _smoothstep(-0.012, 0.012, src_x_map[src_apply_mask])
        s_dark = prof_s["negX"]["dark"][None, :] * (1.0 - wx_s[:, None]) + prof_s["posX"]["dark"][None, :] * wx_s[:, None]
        s_base = prof_s["negX"]["base"][None, :] * (1.0 - wx_s[:, None]) + prof_s["posX"]["base"][None, :] * wx_s[:, None]
        s_hi = prof_s["negX"]["hi"][None, :] * (1.0 - wx_s[:, None]) + prof_s["posX"]["hi"][None, :] * wx_s[:, None]
    else:
        s_dark = np.broadcast_to(prof_s["global"]["dark"], apply_lab.shape).copy()
        s_base = np.broadcast_to(prof_s["global"]["base"], apply_lab.shape).copy()
        s_hi = np.broadcast_to(prof_s["global"]["hi"], apply_lab.shape).copy()
        if prof_s["isGradientY"] and src_ty_map is not None and not prof_t["isGradientY"]:
            ty_s = src_ty_map[src_apply_mask]
            s_band_L = np.interp(ty_s, prof_s["bandCenters"], prof_s["bandBaseL"])
            delta_sL = np.clip(s_band_L - prof_s["global"]["base"][0], -0.10, 0.10) * 0.65
            s_base[:, 0] = np.clip(s_base[:, 0] + delta_sL, 0.08, 0.94)

    sp = float(np.clip(spatial_weight, 0.0, 1.5))
    if force_target_side in ("negX", "posX") and prof_t["isSplitLR"] and sp > 0.01:
        side_anc = prof_t[force_target_side]
        k_sp = min(1.0, sp)
        t_dark = np.broadcast_to(prof_t["global"]["dark"] * (1.0 - k_sp) + side_anc["dark"] * k_sp, apply_lab.shape).copy()
        t_base = np.broadcast_to(prof_t["global"]["base"] * (1.0 - k_sp) + side_anc["base"] * k_sp, apply_lab.shape).copy()
        t_hi = np.broadcast_to(prof_t["global"]["hi"] * (1.0 - k_sp) + side_anc["hi"] * k_sp, apply_lab.shape).copy()
    elif prof_t["isSplitLR"] and src_x_map is not None and sp > 0.01:
        wx_t = _smoothstep(-0.012, 0.012, src_x_map[src_apply_mask])
        t_dark_sp = prof_t["negX"]["dark"][None, :] * (1.0 - wx_t[:, None]) + prof_t["posX"]["dark"][None, :] * wx_t[:, None]
        t_base_sp = prof_t["negX"]["base"][None, :] * (1.0 - wx_t[:, None]) + prof_t["posX"]["base"][None, :] * wx_t[:, None]
        t_hi_sp = prof_t["negX"]["hi"][None, :] * (1.0 - wx_t[:, None]) + prof_t["posX"]["hi"][None, :] * wx_t[:, None]
        k_sp = min(1.0, sp)
        t_dark = prof_t["global"]["dark"][None, :] * (1.0 - k_sp) + t_dark_sp * k_sp
        t_base = prof_t["global"]["base"][None, :] * (1.0 - k_sp) + t_base_sp * k_sp
        t_hi = prof_t["global"]["hi"][None, :] * (1.0 - k_sp) + t_hi_sp * k_sp
    else:
        t_dark = np.broadcast_to(prof_t["global"]["dark"], apply_lab.shape).copy()
        t_base = np.broadcast_to(prof_t["global"]["base"], apply_lab.shape).copy()
        t_hi = np.broadcast_to(prof_t["global"]["hi"], apply_lab.shape).copy()

    if prof_t["isGradientY"] and src_ty_map is not None and sp > 0.01:
        ty_a = src_ty_map[src_apply_mask]
        dL = np.interp(ty_a, prof_t["bandCenters"], prof_t["bandDeltas"][:, 0]) * sp
        da = np.interp(ty_a, prof_t["bandCenters"], prof_t["bandDeltas"][:, 1]) * sp
        db = np.interp(ty_a, prof_t["bandCenters"], prof_t["bandDeltas"][:, 2]) * sp
        grad_shift = np.stack([dL, da, db], axis=-1)
        t_base = t_base + grad_shift
        t_dark = t_dark + grad_shift * np.array([0.80, 0.90, 0.90])[None, :]
        t_hi = t_hi + grad_shift * np.array([0.55, 0.70, 0.70])[None, :]

    Ls_d, Ls_b, Ls_h = s_dark[:, 0], s_base[:, 0], s_hi[:, 0]
    Lt_d, Lt_b, Lt_h = t_dark[:, 0], t_base[:, 0], t_hi[:, 0]

    t_lo = np.clip((L - Ls_b) / np.maximum(Ls_b - Ls_d, 0.04), -1.6, 0.0)
    t_hi_c = np.clip((L - Ls_b) / np.maximum(Ls_h - Ls_b, 0.04), 0.0, 1.5)

    new_L = np.where(
        L <= Ls_b,
        Lt_b + t_lo * np.maximum(Lt_b - Lt_d, 0.015),
        Lt_b + t_hi_c * np.maximum(Lt_h - Lt_b, 0.015),
    )

    w_d = np.clip(-t_lo, 0.0, 1.0)
    w_h = np.clip(t_hi_c, 0.0, 1.0)
    ref_a = np.where(L <= Ls_b, t_base[:, 1] + w_d * (t_dark[:, 1] - t_base[:, 1]), t_base[:, 1] + w_h * (t_hi[:, 1] - t_base[:, 1]))
    ref_b = np.where(L <= Ls_b, t_base[:, 2] + w_d * (t_dark[:, 2] - t_base[:, 2]), t_base[:, 2] + w_h * (t_hi[:, 2] - t_base[:, 2]))

    src_chroma = float(np.hypot(prof_s["global"]["base"][1], prof_s["global"]["base"][2]))
    tgt_chroma = float(np.hypot(prof_t["global"]["base"][1], prof_t["global"]["base"][2]))
    res_scale = min(0.16, 0.16 * (tgt_chroma + 0.015) / (src_chroma + 0.04))
    src_ref_a = np.where(L <= Ls_b, s_base[:, 1] + w_d * (s_dark[:, 1] - s_base[:, 1]), s_base[:, 1] + w_h * (s_hi[:, 1] - s_base[:, 1]))
    src_ref_b = np.where(L <= Ls_b, s_base[:, 2] + w_d * (s_dark[:, 2] - s_base[:, 2]), s_base[:, 2] + w_h * (s_hi[:, 2] - s_base[:, 2]))

    new_a = ref_a + (a - src_ref_a) * res_scale
    new_b = ref_b + (b - src_ref_b) * res_scale

    if abs(hue_shift_deg) > 1e-4:
        rad = math.radians(hue_shift_deg)
        ca, sa = math.cos(rad), math.sin(rad)
        new_a, new_b = new_a * ca - new_b * sa, new_a * sa + new_b * ca
    if abs(sat_scale - 1.0) > 1e-4:
        new_a *= sat_scale
        new_b *= sat_scale
    if abs(light_shift) > 1e-4:
        new_L += light_shift

    new_L = np.clip(new_L, 0.02, 0.99)
    dyed_lab = np.stack([new_L, new_a, new_b], axis=-1)
    if strength < 0.999:
        k = float(np.clip(strength, 0.0, 1.0))
        dyed_lab = apply_lab * (1.0 - k) + dyed_lab * k

    dyed_rgb = np.clip(_oklab_to_srgb(dyed_lab) * 255.0 + 0.5, 0.0, 255.0).astype(np.uint8)
    out_arr = src_arr.copy()
    out_arr[src_apply_mask, :3] = dyed_rgb

    def lab_to_hex(lab1: np.ndarray) -> str:
        rgb1 = np.clip(_oklab_to_srgb(lab1.reshape(1, 3))[0] * 255.0 + 0.5, 0, 255).astype(int)
        return f"#{rgb1[0]:02x}{rgb1[1]:02x}{rgb1[2]:02x}"

    result_pix = _srgb_to_oklab(out_arr[src_sample_mask][:, :3].astype(np.float64) / 255.0)
    anc_r = _compute_oklab_anchors(result_pix)

    mode_tags = []
    if prof_t["isSplitLR"]:
        mode_tags.append("目标左右拼色")
    elif prof_t["isGradientY"]:
        mode_tags.append("发根→发尾渐变")
    else:
        mode_tags.append("三区 OKLab")
    if prof_s["isSplitLR"]:
        mode_tags.append("双色源归一化")

    swatches = {
        "sourceHex": lab_to_hex(prof_s["global"]["base"]),
        "targetHex": lab_to_hex(prof_t["global"]["base"]),
        "resultHex": lab_to_hex(anc_r["base"]),
        "modeLabel": " + ".join(mode_tags),
        "targetSplitLR": bool(prof_t["isSplitLR"]),
        "targetGradientY": bool(prof_t["isGradientY"]),
        "sourceSplitLR": bool(prof_s["isSplitLR"]),
        "accContactVerts": acc_contact_verts,
    }
    return Image.fromarray(out_arr, mode="RGBA"), swatches


# ---------------------------------------------------------------------------
# 总控处理器：产出 WebGL Swapped Bundles + SHFD Delta + 可选 Split PNG
# ---------------------------------------------------------------------------

class HairSwapProcessor:
    def __init__(
        self,
        assets: OfficialAssetManager,
        catalog: CostumeCatalog,
        cache_dir: Path,
    ) -> None:
        self.assets = assets
        self.catalog = catalog
        self.cache_dir = cache_dir
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self._face_cache = _LRUCache(max_items=32)
        self._locks_guard = threading.Lock()
        self._locks: dict[str, threading.Lock] = {}

    def _lock_for(self, key: str) -> threading.Lock:
        with self._locks_guard:
            lk = self._locks.get(key)
            if lk is None:
                lk = threading.Lock()
                self._locks[key] = lk
            return lk

    def _load_face_model(self, bundle_name: str) -> tuple[bytes, ParsedFaceModel]:
        raw, _ref = self.assets.source.load_unityfs_bytes(bundle_name)
        ver, _ahash = self.assets._asset_version_key()
        key = f"{ver}|{bundle_name}"
        parsed = self._face_cache.get(key)
        if parsed is None:
            parsed = parse_unityfs_face_model(bundle_name, raw)
            self._face_cache.put(key, parsed)
        return raw, parsed

    @staticmethod
    def _find_tex_name(tex_dict: dict[str, Image.Image], preferred: str | None, suffix: str) -> str | None:
        if preferred and preferred in tex_dict:
            return preferred
        for nm in tex_dict:
            if nm.lower().endswith(suffix.lower()):
                return nm
        return None

    def _write_cached_blob(self, subdir: str, content: bytes, ext: str) -> tuple[str, Path]:
        digest = hashlib.sha1(content).hexdigest()[:20]
        folder = self.cache_dir / subdir
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / f"{digest}.{ext}"
        if not path.is_file():
            tmp = path.with_name(f"{path.name}.{os.getpid()}.{threading.get_ident()}.tmp")
            tmp.write_bytes(content)
            tmp.replace(path)
        return digest, path

    def get_artifact_path(self, kind: str, artifact_id: str) -> Path | None:
        clean = artifact_id.strip()
        if not clean or len(clean) > 40 or any(c not in "0123456789abcdef" for c in clean.lower()):
            return None
        ext_map = {"bundle": "bundle", "delta": "bin", "tex": "png"}
        ext = ext_map.get(kind)
        if not ext:
            return None
        p = self.cache_dir / kind / f"{clean}.{ext}"
        return p if p.is_file() else None

    def resolve_donor_face_bundle(
        self,
        donor_cid: int,
        donor_unit: str = "",
        donor_hair_id: int = 0,
        donor_head_id: int = 0,
    ) -> dict[str, Any]:
        ch = self.catalog.characters.get(int(donor_cid))
        if ch is None:
            raise ValueError(f"未知来源角色 ID: {donor_cid}")
        unit = donor_unit or str(ch.get("unit") or "")
        listed = self.catalog.list_costumes(int(donor_cid), unit)
        defaults = listed.get("defaultOutfit") or {}
        body_parts = listed.get("parts", {}).get("body") or []
        hair_parts = listed.get("parts", {}).get("hair") or []
        body_id = int(defaults.get("bodyCostume3dId") or (body_parts[0]["id"] if body_parts else 0))
        hair_id = int(donor_hair_id) if int(donor_hair_id or 0) > 0 else int(
            defaults.get("hairCostume3dId") or (hair_parts[0]["id"] if hair_parts else 0)
        )
        head_id = int(donor_head_id or 0)
        resolved = self.catalog.resolve_outfit(int(donor_cid), unit, body_id, hair_id, head_id)
        using_dedicated_head = head_id > 0 and resolved.get("headType") == "head_and_hair"
        return {
            "characterId": int(donor_cid),
            "characterName": resolved["characterName"],
            "unit": resolved["unit"],
            "bodyGroup": resolved["bodyGroup"],
            "hairCostume3dId": hair_id,
            "headCostume3dId": head_id if using_dedicated_head else 0,
            "usingDedicatedHead": using_dedicated_head,
            "faceBundle": resolved["bundles"]["face"],
            "faceId": resolved["faceId"],
        }

    def prepare_hair_swap(
        self,
        *,
        target_resolved: dict[str, Any],
        donor_cid: int,
        donor_unit: str = "",
        donor_hair_id: int = 0,
        donor_head_id: int = 0,
        dye_enabled: bool = True,
        strip_donor_acc: bool = True,
        forehead_mode: str = "rebake",
        margin_mm: float = 1.8,
        eye_align_weight: float = 0.75,
        spatial_weight: float = 1.0,
        hue_shift_deg: float = 0.0,
        sat_scale: float = 1.0,
        light_shift: float = 0.0,
        stamp_unity_version: bool = False,
    ) -> dict[str, Any]:
        t0 = time.time()
        target_cid = int(target_resolved.get("characterId") or 0)
        target_ch = self.catalog.characters.get(target_cid) or {}
        donor_ch = self.catalog.characters.get(int(donor_cid))
        if donor_ch is None:
            raise ValueError(f"未知来源角色 ID: {donor_cid}")
        target_group = str(target_resolved.get("bodyGroup") or body_group_for_figure(str(target_ch.get("figure") or "ladies")))
        donor_group = body_group_for_figure(str(donor_ch.get("figure") or "ladies"))
        if target_group != donor_group:
            raise ValueError("跨角色发型移植仅支持同性形体角色（女→女 / 男→男）")

        donor_info = self.resolve_donor_face_bundle(donor_cid, donor_unit, donor_hair_id, donor_head_id)
        # 显式选择来源发型的专有头饰（head_and_hair）时，必须保留该整头包自带的 Acc 网格
        effective_strip_acc = False if donor_info.get("usingDedicatedHead") else bool(strip_donor_acc)
        face_b_bundle = str(target_resolved["bundles"]["face"] or "")
        face_a_bundle = str(donor_info["faceBundle"] or "")
        if not face_b_bundle or not face_a_bundle:
            raise ValueError("缺少目标或来源 face bundle 路径")

        forehead_mode_clean = forehead_mode if forehead_mode in ("rebake", "clean", "raw") else "rebake"
        skin_colors = target_resolved.get("skinColors") or ["#FEF6EC", "#E4C5CC", "#CC98A3"]
        skin_shadow_hex = str(skin_colors[1] if len(skin_colors) > 1 else "#E4C5CC")

        ver, _ahash = self.assets._asset_version_key()
        spec_dict = {
            "v": PROCESSOR_VERSION,
            "ver": ver,
            "stamp": int(stamp_unity_version),
            "faceB": face_b_bundle,
            "faceA": face_a_bundle,
            "dye": bool(dye_enabled),
            "stripAcc": bool(effective_strip_acc),
            "fh": forehead_mode_clean,
            "skinShadow": skin_shadow_hex,
            "marginMm": round(float(margin_mm), 3),
            "eyeAlign": round(float(eye_align_weight), 3),
            "spatial": round(float(spatial_weight), 3),
            "hue": round(float(hue_shift_deg), 2),
            "sat": round(float(sat_scale), 3),
            "light": round(float(light_shift), 3),
        }
        job_hash = hashlib.sha1(json.dumps(spec_dict, sort_keys=True).encode("utf-8")).hexdigest()[:24]
        meta_path = self.cache_dir / "jobs" / f"{job_hash}.json"

        with self._lock_for(job_hash):
            if meta_path.is_file():
                try:
                    cached_meta = json.loads(meta_path.read_text(encoding="utf-8"))
                    # 验证所有引用产物均在磁盘上
                    ok = True
                    for kind_k, url_k in (
                        ("bundle", "donorHairId"),
                        ("bundle", "faceId"),
                        ("delta", "fitDeltaId"),
                        ("tex", "posXMainId"),
                        ("tex", "posXShadowId"),
                    ):
                        aid = cached_meta.get("artifactIds", {}).get(url_k)
                        if aid and self.get_artifact_path(kind_k, aid) is None:
                            ok = False
                            break
                    if ok:
                        cached_meta["cached"] = True
                        return cached_meta
                except Exception:
                    pass

            face_b_raw, face_b_model = self._load_face_model(face_b_bundle)
            face_a_raw, face_a_model = self._load_face_model(face_a_bundle)

            face_b_mesh = face_b_model.meshes.get("Face")
            hair_b_mesh = face_b_model.meshes.get("Hair")
            face_a_mesh = face_a_model.meshes.get("Face")
            hair_a_mesh = face_a_model.meshes.get("Hair")
            acc_a_mesh = face_a_model.meshes.get("Acc") if effective_strip_acc else None

            if face_b_mesh is None or face_a_mesh is None or hair_a_mesh is None:
                raise RuntimeError(
                    f"模型缺少关键网格: faceB={face_b_mesh is not None}, faceA={face_a_mesh is not None}, hairA={hair_a_mesh is not None}"
                )

            # 1) 3D 颅骨 + 眼位贴合位移场
            fit_res = compute_hair_fit_delta(
                hair_a_mesh,
                face_a_mesh,
                face_b_mesh,
                margin_mm=float(margin_mm),
                eye_align_weight=float(eye_align_weight),
            )
            fitted_pts = fit_res["fittedPositionsUnity"]
            delta_id, _ = self._write_cached_blob("delta", fit_res["deltaBytes"], "bin")

            # 2) 供体 Hair 染发（直接覆写进供体 WebGL bundle，同时检测是否需要双半区 PosX PNG）
            donor_tex_overrides: dict[str, Image.Image] = {}
            swatches: dict[str, Any] = {
                "sourceHex": "#888888",
                "targetHex": "#888888",
                "resultHex": "#888888",
                "modeLabel": "保持来源原发色",
                "targetSplitLR": False,
                "targetGradientY": False,
                "accContactVerts": 0,
            }
            pos_x_main_id = ""
            pos_x_shadow_id = ""

            if dye_enabled and hair_b_mesh is not None:
                a_sm = hair_a_mesh.submeshes[0] if hair_a_mesh.submeshes else None
                b_sm = hair_b_mesh.submeshes[0] if hair_b_mesh.submeshes else None
                a_main_name = self._find_tex_name(face_a_model.textures, a_sm.tex_main if a_sm else None, "_C")
                a_shad_name = self._find_tex_name(face_a_model.textures, a_sm.tex_shadow if a_sm else None, "_S")
                b_main_name = self._find_tex_name(face_b_model.textures, b_sm.tex_main if b_sm else None, "_C")
                b_shad_name = self._find_tex_name(face_b_model.textures, b_sm.tex_shadow if b_sm else None, "_S")

                if a_main_name and b_main_name:
                    dyed_main, swatches = dye_hair_texture_oklab(
                        face_a_model.textures[a_main_name],
                        face_b_model.textures[b_main_name],
                        src_hair_mesh=hair_a_mesh,
                        tgt_hair_mesh=hair_b_mesh,
                        src_acc_mesh=acc_a_mesh,
                        strength=1.0,
                        spatial_weight=float(spatial_weight),
                        hue_shift_deg=float(hue_shift_deg),
                        sat_scale=float(sat_scale),
                        light_shift=float(light_shift),
                    )
                    if swatches.get("targetSplitLR") and float(spatial_weight) > 0.05:
                        # 严格分半染色：bundle 内贴图存 x<0 半区，额外输出 PosX PNG 存 x>=0 半区
                        dyed_neg, _ = dye_hair_texture_oklab(
                            face_a_model.textures[a_main_name],
                            face_b_model.textures[b_main_name],
                            src_hair_mesh=hair_a_mesh,
                            tgt_hair_mesh=hair_b_mesh,
                            src_acc_mesh=acc_a_mesh,
                            force_target_side="negX",
                            strength=1.0,
                            spatial_weight=float(spatial_weight),
                            hue_shift_deg=float(hue_shift_deg),
                            sat_scale=float(sat_scale),
                            light_shift=float(light_shift),
                        )
                        dyed_pos, _ = dye_hair_texture_oklab(
                            face_a_model.textures[a_main_name],
                            face_b_model.textures[b_main_name],
                            src_hair_mesh=hair_a_mesh,
                            tgt_hair_mesh=hair_b_mesh,
                            src_acc_mesh=acc_a_mesh,
                            force_target_side="posX",
                            strength=1.0,
                            spatial_weight=float(spatial_weight),
                            hue_shift_deg=float(hue_shift_deg),
                            sat_scale=float(sat_scale),
                            light_shift=float(light_shift),
                        )
                        donor_tex_overrides[a_main_name] = dyed_neg
                        buf = io.BytesIO()
                        dyed_pos.save(buf, format="PNG", compress_level=3)
                        pos_x_main_id, _ = self._write_cached_blob("tex", buf.getvalue(), "png")
                    else:
                        donor_tex_overrides[a_main_name] = dyed_main

                if a_shad_name and b_shad_name:
                    if swatches.get("targetSplitLR") and float(spatial_weight) > 0.05:
                        dyed_sn, _ = dye_hair_texture_oklab(
                            face_a_model.textures[a_shad_name],
                            face_b_model.textures[b_shad_name],
                            src_hair_mesh=hair_a_mesh,
                            tgt_hair_mesh=hair_b_mesh,
                            src_acc_mesh=acc_a_mesh,
                            force_target_side="negX",
                            strength=1.0,
                            spatial_weight=float(spatial_weight),
                            hue_shift_deg=float(hue_shift_deg),
                            sat_scale=float(sat_scale),
                            light_shift=float(light_shift),
                        )
                        dyed_sp, _ = dye_hair_texture_oklab(
                            face_a_model.textures[a_shad_name],
                            face_b_model.textures[b_shad_name],
                            src_hair_mesh=hair_a_mesh,
                            tgt_hair_mesh=hair_b_mesh,
                            src_acc_mesh=acc_a_mesh,
                            force_target_side="posX",
                            strength=1.0,
                            spatial_weight=float(spatial_weight),
                            hue_shift_deg=float(hue_shift_deg),
                            sat_scale=float(sat_scale),
                            light_shift=float(light_shift),
                        )
                        donor_tex_overrides[a_shad_name] = dyed_sn
                        buf_s = io.BytesIO()
                        dyed_sp.save(buf_s, format="PNG", compress_level=3)
                        pos_x_shadow_id, _ = self._write_cached_blob("tex", buf_s.getvalue(), "png")
                    else:
                        dyed_s, _ = dye_hair_texture_oklab(
                            face_a_model.textures[a_shad_name],
                            face_b_model.textures[b_shad_name],
                            src_hair_mesh=hair_a_mesh,
                            tgt_hair_mesh=hair_b_mesh,
                            src_acc_mesh=acc_a_mesh,
                            strength=1.0,
                            spatial_weight=float(spatial_weight),
                            hue_shift_deg=float(hue_shift_deg),
                            sat_scale=float(sat_scale),
                            light_shift=float(light_shift),
                        )
                        donor_tex_overrides[a_shad_name] = dyed_s

            # 3) 打包供体 WebGL bundle（写 dyed 贴图 + m_IsReadable=True）
            donor_webgl_bytes, donor_stats = self.assets.convert_unityfs_for_webgl(
                face_a_raw,
                rewrite_assemblies=True,
                stamp_unity_version=stamp_unity_version,
                texture_overrides=donor_tex_overrides or None,
                make_meshes_readable=True,
            )
            donor_bundle_id, _ = self._write_cached_blob("bundle", donor_webgl_bytes, "bundle")

            # 4) 处理目标 Face B 额头阴影并打包目标 Face WebGL bundle
            face_bundle_id = ""
            face_stats: dict[str, object] = {}
            if forehead_mode_clean != "raw":
                face_b_tex_overrides: dict[str, Image.Image] = {}
                fb_skin_sm = next((sm for sm in face_b_mesh.submeshes if sm.material_kind == "face"), None)
                fb_main_name = self._find_tex_name(face_b_model.textures, fb_skin_sm.tex_main if fb_skin_sm else None, "_C")
                fb_shad_name = self._find_tex_name(face_b_model.textures, fb_skin_sm.tex_shadow if fb_skin_sm else None, "_S")
                if fb_main_name:
                    face_b_tex_overrides[fb_main_name] = process_face_forehead_texture(
                        face_b_model.textures[fb_main_name],
                        face_b_mesh,
                        fitted_pts,
                        hair_a_mesh,
                        skin_shadow_hex,
                        mode=forehead_mode_clean,
                    )
                if fb_shad_name:
                    face_b_tex_overrides[fb_shad_name] = process_face_forehead_texture(
                        face_b_model.textures[fb_shad_name],
                        face_b_mesh,
                        fitted_pts,
                        hair_a_mesh,
                        skin_shadow_hex,
                        mode=forehead_mode_clean,
                    )
                if face_b_tex_overrides:
                    face_webgl_bytes, face_stats = self.assets.convert_unityfs_for_webgl(
                        face_b_raw,
                        rewrite_assemblies=True,
                        stamp_unity_version=stamp_unity_version,
                        texture_overrides=face_b_tex_overrides,
                        make_meshes_readable=False,
                    )
                    face_bundle_id, _ = self._write_cached_blob("bundle", face_webgl_bytes, "bundle")

            elapsed_ms = int((time.time() - t0) * 1000)
            result = {
                "enabled": True,
                "cached": False,
                "elapsedMs": elapsed_ms,
                "donor": donor_info,
                "foreheadMode": forehead_mode_clean,
                "dyeEnabled": bool(dye_enabled),
                "stripDonorAcc": bool(effective_strip_acc),
                "metrics": fit_res["metrics"],
                "swatches": swatches,
                "artifactIds": {
                    "donorHairId": donor_bundle_id,
                    "faceId": face_bundle_id,
                    "fitDeltaId": delta_id,
                    "posXMainId": pos_x_main_id,
                    "posXShadowId": pos_x_shadow_id,
                },
                "bundleUrls": {
                    "donorHair": f"/api/hair-swap/bundle/{donor_bundle_id}.bundle",
                    "hairFitDelta": f"/api/hair-swap/delta/{delta_id}.bin",
                    "donorHairPosXMain": f"/api/hair-swap/tex/{pos_x_main_id}.png" if pos_x_main_id else "",
                    "donorHairPosXShadow": f"/api/hair-swap/tex/{pos_x_shadow_id}.png" if pos_x_shadow_id else "",
                    "faceOverride": f"/api/hair-swap/bundle/{face_bundle_id}.bundle" if face_bundle_id else "",
                },
                "stats": {
                    "donor": donor_stats,
                    "face": face_stats,
                },
            }

            meta_path.parent.mkdir(parents=True, exist_ok=True)
            tmp_meta = meta_path.with_name(f"{meta_path.name}.{os.getpid()}.{threading.get_ident()}.tmp")
            tmp_meta.write_text(json.dumps(result, ensure_ascii=False), encoding="utf-8")
            tmp_meta.replace(meta_path)

            print(
                f"[hair-swap] {target_resolved.get('characterName')} <- {donor_info['characterName']} "
                f"(clip {fit_res['metrics']['clipBeforeMaxMm']}->{fit_res['metrics']['clipAfterMaxMm']}mm, "
                f"dye={swatches['modeLabel']}, fh={forehead_mode_clean}, {elapsed_ms}ms)",
                flush=True,
            )
            return result
