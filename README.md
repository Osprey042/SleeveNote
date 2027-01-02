# Sleeve Note (Windows)

<!-- =========================================================================
  [截图与演示视频占位区块 / Screenshots & Demo Video Placeholder]
  后续可直接在此处拖入界面截图（PNG/JPG/WebP）或演示视频（MP4/GIF）：
  - 界面截图示例：![Sleeve Note 界面预览](docs/screenshot.png)
  - 演示视频示例：在 GitHub 网页编辑 README.md 时直接拖入 MP4 文件即可生成视频播放器
========================================================================== -->

面向 **Apple Music（微软商店版）+ Spotify + QQ音乐 + 网易云音乐 + 汽水音乐 + 酷狗音乐 + 酷我音乐** 的通用乐评、榜单与聆听统计桌面侧边栏伴侣（.NET 8 WPF + WebView2 + SQLite + 原生 HTML/CSS/JS）。

采用 Apple Music 原生 Liquid Glass / HIG 视觉规范（提供 **`专辑沉浸` / `深色` / `浅色`** 三套主题），自动跟随当前正在播放的客户端贴边展示，实时呈现专辑乐评、格莱美、专辑商业销量与独立的单曲多国榜单走势折线图，并精准记录个人听歌次数、聆听时长、0.1 精度评分与短评。

---

## 核心功能

### 1. 多端自动跟随与桌面交互
- **七端自动监听、窗口兜底与无缝切换**：自动识别 `Apple Music`、`Spotify`（桌面端与微软商店版）、`QQ音乐`、`网易云音乐`、`汽水音乐`、`酷狗音乐`、`酷我音乐`，播放哪端即自动跟随；内置网易云/酷狗/酷我主窗口标题兜底轮询（自动过滤桌面歌词/工具窗/品牌占位词）；统一清洗国内五端 `(Explicit)/(Clean)` 标签与 `/`、`、` 多歌手格式，任一客户端缺失专辑名时自动通过 iTunes Search API 反查补全专辑与封面。
- **高 DPI 智能贴边与 GPU 合成层动效**：支持 PerMonitorV2 高 DPI 自动吸附（过滤桌面歌词/工具窗），支持贴左 / 贴右 / 自由悬浮；主窗口最大化时切换为抽屉模式，可收起为 `10×88` 边缘细线并鼠标悬停唤起。唤起/收缩、折线图展开、弹窗抽屉与切歌采用纯 GPU 合成层动效（`transform` / `opacity` + CSS Grid `0fr -> 1fr`，不逐帧拉伸 WPF 窗口），并完整尊重系统 `prefers-reduced-motion`。
- **托盘常驻、检查更新与稳健剪贴板**：最小化到托盘后锁存不回弹，托盘左键单击即可唤起；启动后静默检测 GitHub Releases 新版本（并在设置页「检查更新」与托盘右键菜单提供手动入口）；剪贴板读写内置多轮重试与 Win32 原生兜底。

### 2. 专辑区：权威乐评、格莱美与商业销量
- **无乐评自动收起、主流流行优先榜单与板块优先级**：无可用乐评条目（如部分本土 K-Pop / J-Pop 及华语作品）时自动隐藏空乐评卡片不占位（并在参考源栏保留 `识分` / `纠偏` 快捷入口）；识别为主流商业流行曲目时自动将专辑商业与单曲榜单置顶；设置页支持通过 `↑` / `↓` 自由调整 6 大板块显示优先级并持久化保存。
- **乐评与榜单（支持阈值自动折叠 / 一键展开全部）**：
  - **Metacritic (MTC)**（含 Must-Hear 标记）、**滚石 500 大专辑（2023 版，500 专）**、**Pitchfork**（含 BNM / BNR）、**Rolling Stone**、**Slant Magazine**。
  - **AOTY 用户分**（内置 3,017 条同步分）、**RYM 用户分**（默认隐藏，可在设置中手动开启）、**MusicBrainz** 社区评分兜底。
  - **十年榜与年终榜**：MTC 00s 十年榜（50）、AOTY 10s 十年榜（50）、15 家媒体 2010s 十年榜（657 专）、AOTY 18 年年终聚合（900 条）、46 家欧美刊物 2011–2026 年终榜（10,130 专）。
