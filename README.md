# VpkToConfigs v2.3.3

**CS2 ZE（FYS 格式）地图文本提取、多引擎翻译、配置可视化编辑与 GitHub PR 一键提交工具（WPF GUI + CLI 双模式）**

`VpkToConfigs` 面向 CS2 Zombie Escape（如 `fyscs/cs2` 的 `2001` 配置仓库）维护流程，支持从 `*_dir.vpk` 或创意工坊地图文件夹提取实体 SayText 文本、调用多翻译后端生成中文译文、在图形界面中实时预览与编辑全部地图配置文件，并内置 Git / GitHub Pull Request 提交工作流。

---

## 核心特性

- **双模式单文件分发（GUI + CLI）**
  - **直接双击** `VpkToConfigs.exe`：启动 WPF 图形界面（自动记忆窗口尺寸与最大化状态，多分辨率/高 DPI 下自动约束到屏幕可用工作区）。
  - **拖入文件/文件夹**到窗口或可执行文件：自动识别 `*_dir.vpk`、单个地图目录、创意工坊总目录或 `.jsonc` 翻译文件；误拖 `_000.vpk` 等分卷时自动定位同目录 `*_dir.vpk`。
  - **命令行参数模式**：传入 `--dry`、`--provider`、`--repo`、`--cli`、`--help` 等参数自动以 CLI 模式运行，适合批量脚本调用。
- **创意工坊目录扫描侧边栏**
  - 选择包含多个地图子目录的创意工坊目录（如 `steamapps\workshop\content\730`）后，自动读取每个子目录 `publish_data.txt` 中的 `"title"` 与发布时间，在左侧展开可搜索、可排序的「目录地图列表」。
- **所见即所得 & 即改即存（不生成 `.bak`）**
  - 选择配置仓库中已有的地图时，自动读取并回填该地图现有的 `.cfg`、`rewards`、`bosses`、`translations`、`maps.json` 及作者 SteamID64。
  - 各配置标签页修改后自动防抖（450ms）直接覆写对应源文件，同时保留手动写入按钮；已有地图且原本无 `bosses` 配置时，仅在「Boss 配置」页显式编辑后才创建文件。
- **内置 Git / GitHub PR 完整闭环**
  - 支持 Personal Access Token 登录（与百度/腾讯/OpenAI 翻译密钥均通过 Windows DPAPI 本机加密保存，不落盘明文，Git 认证通过环境变量注入且限定仅作用于 `github.com`）。
  - 支持在设置页一键安装 Git（`winget` / 官方 64 位安装包，下载后自动校验官方 SHA256）以及一键 **Fork 并克隆远端仓库**（默认 `https://github.com/fyscs/cs2`，自动配置 `origin` 与 `upstream` 并识别 `2001` 目录）。
  - 支持**启动时自动同步上游仓库到最新**（默认开启，安全 fast-forward 更新本地主分支，不覆盖本地未提交修改），并可在「GitHub / PR」页随时手动一键「同步上游」。
  - 提交 PR 时自动同步 `upstream/<目标分支>` 干净基线，**自动剥离旧分支历史提交**并仅提交本次勾选的文件；PR 标题拆分为「操作类型」与「地图名称」两个独立输入框（提交时自动拼接为 `操作类型: 地图名称`），当检测到新增 `map-configs` 配置时自动设为 `新增地图`，其余按修改类别生成（如 `修改地图参数/奖励`），并自动填充仓库 `.github/pull_request_template.md` 模板正文；推送完成后自动切回主分支。
- **统一网络代理支持**
  - 支持跟随系统代理 / 直连 / 自定义 `http`、`socks5` 代理，内置 GitHub API 与 Bing 翻译连通性测试，统一作用于翻译引擎、GitHub API、Git 命令行以及 Git 安装包下载。
- **便携配置与动态主题**
  - `config.json`、`cache.json`、`crash.log` 默认存放在 `exe` 同级目录，便携易迁移。
  - 内置深色 / 浅色 / 自定义 5 色配色引擎、8 套一键预设方案与内置 RGB/HEX 选色器，同步 Windows 11 原生标题栏深浅色。

---

## 功能标签页一览

