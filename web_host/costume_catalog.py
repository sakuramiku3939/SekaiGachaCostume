#!/usr/bin/env python3
"""读取官方 MasterData JSON，提供角色、服装目录与精确三件套/染色 bundle 路径解析。"""
from __future__ import annotations

import json
import os
import re
from pathlib import Path
from typing import Any

from bundle_converter import OfficialAssetManager

UNIT_LABELS = {
    "piapro": "VIRTUAL SINGER",
    "light_sound": "Leo/need",
    "idol": "MORE MORE JUMP!",
    "street": "Vivid BAD SQUAD",
    "theme_park": "ワンダーランズ×ショウタイム",
    "school_refusal": "25時、ナイトコードで。",
}


class CostumeCatalog:
    def __init__(self, master_dir: Path, assets: OfficialAssetManager) -> None:
        self.master_dir = master_dir
        self.assets = assets
        self.characters: dict[int, dict[str, Any]] = {}
        self.character_units: dict[tuple[int, str], dict[str, Any]] = {}
        self.units_by_character: dict[int, list[str]] = {}
        self.costumes: dict[int, dict[str, Any]] = {}
        self.models_by_costume_unit: dict[tuple[int, str], dict[str, Any]] = {}
        self.models_by_costume_any: dict[int, list[dict[str, Any]]] = {}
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

        self.costumes = {int(c["id"]): c for c in self._load_json("costume3ds.json") if "id" in c}

        self.models_by_costume_unit.clear()
        self.models_by_costume_any.clear()
        self.model_units_by_char.clear()
        for row in self._load_json("costume3dModels.json"):
            cos_id = int(row["costume3dId"])
            unit = str(row.get("unit") or "")
            self.models_by_costume_unit[(cos_id, unit)] = row
            self.models_by_costume_any.setdefault(cos_id, []).append(row)
            cos = self.costumes.get(cos_id)
            if cos is not None and unit:
                cid = int(cos.get("characterId") or 0)
                if cid > 0:
                    self.model_units_by_char.setdefault(cid, set()).add(unit)

        self.default_hair_by_head_unit.clear()
        for row in self._load_json("costume3dModelDefaultHairs.json"):
            head_id = int(row["headCostume3dId"])
            hair_id = int(row["hairCostume3dId"])
            unit = str(row.get("unit") or "")
            self.default_hair_by_head_unit[(head_id, unit)] = hair_id

        self.default_outfit_by_char_unit.clear()
        for row in sorted(self._load_json("character3ds.json"), key=lambda r: int(r.get("id", 0))):
            if row.get("characterType") != "game_character":
                continue
            cid = int(row.get("characterId") or 0)
            unit = str(row.get("unit") or "")
            if cid <= 0 or not unit:
                continue
            if (cid, unit) not in self.default_outfit_by_char_unit:
                self.default_outfit_by_char_unit[(cid, unit)] = {
                    "bodyCostume3dId": int(row.get("bodyCostume3dId") or 0),
                    "hairCostume3dId": int(row.get("hairCostume3dId") or 0),
                    "headCostume3dId": int(row.get("headCostume3dId") or 0),
                }

        raw_cards = self._load_json("cards.json")
        cards_by_id = {int(c["id"]): c for c in raw_cards if "id" in c}
        self.own_card_groups_by_char.clear()
        self.own_card_ids_by_char.clear()
        self.card_prefix_by_char_group.clear()
        self.card_prefix_by_costume_id.clear()
        for row in self._load_json("cardCostume3ds.json"):
            card = cards_by_id.get(int(row.get("cardId") or 0))
            cos_id = int(row.get("costume3dId") or 0)
            if not card or cos_id <= 0:
                continue
            cid = int(card.get("characterId") or 0)
            prefix = str(card.get("prefix") or "")
            cos = self.costumes.get(cos_id)
            if cid <= 0 or not cos:
                continue
            self.own_card_ids_by_char.setdefault(cid, set()).add(cos_id)
            if prefix:
                self.card_prefix_by_costume_id.setdefault(cos_id, prefix)
            grp = int(cos.get("costume3dGroupId") or 0)
            if grp > 0:
                self.own_card_groups_by_char.setdefault(cid, set()).add(grp)
                if prefix:
                    self.card_prefix_by_char_group.setdefault((cid, grp), prefix)

        raw_cards.sort(key=lambda c: (int(c.get("releaseAt") or 0), int(c.get("id") or 0)), reverse=True)
        valid_gacha_rarities = {"rarity_2", "rarity_3", "rarity_4", "rarity_birthday"}

        def clean_card_text(val: Any) -> str:
            s = re.sub(r"[\x00-\x1f\x7f]+", " ", str(val or "")).strip()
            return s[:64]

        self.cards = []
        for c in raw_cards:
            ab = str(c.get("assetbundleName") or "")
            rarity = str(c.get("cardRarityType") or "")
            if not ab or rarity not in valid_gacha_rarities:
                continue
            cid = int(c.get("characterId") or 0)
            ch = self.characters.get(cid, {})
            ch_name = f"{ch.get('firstName') or ''}{ch.get('givenName') or ''}".strip()
            self.cards.append({
                "id": int(c["id"]),
                "characterId": cid,
                "characterName": ch_name,
                "assetbundleName": ab,
                "rarity": rarity,
                "attr": str(c.get("attr") or ""),
                "prefix": clean_card_text(c.get("prefix")),
                "phrase": clean_card_text(c.get("gachaPhrase")),
                "supportUnit": str(c.get("supportUnit") or "none"),
                "releaseAt": int(c.get("releaseAt") or 0),
                "afterTrainingOnly": str(c.get("initialSpecialTrainingStatus") or "") == "done",
            })

    def _model_for(self, costume_id: int, unit: str) -> dict[str, Any] | None:
        if costume_id <= 0:
            return None
        row = self.models_by_costume_unit.get((costume_id, unit))
        if row is not None:
            return row
        rows = self.models_by_costume_any.get(costume_id)
        return rows[0] if rows else None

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
            result.append({
                "id": cid,
                "name": full_name,
                "height": float(c.get("height") or 158.0),
                "figure": str(c.get("figure") or "ladies"),
                "breastSize": str(c.get("breastSize") or "none"),
                "units": unit_items,
            })
        return result

    def list_costumes(self, character_id: int, unit: str) -> dict[str, Any]:
        parts: dict[str, list[dict[str, Any]]] = {"body": [], "hair": [], "head": []}
        for cos in self.costumes.values():
            if int(cos.get("characterId") or 0) != character_id:
                continue
            part_type = str(cos.get("partType") or "")
            if part_type not in parts:
                continue
            cos_id = int(cos["id"])
            model = self.models_by_costume_unit.get((cos_id, unit))
            if model is None:
                continue
            name = str(cos.get("name") or "")
            color_name = str(cos.get("colorName") or "")
            label = f"{name} / {color_name}" if color_name and color_name not in name else name
            grp_id = int(cos.get("costume3dGroupId") or 0)
            cos_type = str(cos.get("costume3dType") or "")
            own_groups = self.own_card_groups_by_char.get(character_id, set())
            own_ids = self.own_card_ids_by_char.get(character_id, set())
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
                "seq": int(cos.get("seq") or cos_id),
                "groupId": grp_id,
                "name": name,
                "colorId": int(cos.get("colorId") or 1),
                "colorName": color_name,
                "label": label,
                # 优先使用 costume3dModels 按 (costume3dId, unit) 指定的缩略图名（如各 SEKAI ミク默认发型 hair_default_22..26）
                "thumbnail": str(model.get("thumbnailAssetbundleName") or cos.get("assetbundleName") or ""),
                "rarity": str(cos.get("costume3dRarity") or ""),
                "isOwnCard": is_own_card,
                "cardPrefix": card_prefix,
                "costume3dType": cos_type,
                "headType": str(model.get("headCostume3dAssetbundleType") or ""),
                "assetbundleName": str(model.get("assetbundleName") or ""),
                "colorAssetbundleName": str(model.get("colorAssetbundleName") or ""),
                "part": str(model.get("part") or ""),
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

        head_type = str(head_model.get("headCostume3dAssetbundleType") or "") if head_model else ""
        use_head_and_hair = head_type == "head_and_hair" and bool(head_model and head_model.get("assetbundleName"))

        # 与官方 ModelUtility.CreateCharacterModelPartsGroup 完全一致：
        # head_and_hair 时 face 直接用 head 的 assetbundleName（自含 Face+Hair+Acc），不加载独立 accessory；
        # 否则 face 用 hair 的 assetbundleName，accessory 用 head_optional。
        if use_head_and_hair:
            face_source_name = str(head_model["assetbundleName"])
        else:
            face_source_name = str((hair_model or {}).get("assetbundleName") or "")

        face_bundle = self._resolve_face_bundle(face_source_name, head_type if use_head_and_hair else None)
        body_raw_name = str(body_model.get("assetbundleName") or "")
        body_bundle = self._resolve_body_bundle(character, body_raw_name)
        body_color_bundle = self._resolve_body_color_bundle(
            character, body_raw_name, str(body_model.get("colorAssetbundleName") or "")
        )

        accessory_bundle = None
        accessory_color_bundle = None
        accessory_part = ""
        if head_model and not use_head_and_hair and head_model.get("assetbundleName"):
            opt_name = str(head_model["assetbundleName"])
            accessory_bundle = self._resolve_head_optional_bundle(opt_name)
            accessory_part = str(head_model.get("part") or "")
            accessory_color_bundle = self._resolve_head_optional_color_bundle(
                opt_name, str(head_model.get("colorAssetbundleName") or "")
            )

        if not body_bundle:
            raise FileNotFoundError(f"body bundle missing in assetinfo: {body_raw_name}")
        if not face_bundle:
            raise FileNotFoundError(f"face/hair bundle missing in assetinfo: {face_source_name}")

        # faceId 供 CharacterAccessoryTransformController.ApplyCharacterAccessoryTransformData 使用，
        # 官方代码按 faceBundle.Split('/')[4] + "/" + [5] 拼接（例如 "21/0001"）。
        face_parts = face_bundle.split("/")
        face_id = f"{face_parts[4]}/{face_parts[5]}" if len(face_parts) >= 6 else face_source_name

        return {
            "characterId": character_id,
            "unit": unit,
            "characterName": f"{character.get('firstName') or ''}{character.get('givenName') or ''}".strip(),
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
