#!/usr/bin/env python3
"""读取官方 MasterData JSON，提供角色、服装目录与精确三件套/染色 bundle 路径解析。"""
from __future__ import annotations

import gc
import json
import os
import re
import sys
from pathlib import Path
from typing import Any, NamedTuple

from bundle_converter import OfficialAssetManager


def _intern(val: Any) -> str:
    s = str(val or "")
    return sys.intern(s) if s else ""


class CostumeRec(NamedTuple):
    id: int
    seq: int
    group_id: int
    character_id: int
    part_type: str
    color_id: int
    name: str
    color_name: str
    thumbnail: str
    rarity: str
    cos_type: str


class ModelRec(NamedTuple):
    unit: str
    assetbundle_name: str
    color_assetbundle_name: str
    head_type: str
    part: str
    thumbnail: str

UNIT_LABELS = {
    "piapro": "VIRTUAL SINGER",
    "light_sound": "Leo/need",
    "idol": "MORE MORE JUMP!",
    "street": "Vivid BAD SQUAD",
    "theme_park": "ワンダーランズ×ショウタイム",
    "school_refusal": "25時、ナイトコードで。",
}

# 官方换装间待机动作（character/motion/costume_setting/{slot:02d}_00）：
# 初音ミク（id=21）按 6 个附属组合分别对应 21_00 与 27_00..31_00，其余角色对应各自 id。
MIKU_UNIT_MOTION_SLOTS = {
    "piapro": 21,
    "light_sound": 27,
    "idol": 28,
    "street": 29,
    "theme_park": 30,
    "school_refusal": 31,
}


def body_group_for_figure(figure: str) -> str:
    """按体态性别分组：mens 与 boys（镜音连 id=23）同归 male，ladies 归 female。"""
    return "male" if str(figure or "").strip().lower() in ("mens", "boys") else "female"