| 标签页 | 主要功能 |
| --- | --- |
| **工作台** | 拖放/选择 VPK 或目录、地图名与作者64位id 实时校验（新增仓库尚无的地图时自动从 Steam 创意工坊查询并填入作者64位id，亦支持一键重新查询）、**选图后自动解包实体 JSONC 至桌面 `<vpk名>` 目录**（同 VpkEntities 格式，默认开启，附「立即解包 / 打开目录」按钮）、仓库路径校验、写入项预览、一键「翻译并写入」/「仅翻译」/「写入配置」、进度条、取消任务与实时日志 |
| **翻译校对** | 搜索与按状态筛选（待翻译 / 已翻译 / 缓存复用 / 手动修改 / 失败 / 跳过）、双击单元格编辑译文（保留 `blocked`/`countdown` 等扩展字段）、重试失败项、忽略缓存重翻、一键标点规范化 |
| **地图配置** | 完整覆盖 `map-configs/<map>.cfg` 全部 31 项 ConVar（分类、说明、范围、默认值）、筛选与搜索、导入已有 `.cfg`、右侧实时预览 v26 格式、保存默认项与自动/手动写入 |
| **奖励配置** | 独立编辑 `rewards/<map>.jsonc`，支持 1..N 关卡数增减、逐关编辑 6 项数值、第 1 关同步全部关卡、右侧实时预览 |
| **Boss 配置** | 独立编辑 `bosses/<map>.jsonc`，支持 **⚡ 从 VPK 智能提取 Boss**（经 284 张官服地图验证的 v3 实体图算法，同时存在真 `backup` 与 `mass` 时优先 `backup + counter + reverse`，否则自动计算 `mass`）、**🔍 对照 VPK 校验现有配置**（自动揪出拼写错、板块填错、方向反、失效 HammerID）、**一键转 Monster** 与 `Proxy` 脚本预警 |
| **神器配置** | 独立编辑 EntWatch v28 神器配置（**生成到本地桌面 `<map>.jsonc`，不加入当前配置仓库**），支持 **⚡ 从 VPK 智能提取神器**（提供「读取主武器」开关，默认关闭仅提取副武器/匕首/C4；自动识别武器 `slot`/`team`/`triggers`/`hitboxes`/`measure`/`container`、按钮/`game_ui`/`relay`/`breakable` 技能及冷却与次数）、**🔍 严格 CI + VPK 交叉校验**（逐行缩进/字段白名单/模式冲突/阵营过滤器/静态 `count > 1`/未登记武器检查）、导入编辑与 UTF-8 无 BOM 纯 LF 导出 |
| **预定参数** | 可视化编辑 `maps.json` 预定参数条目（`Admin`、`CertainTimes` 起止点自动展开区间如 起点 `7` 终点 `23`、`Cooldown`、`Nomination`、`Price`、`RequiredOnline` 默认 `600`、`RequiredPlayers`）并实时预览 |
| **GitHub / PR** | PAT 加密登录、自动识别 `origin`/`upstream` 与当前分支、一键「切回主分支」/「同步上游」、查看变更文件与 `git diff`、支持「丢弃选中改动」（带二次确认）、**「我的 PR」列表查看当前账号提交到主仓库的进行中/历史 PR 并支持一键检出继续修改（自动加载对应地图配置，修改后直接追加 Commit 并同步更新该 PR 标题与说明）**、基于干净上游基线隔离建分支并一键推送创建 PR |
| **翻译引擎与设置** | 配置默认翻译引擎、目标语言、请求间隔、网络代理（含连通性测试）、Git 环境检测与安装、Fork 并克隆远端配置仓库、各引擎 API 凭据及本地翻译缓存管理 |
| **外观与主题** | 深色 / 浅色 / 自定义颜色模式、8 套预设主题、5 项核心颜色拾取与实时预览 |

---

## 写入配置仓库（`2001`）规则

配置仓库根目录需包含 `sharp\configs` 与 `csgo\cfg\map-configs`。

| 产物 | 相对路径 | 处理规则 |
| --- | --- | --- |
| 地图参数 | `csgo\cfg\map-configs\<map>.cfg` | 已有则自动加载并原位更新；不存在则按 v26 模版新建 |
| 奖励配置 | `sharp\configs\rewards\<map>.jsonc` | 已有则自动加载全部关卡并原位更新；不存在则按设定关卡数新建 |
| 翻译文件 | `sharp\configs\translations\<map>.jsonc` | 已有则合并现有译文（保留 `blocked`/`countdown` 等字段）并更新 |
| Boss 血条 | `sharp\configs\bosses\<map>.jsonc` | 新地图按模版创建；已有地图无此文件时不自动生成，仅在 Boss 页修改后创建 |
| 预定参数 | `sharp\configs\maps.json` | 已有则原位更新；不存在则按字母序插入 |
| 作者列表 | `sharp\configs\mappers.json` | 填写有效 17 位 `7656...` SteamID64 时原位更新或按字母序插入 |

---

## 翻译后端说明

默认 `--provider auto`，按以下优先级自动回退：

`baidu`（已配 Key）→ `tencent`（已配 Key）→ `bing`（免 Key 默认首选）→ `youdao` → `mymemory` → `openai`（DeepSeek 等兼容接口，已配 Key）

支持在 GUI「翻译引擎与设置」中配置，也支持以下环境变量：
`BAIDU_APPID`、`BAIDU_SECRET`、`TENCENT_SECRET_ID`、`TENCENT_SECRET_KEY`、`VPKTRANSLATE_KEY`、`VPKTRANSLATE_REPO`、`VPKTRANSLATE_AUTHOR`。