- **格莱美、金曲奖与日韩权威奖项**：
  - **格莱美荣誉**：内置精选离线库（至 2026 第 68 届）并结合 Wikipedia 英文实时解析，严格排除拉丁格莱美/名人堂与未颁奖届次误判（自动去重合并同奖项条目）。
  - **台湾金曲奖**：内置第 1–37 届（1990–2026）完整官方入围与得奖库（已合并成员括号拆分记录，支持简繁体归一化、中英别名匹配、手动补录与「仅入围显示」开关）。
  - **韩国音乐奖项（方案 B 全覆盖）**：内置 **KMA（韩国大众音乐赏）** + **MMA** + **MAMA 大赏** + **GDA（金唱片奖）** 专辑与单曲核心大赏及流派奖（554 专 / 992 曲），支持韩文 / 英文 / 中文三语别名匹配。
  - **日本音乐奖项（方案 B 全覆盖）**：内置 **CD 店大赏（CDショップ大賞）** + **日本唱片大赏（日本レコード大賞）** + **MUSIC AWARDS JAPAN（MAJ）** 专辑与单曲获奖与入赏/入围明细（341 专 / 316 曲，自动去重入赏/优秀作品赏），支持日文新旧汉字 / 简体中文 / 罗马音匹配，并支持跨国作品联动（如 `aespa - Supernova` 同时呈现韩乐与 MAJ 荣誉）。
  - 设置页提供独立的「日韩奖项仅入围/入赏（未获大奖）时也标注显示」开关（默认开启）。
- **专辑商业与销量**：
  - **Billboard 200**：历史周榜走势折线图（38,314 专）与年终榜（2,924 专，多年度支持折线图）。
  - **Oricon 日本公信榜（专辑）**：内置 1991–2026 历史周冠专辑库（1,483 专，含夺冠周数与周销）+ 维基百科专辑页周榜峰值解析。
  - **IFPI 全球专辑年榜**（142 专）、**RIAA 官方认证**（2,080 专 + 实时查询）、**RIAJ 日本唱片认证**（金唱片 / 白金 / 百万，来自维基认证表）。
  - **Spotify 专辑流媒**：Kworb 累计流媒与日增（内置 Top 3,000 艺人索引，小众/独立艺人通过 Wikidata / Wikipedia / MusicBrainz 自动反查 Artist ID）。
  - **Apple Music 实时与日榜（专辑）**：支持 **AM 美区实时专辑榜 Top 200**（30 分钟缓存，Kworb 主源 + Apple RSS v2 兜底与链接）与 **AM 全球专辑日榜 Top 200**（2 小时缓存，含当日 US 位次、历史峰值与在榜天数）。
  - **HDD（Hits Daily Double）** 美区周榜/年度榜实时追踪、**ChartMasters (CSPC)** 全球销量（已内置 428 张精选，支持油猴脚本持续扩充）。