class CostumeCatalog:
    def __init__(self, master_dir: Path, assets: OfficialAssetManager) -> None:
        self.master_dir = master_dir
        self.assets = assets
        self.characters: dict[int, dict[str, Any]] = {}
        self.character_units: dict[tuple[int, str], dict[str, Any]] = {}
        self.units_by_character: dict[int, list[str]] = {}
        self.costumes: dict[int, CostumeRec] = {}
        self.models_by_costume_unit: dict[tuple[int, str], ModelRec] = {}
        self.model_fallback_by_costume: dict[int, ModelRec] = {}
        self.model_units_by_char: dict[int, set[str]] = {}
        self.default_hair_by_head_unit: dict[tuple[int, str], int] = {}
        self.default_outfit_by_char_unit: dict[tuple[int, str], dict[str, int]] = {}
        self.own_card_groups_by_char: dict[int, set[int]] = {}
        self.own_card_ids_by_char: dict[int, set[int]] = {}
        self.card_prefix_by_char_group: dict[tuple[int, int], str] = {}
        self.card_prefix_by_costume_id: dict[int, str] = {}
        self.cards: list[dict[str, Any]] = []
        self.reload()

    def _load_json(self, name: str) -> list[dict[str, Any]]:
        path = self.master_dir / name
        if not path.exists():
            return []
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, list) else []

    def reload(self) -> None:
        self.characters = {int(c["id"]): c for c in self._load_json("gameCharacters.json") if "id" in c}

        self.character_units.clear()
        self.units_by_character.clear()
        for row in self._load_json("gameCharacterUnits.json"):
            cid = int(row["gameCharacterId"])
            unit = str(row["unit"])
            self.character_units[(cid, unit)] = row
            self.units_by_character.setdefault(cid, [])
            if unit not in self.units_by_character[cid]:
                self.units_by_character[cid].append(unit)

        self.costumes.clear()
        raw_costumes = self._load_json("costume3ds.json")
        for c in raw_costumes:
            if "id" not in c:
                continue
            cid_val = int(c["id"])
            self.costumes[cid_val] = CostumeRec(
                id=cid_val,
                seq=int(c.get("seq") or cid_val),
                group_id=int(c.get("costume3dGroupId") or 0),
                character_id=int(c.get("characterId") or 0),
                part_type=_intern(c.get("partType")),
                color_id=int(c.get("colorId") or 1),
                name=_intern(c.get("name")),
                color_name=_intern(c.get("colorName")),
                thumbnail=_intern(c.get("assetbundleName")),
                rarity=_intern(c.get("costume3dRarity")),
                cos_type=_intern(c.get("costume3dType")),
            )
        del raw_costumes
        gc.collect()

        self.models_by_costume_unit.clear()
        self.model_fallback_by_costume.clear()
        self.model_units_by_char.clear()
        raw_models = self._load_json("costume3dModels.json")
        for row in raw_models:
            cos_id = int(row["costume3dId"])
            unit = _intern(row.get("unit"))
            mrec = ModelRec(
                unit=unit,
                assetbundle_name=_intern(row.get("assetbundleName")),
                color_assetbundle_name=_intern(row.get("colorAssetbundleName")),
                head_type=_intern(row.get("headCostume3dAssetbundleType")),
                part=_intern(row.get("part")),
                thumbnail=_intern(row.get("thumbnailAssetbundleName")),
            )
            self.models_by_costume_unit[(cos_id, unit)] = mrec
            if cos_id not in self.model_fallback_by_costume:
                self.model_fallback_by_costume[cos_id] = mrec
            cos = self.costumes.get(cos_id)
            if cos is not None and unit and cos.character_id > 0:
                self.model_units_by_char.setdefault(cos.character_id, set()).add(unit)
        del raw_models
        gc.collect()

        self.default_hair_by_head_unit.clear()
        for row in self._load_json("costume3dModelDefaultHairs.json"):
            head_id = int(row["headCostume3dId"])
            hair_id = int(row["hairCostume3dId"])
            unit = _intern(row.get("unit"))
            self.default_hair_by_head_unit[(head_id, unit)] = hair_id

        self.default_outfit_by_char_unit.clear()
        for row in sorted(self._load_json("character3ds.json"), key=lambda r: int(r.get("id", 0))):
            if row.get("characterType") != "game_character":
                continue
            cid = int(row.get("characterId") or 0)
            unit = _intern(row.get("unit"))
            if cid <= 0 or not unit:
                continue
            if (cid, unit) not in self.default_outfit_by_char_unit:
                self.default_outfit_by_char_unit[(cid, unit)] = {
                    "bodyCostume3dId": int(row.get("bodyCostume3dId") or 0),
                    "hairCostume3dId": int(row.get("hairCostume3dId") or 0),
                    "headCostume3dId": int(row.get("headCostume3dId") or 0),
                }

        raw_cards = self._load_json("cards.json")
        card_meta_by_id = {
            int(c["id"]): (int(c.get("characterId") or 0), _intern(c.get("prefix")))
            for c in raw_cards
            if "id" in c
        }
        self.own_card_groups_by_char.clear()
        self.own_card_ids_by_char.clear()
        self.card_prefix_by_char_group.clear()
        self.card_prefix_by_costume_id.clear()
        for row in self._load_json("cardCostume3ds.json"):
            meta = card_meta_by_id.get(int(row.get("cardId") or 0))
            cos_id = int(row.get("costume3dId") or 0)
            if not meta or cos_id <= 0:
                continue
            cid, prefix = meta
            cos = self.costumes.get(cos_id)
            if cid <= 0 or cos is None:
                continue
            self.own_card_ids_by_char.setdefault(cid, set()).add(cos_id)
            if prefix:
                self.card_prefix_by_costume_id.setdefault(cos_id, prefix)
            if cos.group_id > 0:
                self.own_card_groups_by_char.setdefault(cid, set()).add(cos.group_id)
                if prefix:
                    self.card_prefix_by_char_group.setdefault((cid, cos.group_id), prefix)

        raw_cards.sort(key=lambda c: (int(c.get("releaseAt") or 0), int(c.get("id") or 0)), reverse=True)
        valid_gacha_rarities = {"rarity_2", "rarity_3", "rarity_4", "rarity_birthday"}

        def clean_card_text(val: Any) -> str:
            s = re.sub(r"[\x00-\x1f\x7f]+", " ", str(val or "")).strip()
            return s[:64]

        self.cards = []
        for c in raw_cards:
            ab = str(c.get("assetbundleName") or "")
            rarity = _intern(c.get("cardRarityType"))
            if not ab or rarity not in valid_gacha_rarities:
                continue
            cid = int(c.get("characterId") or 0)
            ch = self.characters.get(cid, {})
            ch_name = _intern(f"{ch.get('firstName') or ''}{ch.get('givenName') or ''}".strip())
            self.cards.append({
                "id": int(c["id"]),
                "characterId": cid,
                "characterName": ch_name,
                "assetbundleName": ab,
                "rarity": rarity,
                "attr": _intern(c.get("attr")),
                "prefix": clean_card_text(c.get("prefix")),
                "phrase": clean_card_text(c.get("gachaPhrase")),
                "supportUnit": _intern(c.get("supportUnit") or "none"),
                "releaseAt": int(c.get("releaseAt") or 0),
                "afterTrainingOnly": str(c.get("initialSpecialTrainingStatus") or "") == "done",
            })
        del raw_cards, card_meta_by_id
        gc.collect()

    def _model_for(self, costume_id: int, unit: str) -> ModelRec | None:
        if costume_id <= 0:
            return None
        row = self.models_by_costume_unit.get((costume_id, unit))
        if row is not None:
            return row
        return self.model_fallback_by_costume.get(costume_id)

    def _figure_suffix(self, character: dict[str, Any]) -> str:
        figure = str(character.get("figure") or "ladies")
        breast = str(character.get("breastSize") or "none")
        if breast == "none" or not breast:
            return figure
        return f"{figure}_{breast}"

    def _first_existing(self, candidates: list[str]) -> str | None:
        for cand in candidates:
            if cand and self.assets.exists_bundle(cand):
                return cand
        return None

    def _resolve_face_bundle(self, assetbundle_name: str, head_type: str | None) -> str | None:
        if not assetbundle_name:
            return None
        bases = [assetbundle_name]
        # 与游戏客户端 AssetBundleNames.GetLiveCharacterFaceModelName 保持一致：
        # 部分角色默认 0000 缺失时优先回退同前缀 0001_mc，再回退 0001。
        if re.fullmatch(r"\d+/0000", assetbundle_name):
            prefix = assetbundle_name.split("/", 1)[0]
            bases.extend([f"{prefix}/0001_mc", f"{prefix}/0001"])

        candidates: list[str] = []
        for base in bases:
            candidates.append(f"live_pv/model/characterv2/face/{base}")
            candidates.append(f"live_pv/model/character/face/{base}")
        return self._first_existing(candidates)

    def _resolve_body_bundle(self, character: dict[str, Any], assetbundle_name: str) -> str | None:
        if not assetbundle_name:
            return None
        suffix = self._figure_suffix(character)
        return self._first_existing([
            f"live_pv/model/characterv2/body/{assetbundle_name}/{suffix}",
            f"live_pv/model/character/body/{assetbundle_name}/{suffix}",
        ])

    def _resolve_body_color_bundle(self, character: dict[str, Any], body_bundle: str, color_name: str) -> str | None:
        if not body_bundle or not color_name:
            return None
        suffix = self._figure_suffix(character)
        return self._first_existing([
            f"live_pv/model/characterv2/color_variation/body/{body_bundle}/{suffix}/{color_name}",
            f"live_pv/model/character/color_variation/body/{body_bundle}/{suffix}/{color_name}",
        ])

    def _resolve_head_optional_bundle(self, assetbundle_name: str) -> str | None:
        if not assetbundle_name:
            return None
        return self._first_existing([
            f"live_pv/model/characterv2/head_optional/{assetbundle_name}",
            f"live_pv/model/character/head_optional/{assetbundle_name}",
        ])

    def _resolve_head_optional_color_bundle(self, opt_bundle: str, color_name: str) -> str | None:
        if not opt_bundle or not color_name:
            return None
        return self._first_existing([
            f"live_pv/model/characterv2/color_variation/head_optional/{opt_bundle}/{color_name}",
            f"live_pv/model/character/color_variation/head_optional/{opt_bundle}/{color_name}",
        ])

    def _resolve_idle_motion_bundle(
        self,
        character: dict[str, Any],
        character_id: int,
        unit: str,
    ) -> str | None:
        candidates: list[str] = []
        if int(character_id) == 21:
            slot = MIKU_UNIT_MOTION_SLOTS.get(unit, 21)
            candidates.append(f"character/motion/costume_setting/{slot:02d}_00")
            if slot != 21:
                candidates.append("character/motion/costume_setting/21_00")
        elif int(character_id) > 0:
            candidates.append(f"character/motion/costume_setting/{int(character_id):02d}_00")
        group = body_group_for_figure(str(character.get("figure") or "ladies"))
        candidates.append(f"character/motion/costume_setting/{'mens' if group == 'male' else 'ladies'}")
        return self._first_existing(candidates)

    def list_characters(self) -> list[dict[str, Any]]:
        result = []
        for cid in sorted(self.characters.keys()):
            c = self.characters[cid]
            raw_units = self.units_by_character.get(cid, [str(c.get("unit") or "piapro")])
            # 仅保留在 costume3dModels 中实际拥有模型配置的组合：
            # 除初音ミク（id=21）分属 6 个组合外，其余 5 位 VIRTUAL SINGER（22~26）仅在 piapro 下配置服装模型。
            active_units = self.model_units_by_char.get(cid)
            if active_units:
                units = [u for u in raw_units if u in active_units] or raw_units
            else:
                units = raw_units
            full_name = f"{c.get('firstName') or ''}{c.get('givenName') or ''}".strip()
            unit_items = []
            for u in units:
                uinfo = self.character_units.get((cid, u), {})
                unit_items.append({
                    "unit": u,
                    "label": UNIT_LABELS.get(u, u),
                    "colorCode": uinfo.get("colorCode", "#33ccbb"),
                    "skinColors": [
                        uinfo.get("skinColorCode", "#FEF6EC"),
                        uinfo.get("skinShadowColorCode1", "#E4C5CC"),
                        uinfo.get("skinShadowColorCode2", "#CC98A3"),
                    ],
                    "defaultOutfit": self.default_outfit_by_char_unit.get((cid, u), {}),
                })
            figure = str(c.get("figure") or "ladies")
            result.append({
                "id": cid,
                "name": full_name,
                "height": float(c.get("height") or 158.0),
                "figure": figure,
                "bodyGroup": body_group_for_figure(figure),
                "breastSize": str(c.get("breastSize") or "none"),
                "units": unit_items,
            })
        return result

    def list_costumes(self, character_id: int, unit: str) -> dict[str, Any]:
        parts: dict[str, list[dict[str, Any]]] = {"body": [], "hair": [], "head": []}
        own_groups = self.own_card_groups_by_char.get(character_id, set())
        own_ids = self.own_card_ids_by_char.get(character_id, set())
        for cos in self.costumes.values():
            if cos.character_id != character_id:
                continue
            part_type = cos.part_type
            if part_type not in parts:
                continue
            cos_id = cos.id
            model = self.models_by_costume_unit.get((cos_id, unit))
            if model is None:
                continue
            name = cos.name
            color_name = cos.color_name
            label = f"{name} / {color_name}" if color_name and color_name not in name else name
            grp_id = cos.group_id
            cos_type = cos.cos_type
            is_own_card = (
                cos_id in own_ids
                or (grp_id > 0 and grp_id in own_groups)
                or cos_type in ("default", "distribution")
            )
            card_prefix = (
                self.card_prefix_by_costume_id.get(cos_id)
                or self.card_prefix_by_char_group.get((character_id, grp_id))
                or ""
            )
            parts[part_type].append({
                "id": cos_id,
                "seq": cos.seq,
                "groupId": grp_id,
                "name": name,
                "colorId": cos.color_id,
                "colorName": color_name,
                "label": label,
                # 优先使用 costume3dModels 按 (costume3dId, unit) 指定的缩略图名（如各 SEKAI ミク默认发型 hair_default_22..26）
                "thumbnail": model.thumbnail or cos.thumbnail,
                "rarity": cos.rarity,
                "isOwnCard": is_own_card,
                "cardPrefix": card_prefix,
                "costume3dType": cos_type,
                "headType": model.head_type,
                "assetbundleName": model.assetbundle_name,
                "colorAssetbundleName": model.color_assetbundle_name,
                "part": model.part,
                "defaultHairId": self.default_hair_by_head_unit.get((cos_id, unit), 0),
            })

        for key in parts:
            parts[key].sort(key=lambda x: (x["seq"], x["id"]))
        return {
            "characterId": character_id,
            "unit": unit,
            "defaultOutfit": self.default_outfit_by_char_unit.get((character_id, unit), {}),
            "parts": parts,
        }

    def resolve_outfit(
        self,
        character_id: int,
        unit: str,
        body_id: int,
        hair_id: int,
        head_id: int,
    ) -> dict[str, Any]:
        character = self.characters.get(character_id)
        if not character:
            raise ValueError(f"unknown characterId: {character_id}")
        unit_info = self.character_units.get((character_id, unit))
        if not unit_info:
            fallback_unit = self.units_by_character.get(character_id, ["piapro"])[0]
            unit = fallback_unit
            unit_info = self.character_units.get((character_id, unit), {})

        body_model = self._model_for(body_id, unit)
        hair_model = self._model_for(hair_id, unit)
        head_model = self._model_for(head_id, unit) if head_id > 0 else None

        if not body_model:
            raise ValueError(f"body costume3dModel not found: bodyId={body_id}, unit={unit}")

        head_type = head_model.head_type if head_model else ""
        use_head_and_hair = head_type == "head_and_hair" and bool(head_model and head_model.assetbundle_name)

        # 与官方 ModelUtility.CreateCharacterModelPartsGroup 完全一致：
        # head_and_hair 时 face 直接用 head 的 assetbundleName（自含 Face+Hair+Acc），不加载独立 accessory；
        # 否则 face 用 hair 的 assetbundleName，accessory 用 head_optional。
        if use_head_and_hair:
            face_source_name = head_model.assetbundle_name
        else:
            face_source_name = hair_model.assetbundle_name if hair_model else ""

        face_bundle = self._resolve_face_bundle(face_source_name, head_type if use_head_and_hair else None)
        body_raw_name = body_model.assetbundle_name
        body_bundle = self._resolve_body_bundle(character, body_raw_name)
        body_color_bundle = self._resolve_body_color_bundle(
            character, body_raw_name, body_model.color_assetbundle_name
        )

        accessory_bundle = None
        accessory_color_bundle = None
        accessory_part = ""
        if head_model and not use_head_and_hair and head_model.assetbundle_name:
            opt_name = head_model.assetbundle_name
            accessory_bundle = self._resolve_head_optional_bundle(opt_name)
            accessory_part = head_model.part
            accessory_color_bundle = self._resolve_head_optional_color_bundle(
                opt_name, head_model.color_assetbundle_name
            )

        if not body_bundle:
            raise FileNotFoundError(f"body bundle missing in assetinfo: {body_raw_name}")
        if not face_bundle:
            raise FileNotFoundError(f"face/hair bundle missing in assetinfo: {face_source_name}")

        # faceId 供 CharacterAccessoryTransformController.ApplyCharacterAccessoryTransformData 使用，
        # 官方代码按 faceBundle.Split('/')[4] + "/" + [5] 拼接（例如 "21/0001"）。
        face_parts = face_bundle.split("/")
        face_id = f"{face_parts[4]}/{face_parts[5]}" if len(face_parts) >= 6 else face_source_name

        idle_motion_bundle = self._resolve_idle_motion_bundle(character, character_id, unit)

        return {
            "characterId": character_id,
            "unit": unit,
            "characterName": f"{character.get('firstName') or ''}{character.get('givenName') or ''}".strip(),
            "bodyGroup": body_group_for_figure(str(character.get("figure") or "ladies")),
            "heightMeters": round(float(character.get("height") or 158.0) * 0.01, 4),
            "skinColors": [
                str(unit_info.get("skinColorCode") or "#FEF6EC"),
                str(unit_info.get("skinShadowColorCode1") or "#E4C5CC"),
                str(unit_info.get("skinShadowColorCode2") or "#CC98A3"),
            ],
            "faceId": face_id,
            "headType": head_type or "none",
            "accessoryPart": accessory_part,
            "bundles": {
                "body": body_bundle,
                "bodyColor": body_color_bundle or "",
                "face": face_bundle,
                "accessory": accessory_bundle or "",
                "accessoryColor": accessory_color_bundle or "",
                "idleMotion": idle_motion_bundle or "",
            },
        }

    def search_cards(
        self,
        query: str = "",
        *,
        character_id: int = 0,
        rarity: str = "",
        limit: int = 2000,
    ) -> list[dict[str, Any]]:
        q = query.strip().lower()
        r_filter = rarity.strip().lower()
        out = []
        for card in self.cards:
            if character_id > 0 and card["characterId"] != character_id:
                continue
            if r_filter and card["rarity"].lower() != r_filter:
                continue
            if q:
                hay = (
                    f"{card['id']} {card['assetbundleName']} {card['characterName']} "
                    f"{card['prefix']} {card['phrase']}"
                ).lower()
                if q not in hay:
                    continue
            out.append(card)
            if len(out) >= limit:
                break
        return out