---

## 命令行模式（CLI）用法

```powershell
# 查看完整参数帮助
VpkToConfigs.exe --help

# 原地翻译 jsonc
VpkToConfigs.exe ze_example.jsonc --cli

# 输出到新文件（不动原文件）
VpkToConfigs.exe ze_example.jsonc ze_example.zh.jsonc

# 试运行（不写文件，支持直接传入地图目录）
VpkToConfigs.exe "path\to\workshop_map_dir" --dry --quiet

# 仅智能提取 Boss 配置（--dry 试运行）
VpkToConfigs.exe "path\to\map_dir.vpk" --cli --bosses --dry

# 仅智能提取 EntWatch v28 神器配置并生成到本地桌面（不写入仓库；--dry 试运行）
VpkToConfigs.exe "path\to\map_dir.vpk" --cli --entwatch --dry

# 严格按 v28 CI 规范校验已有神器配置（传入 VPK 时自动交叉校验实体）
VpkToConfigs.exe "path\to\map_dir.vpk" --audit-entwatch "path\to\ze_map.jsonc"

# 指定仓库、作者与翻译后端
VpkToConfigs.exe "path\to\map_dir.vpk" --repo "path\to\cs2\2001" --author 7656119xxxxxxxxxx --provider auto
```

---

## 项目结构

```text
VpkToConfigs/
├── VpkToConfigs.csproj          # .NET 11 Windows WPF 单文件工程
├── Program.cs                   # GUI / CLI 双模式入口与全局异常日志
├── App.xaml / App.xaml.cs       # 动态主题样式资源字典
├── MainWindow.xaml / .cs        # 主窗口与九大功能标签页交互
├── ThemedDialog.xaml / .cs      # 跟随当前主题的圆角无边框自定义提示框
├── ColorPickerDialog.xaml / .cs # 内置 RGB / HEX 选色对话框
├── CliRunner.cs                 # 命令行模式执行器
├── map-config.cfg               # 嵌入式 v26 地图参数默认模版
├── bosses.jsonc                 # 嵌入式 Boss 血条默认模版
├── avatar.ico                   # 应用程序图标
└── Core/
    ├── Models.cs                # 配置、主题、代理、GitHub 与数据行绑定模型
    ├── MapExtractor.cs          # VPK / 文件夹解包与 SayText 提取（ValveResourceFormat）
    ├── EntityUnpacker.cs        # 地图全量实体块 (.vents_c) 解包至 VpkEntities JSONC 格式
    ├── BossExtractor.cs         # v3 BossHP 实体图智能提取与现有配置反查体检引擎
    ├── EntWatchExtractor.cs     # EntWatch v28 神器实体图提取、严格 CI 校验与 VPK 交叉审计引擎
    ├── SteamWorkshopService.cs  # Steam Web API 与创意工坊页面作者 SteamID64 自动查询
    ├── Translator.cs            # 多后端翻译、断行保护、标点规范化与本地原子缓存
    ├── RepoReader.cs            # 现有配置仓库解析与反序列化回填
    ├── RepoWriter.cs            # 六类配置文件生成、合并与差异预览
    ├── PreviewHighlighter.cs    # 各配置标签页点击定位与右侧实时预览高亮叠加层
    ├── PathSafety.cs            # 路径穿越防护、文件名/URL 白名单校验与原子写盘
    ├── GitService.cs            # Git 检测/校验安装、代理克隆、环境变量鉴权与干净基线隔离提交
    ├── GitHubService.cs         # GitHub REST API（用户信息、Fork、PR 查询/创建/更新）
    ├── NetworkHelper.cs         # 统一代理管理（System/None/HTTP/SOCKS5）与测速
    ├── SecretStore.cs           # Windows DPAPI 本机凭据加密、内存清零与日志脱敏
    └── ThemeManager.cs          # 深色/浅色/自定义主题引擎与 Win11 标题栏同步
```

---

## 构建与发布

### 环境要求

- Windows 10 / 11 (x64)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)（包含 `Microsoft.WindowsDesktop.App`）

### 调试构建

```powershell
dotnet build VpkToConfigs.csproj -c Release
```

### 发布自包含单文件（无需目标机器安装 .NET）

```powershell
dotnet publish VpkToConfigs.csproj -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:DebugType=none `
  -o publish
```

发布产物为 `publish/VpkToConfigs.exe`（除使用内置 Git/PR 功能需安装 Git for Windows 外，无其他外部运行时依赖）。

---

## 致谢与开发说明

- 本项目由 [@1024TzKi](https://github.com/1024TzKi) 与 **Google Gemini**（Antigravity）协作设计、开发与迭代完善。
- VPK 解析基于 [ValveResourceFormat](https://github.com/ValveResourceFormat/ValveResourceFormat)。