### 3. 单曲区：独立单曲榜单与交互折线图
所有周榜 / 月榜 / 日榜 / 多年度年终榜均支持**点击就地展开交互折线图**（鼠标悬停可逐点查看日期、位次与流媒）：
- **Billboard Hot 100**：历史周榜走势（32,813 曲，1958–2027）与年终榜（6,424 曲）。
- **UK 英国官方单曲周榜**：Official Charts Company 实时历史周榜走势。
- **Spotify 全球日榜 Top 200 & 单曲流媒**：12,173 曲离线峰值索引 + Kworb 实时走势（长青老歌自动切换按周历史归档折线图，完整保留真实日榜峰值与单日最高流媒）。
- **Apple Music 实时与日榜（单曲）**：支持 **AM 美区实时单曲榜 Top 200**（30 分钟缓存，Kworb 主源 + Apple RSS v2 兜底与链接）与 **AM 全球单曲日榜 Top 200**（2 小时缓存，含当日 US 位次、历史峰值、夺冠天数与在榜天数）。
- **IFPI 全球单曲年榜**（96 曲）。
- **Melon 韩国榜单（仅韩文歌曲显示）**：支持 **Melon 实时榜（TOP100 / HOT100，15 分钟缓存）与日榜 Top 100（2 小时缓存）原生直连追踪**（含位次涨跌与参考源栏 `Melon ↗` 直达）；内置 **官方 2008-07–2026-12 共 961 周历史周榜 Top 100 走势**（9,276 曲，最多 96 点抽稀）、2000–2008 早期月榜兜底（2,700 曲）与 1990–2025 年终 KPOP Top 100（共 **12,820 曲**），支持双语艺人名匹配。
- **Oricon 日本公信榜（单曲）**：内置 1967–2026 历史周冠单曲库（2,008 曲，含夺冠周数与周销），支持日文 / 英文 / 中文跨语种匹配。
- **Billboard Japan Hot 100（仅日文歌曲显示）**：内置官方 2008–2026 共 981 周历史周榜走势（20,481 曲）与 19 年年终 Top 100（1,360 曲），支持日文/罗马音艺人匹配。

### 4. 浏览器一键回环同步（油猴脚本 `v1.3.6`）
- 内置 `127.0.0.1:47832–47836` 本地回环同步服务，配合油猴脚本 [Data/apple_music_companion_sync.user.js](Data/apple_music_companion_sync.user.js)（在软件设置中可一键复制安装）：
  - **RateYourMusic (RYM)**：专辑页与榜单页评分自动同步。
  - **AlbumOfTheYear (AOTY)**：专辑页、用户评分榜（兼容新版 `90 (24K)` 全量 25/25 抓取）与双行年终榜自动同步。
  - **ChartMasters (CM)**：完整适配新版 `cmdt-table` 全球专辑总榜（`chartmasters.org/top-album/`）、艺人销量专页与单专页，支持动态翻页/筛选后自动静默同步，严格过滤单曲表误入。

