#!/usr/bin/env python3
"""自定义资源提供器示例（复制并改名后通过 --provider 或 web_host/local_asset_provider.py 挂载）。

如果你不想把所有服装 UnityFS 提前铺平在 data/assets/，而是希望从你自己的本地缓存、NAS 或
内网静态服务器按需获取 UnityFS 字节流，可以实现下面 4 个方法并通过 --provider 指定本文件。
注意：web_host/local_asset_provider.py 已写入 .gitignore，不会被误提交到公开仓库。
"""
from __future__ import annotations

from pathlib import Path


class CustomAssetSource:
    def __init__(self, asset_dir: Path) -> None:
        self.asset_dir = asset_dir

    def version_info(self) -> dict[str, str]:
        return {
            "appVersion": "custom",
            "dataVersion": "custom",
            "assetVersion": "custom",
            "assetHash": "custom",
            "sourceMode": "custom_provider",
        }

    def exists_bundle(self, bundle_name: str) -> bool:
        """判断逻辑路径（如 live_pv/model/characterv2/body/21/0001/ladies_s）是否存在。"""
        return (self.asset_dir / bundle_name).is_file()

    def load_unityfs_bytes(self, bundle_name: str) -> tuple[bytes, str]:
        """返回标准 UnityFS 原始字节及日志标识字符串。"""
        target = self.asset_dir / bundle_name
        if not target.is_file():
            raise FileNotFoundError(f"bundle not found: {target}")
        return target.read_bytes(), str(target)

    def has_local_thumbnail_bundle(self, bundle_name: str = "thumbnail/costume") -> bool:
        """若 thumbnail/costume 或 thumbnail/chara 已在本地就绪，返回 True 以便启动时后台预热缩略图索引。"""
        return (self.asset_dir / bundle_name).is_file()


def create_asset_source(*, asset_dir: Path) -> CustomAssetSource:
    return CustomAssetSource(asset_dir)
