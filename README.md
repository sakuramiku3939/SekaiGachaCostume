# SekaiGachaCostume

99.9%的工作量由我的[氖猫猫](https://deepmind.google/models/model-cards/gemini-4-neon/)完成

在浏览器中运行 Project SEKAI 3D 抽卡演出，并支持**任意角色、身体服装、染色变体、发型与头饰（含 `[整头]` 发型）自由组合换装**，以及**纯本地离线缩略图图文挑衣**与**内置 3D 画布 + 游戏原声录制导出 MP4**。

---

## 核心特性

- **全角色动态 3D 换装与染色**
  - 支持全部游戏角色及不同组合（Unit）肤色配置，按游戏原版 `ModelUtility` 装配流程组合 Body / BodyColor / Face / Hair / Head Optional / AccessoryColor；
  - 自动对齐 `characterv2` 的 `Position/PositionOffset/Hip` 骨骼层级，完整驱动原版抽卡待机与开场 3D 动画；
  - 构建期自动剥离原版初音 `EX_*` 双马尾与配饰动画曲线，防止长发或其他角色配饰被错误拉扯，由 `SpringBone` 自然物理摆动。
- **实时 WebGL 资源转换后端**
  - 按需将标准 `UnityFS` 角色服装 AssetBundle 转换为 Unity WebGL 可读格式（ASTC → RGBA32、新版 Mesh 外部 `.resS` 顶点内联、`ThirdParty.SpringBone` 程序集重定向、WebGL 平台标记与 LZ4 缓存）。
- **纯本地离线图文换装选择器**
  - 直接从本地 `thumbnail/costume` 资源包按需索引并解码缩略图（WebP 缓存），无需依赖外部缩略图站点；
  - 按套装折叠染色变体，支持「本角色专属/卡牌服」筛选、关键词搜索（支持服装名 / 关联卡名 / 染色 / ID）、染色一键切换与同套头饰自动同步。
- **自定义抽卡结果（1~10 抽逐位置指定）**
  - 支持自由设定单抽、十连或任意 1~10 张卡牌及先后顺序，从本地 `thumbnail/chara` 离线索引全部卡牌头像（支持普通/特训后头像切换、按角色/稀有度筛选与搜索），开场光球颜色与揭卡顺序严格按指定槽位呈现。
- **内置 3D 画布 + 游戏原声录制与实时截图**
  - 旁路采集 WebAudio（BGM / SE / 角色语音）与纯 16:9 WebGL 画布，不录控制台、不录黑边、不录悬浮计时条；
  - 优先采用浏览器硬件 H.264 编码，并调用本机 `ffmpeg`（macOS 自动优先使用 Apple `h264_videotoolbox` 硬件加速）导出高兼容、小体积标准 MP4（`H.264 + 48kHz AAC + faststart`）；
  - 全屏模式下按 **`R`** 键随时启停录制，按 **`S`** 键随时截取当前纯净 3D 画面 PNG（录制期间同样可用，互不干扰）。

---

## 环境要求

- **Python**：3.10 或更高版本
- **Python 依赖**：`UnityPy`、`Pillow`（见 [`requirements.txt`](requirements.txt)）
- **现代浏览器**：推荐最新版 Chrome / Edge / Safari（支持 WebGL2 与 `MediaRecorder`）
- **FFmpeg（可选但强烈推荐）**：用于将录制视频快速压缩导出为标准小体积 `.mp4`（未安装时自动回退为浏览器原格式直出）

---

## 快速开始

### 1. 克隆仓库并安装依赖

```bash
git clone https://github.com/sakuramiku3939/SekaiGachaCostume.git
cd SekaiGachaCostume

python3 -m venv .venv
source .venv/bin/activate   # Windows: .venv\Scripts\activate
pip install -r requirements.txt
```

如需启用 MP4 硬件压缩导出（macOS 示例）：

```bash
brew install ffmpeg
```

### 2. 放入 WebGL 构建产物

- **方式 A（推荐）**：前往本仓库的 **Releases** 页面下载预编译的 `SekaiGachaCostume-webgl-*.zip`，解压到项目根目录的 `build/webgl/`（确保存在 `build/webgl/index.html` 与 `build/webgl/Build/SekaiGacha.*`）。
- **方式 B**：按下方「从源码自行构建 WebGL」章节自行使用 Unity `2022.3.62f2` 或 GitHub Actions 构建。

### 3. 准备本地数据目录（用户自备）

本仓库**不包含**任何官方游戏数据、鉴权密钥或角色服装 AssetBundle，请自行准备以下两个目录：

1. **MasterData JSON 目录**（默认 `data/master/`，可通过 `--master-dir` 或环境变量 `SEKAI_MASTER_DIR` 指定）
   - 至少包含以下 JSON 表（可使用社区公开维护的 MasterData，例如 [StarMoe-org/moesekai-masterdata-jp](https://github.com/StarMoe-org/moesekai-masterdata-jp)）：
     - `gameCharacters.json`
     - `gameCharacterUnits.json`
     - `character3ds.json`
     - `costume3ds.json`
     - `costume3dModels.json`
     - `costume3dModelDefaultHairs.json`
     - `cards.json`
     - `cardCostume3ds.json`
2. **本地标准 `UnityFS` 服装资源目录**（默认 `data/assets/`，可通过 `--asset-dir` 或环境变量 `SEKAI_ASSET_DIR` 指定）
   - 按逻辑路径存放标准未混淆的 `UnityFS` AssetBundle 文件（支持无扩展名、`.bundle` 或 `.unity3d`）：
     ```text
     data/assets/
     ├── thumbnail/
     │   ├── costume                         # 可选：服装缩略图 AssetBundle（用于图文挑衣）
     │   └── chara                           # 可选：卡牌头像缩略图 AssetBundle（用于自定义抽卡结果）
     ├── thumbnails/                         # 可选：也可以直接放服装散图 <thumbnailName>.webp / .png
     ├── card_thumbnails/                    # 可选：也可以直接放卡牌散图 <assetbundleName>_normal.webp / .png
     └── live_pv/
         └── model/
             ├── characterv2/
             │   ├── body/<group>/<id>/<figure>
             │   ├── face/<char>/<id>
             │   ├── head_optional/<id>/<part>
             │   └── color_variation/...
             └── character/                  # 旧版 V1 模型兼容路径（同上）
     ```

> **提示**：如果你有自己的资源存储/镜像方案，可参考 [`web_host/asset_provider.example.py`](web_host/asset_provider.example.py) 实现自定义提供器并通过 `--provider` 挂载（或在本机创建已加入 `.gitignore` 的 `web_host/local_asset_provider.py`）。

### 4. 启动与关闭本地服务

```bash
./start_server.sh
```

停止本地服务（释放后台内存）：

```bash
./kill_server.sh
```

或自定义目录与端口启动：

```bash
python3 web_host/server.py \
  --host 127.0.0.1 \
  --port 8790 \
  --master-dir /path/to/master_json \
  --asset-dir /path/to/unityfs_assets
```

打开浏览器访问 **`http://127.0.0.1:8790/`**：
1. 在左侧选择角色与组合，点击「身体 / 发型 / 头饰」卡片可弹出缩略图网格自由搭配与切换染色；
2. 点击 **`▶ 开始抽卡演出`**，等待右侧舞台出现 `TAP TO START` 后点击画面即可播放；
3. 点击 **`⏺ 开始录制`**（或全屏后按键盘 **`R`** 键）随时开始/结束录制，自动导出标准 MP4。

---

## 从源码自行构建 WebGL

本项目 Unity 工程位于 `UnityProject/`，使用 **Unity `2022.3.62f2`**（需安装 WebGL Build Support 模块）。

- **本地 Unity Editor 构建**：打开 `UnityProject/`，在菜单执行 `SekaiGacha` 构建入口（对应 `GachaWebBuild.BuildCI`），将输出的 WebGL 目录放到 `build/webgl/`。
- **GitHub Actions 云端构建**：
  1. Fork 本仓库；
  2. 在 `Settings → Secrets and variables → Actions` 配置 GameCI 所需的 `UNITY_LICENSE`（及可选 `UNITY_EMAIL` / `UNITY_PASSWORD`）；
  3. 在 `Actions → Build WebGL` 手动触发 `workflow_dispatch`，构建完成后下载产物解压至 `build/webgl/`。

---

## 致谢 / Credits

本项目的核心渲染与角色装配能力建立在以下优秀开源项目的坚实基础之上，特此致谢：

- **[StarMoe-org/SekaiGacha](https://github.com/StarMoe-org/SekaiGacha)**（GPL-3.0，MetaMiku / Exmeaning 等）：提供了 Project SEKAI 原版抽卡 3D 渲染工程、Timeline 与揭卡特效还原、CRIWARE WebAudio 适配及嵌入式宿主通信协议；本仓库基于其工程进行换装扩展。
- **[StarMoe-org/SekaiMV](https://github.com/StarMoe-org/SekaiMV)**（GPL-3.0）：提供了 `ModelUtility` 角色拼装架构参考以及全角色 `CharacterSettings`、`SpringBone` 与头饰骨骼适配配置。
- **[StarMoe-org/moesekai-masterdata-jp](https://github.com/StarMoe-org/moesekai-masterdata-jp)**：社区维护的 MasterData 数据参考格式。
- **[UnityPy](https://github.com/K0lb3/UnityPy)** & **[GameCI](https://game.ci/)**：分别为本项目提供本地 AssetBundle 解析重打包能力和自动化 Unity WebGL 构建支持。

---

## 开源协议与免责声明

- 本项目遵循 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 开源协议，与上游 `SekaiGacha` / `SekaiMV` 保持一致。任何二次分发或衍生作品同样需遵守 GPL-3.0 协议并保留版权与修改说明。
- **版权声明**：*Project SEKAI COLORFUL STAGE! feat. Hatsune Miku* 的相关角色、名称、美术、动画、音频及 3D 模型等一切知识产权均归 **SEGA / Colorful Palette / Crypton Future Media** 所有；CRIWARE 相关组件版权归 **CRI Middleware Co., Ltd.** 所有。
- **免责声明**：本项目仅用于个人技术研究、WebGL 渲染学习与同人展示交流，**严禁用于任何商业用途、盈利行为或破坏游戏正常运营的场景**。本仓库不提供官方受保护资源的下载接口或解密密钥；如版权方对本仓库内容有任何异议，请联系作者及时移除。