### 5. 个人听歌统计、0.1 精度评分与档案备份
- 个人数据统一存放在 `%LocalAppData%\AppleMusicCompanion\`（升级覆盖程序本体不会丢失数据）：
  - `companion.db`：单曲/专辑/艺人播放次数、聆听时长、0.1 精度 10 分制评分与短评、乐评缓存（schema `v31`，Taylor Swift 等重录专辑/单曲与原版严格隔离）。
  - `aoty_overrides.json`：油猴同步与手动导入的 RYM / AOTY / ChartMasters 覆盖数据（优先级高于内置库）。
  - `live_metrics_cache.json`：Kworb / OCC / HDD / Apple Music / Melon 实时与日榜磁盘缓存（`v5`）。
  - `logs\app-YYYYMMDD.log`：按天滚动的运行诊断日志（保留 7 天，可在设置页或托盘右键菜单一键打开）。
- 支持软件内一键 **JSON / CSV 导出**、**SQLite 热备份与完整性校验恢复（自动生成 `.bak` 安全备份）** 及 **统一诊断日志 / 信息复制**。

---

## 安装与使用

### 方式一：Windows 安装包（推荐，支持控制面板卸载）
从 [GitHub Releases](https://github.com/Osprey042/SleeveNote/releases) 下载 **`SleeveNote_v1.6.0_Setup_win-x64.exe`** 双击安装即可。
- 基于 Inno Setup 6 构建，**免管理员权限**默认安装到当前用户目录，支持开始菜单、“应用和功能”标准卸载与覆盖升级。
- 安装向导提供可选的**桌面快捷方式**与**开机自动启动**（静默驻留托盘）；卸载时自动清理开机自启项，并弹窗询问是否保留 `%LocalAppData%\AppleMusicCompanion\` 中的个人听歌数据与评分（默认保留）。
- 若系统缺少 Microsoft Edge WebView2 Runtime，启动时会自动弹出中文引导并可一键前往微软官网下载。

### 方式二：便携免安装压缩包（解压即用）
从 [GitHub Releases](https://github.com/Osprey042/SleeveNote/releases) 或 `release\` 目录获取 **`SleeveNote_v1.6.0_win-x64-standalone.zip`**，解压到独立文件夹后双击 **`SleeveNote.exe`** 即可运行。
- 已内置完整的 **.NET 8 Desktop Runtime**（`--self-contained true`），Windows 10 / 11 64 位系统开箱即用，无需额外安装 .NET 框架。
- 包内自带 **`uninstall.cmd`**（调用 `uninstall.ps1`）一键卸载清理工具：可结束运行进程、清理开机自启注册表项，并交互询问是否保留个人听歌数据（默认保留）。
- 若已安装 .NET 8 Desktop Runtime，也可选用体积更小的框架依赖版 `release\SleeveNote_v1.6.0_win-x64.zip`。

> **公开 Beta 说明**：当前版本尚未进行商业代码签名。下载运行可能触发 Windows SmartScreen 未知发布者提示，可通过随附的 `release\SHA256SUMS.txt` 核对安装包、压缩包与 `SleeveNote.exe` 哈希后选择“仍要运行”。

### 方式三：从源码编译、测试与打包（需 .NET 8 SDK）
```powershell
# 1. 如未安装 .NET 8 SDK，可先安装：
winget install Microsoft.DotNet.SDK.8

# 2. 直接编译并运行（Release）
.\build.ps1

# 3. 运行核心逻辑冒烟测试（重录分离、榜单匹配、更新检测、TCP 同步、状态机与 SQLite）
.\build.ps1 -Mode test

# 4. 仅发布到 dist\（默认框架依赖版；加 -SelfContained 生成内置 .NET 运行时版，并自动带入 uninstall.cmd）
.\build.ps1 -Mode publish
.\build.ps1 -Mode publish -SelfContained

# 5. 同步发布到 dist\ 与 release\（若本机已安装 Inno Setup 6 会自动编译 Setup.exe）
.\build.ps1 -Mode release                                # 轻量框架依赖版
.\build.ps1 -Mode release -SelfContained                 # 便携独立版 + 可选安装包（推荐分发）
.\build.ps1 -Mode release -SelfContained -RequireInstaller # 强制要求生成 Inno Setup 安装包（CI 使用）
```


### 离线榜单库更新脚本（`scripts/`）
仓库内提供各榜单离线库的同步构建脚本，可按需重新抓取更新 `Data\` 下的 JSON 数据：
- `sync_bb200.ps1` / `sync_hot100.ps1` / `sync_bb_yearend.ps1`：Billboard 200 / Hot 100 周榜与年终榜
- `sync_spotify_daily.ps1` / `sync_kworb_artists.ps1`：Spotify 全球日榜索引与 Kworb 艺人索引
- `sync_melon_charts.ps1`：Melon 官方历史周榜（2008–至今，支持 `-Incremental` 增量缓存）、早期月榜兜底与年终榜
- `sync_bbjapan_charts.ps1`：Billboard Japan Hot 100 历史周榜与年终榜
- `sync_oricon_charts.ps1`：Oricon 日本公信榜历史周冠专辑（1991–2026）与单曲（1967–2026）
- `sync_ifpi_charts.ps1` / `sync_riaa_albums.ps1` / `sync_rs500_2023.ps1` / `sync_yearends.ps1` / `sync_decade_2010s.ps1` / `sync_user_scores.ps1` / `sync_gma_awards.ps1` / `sync_kr_awards.ps1` / `sync_jp_awards.ps1` / `sync_grammy_details.ps1`
