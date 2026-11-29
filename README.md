<div align="center">

# MiHomeHub

**把米家设备管得又好看、又好用的桌面控制中心**

深色玻璃拟态 · 深浅双主题 · 十二张数据卡 · 可视化自动化 · 桌面组件 · 摄像头实时画面

[![License](https://img.shields.io/badge/license-GPL--3.0--only-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/Feiyudevs/MiHomeHub?color=27ae60&label=release)](https://github.com/Feiyudevs/MiHomeHub/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com)
[![Avalonia](https://img.shields.io/badge/Avalonia-11.3-8B44D0.svg)](https://avaloniaui.net)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20macOS-0078D4.svg)](#快速开始)
[![Build](https://github.com/Feiyudevs/MiHomeHub/actions/workflows/build.yml/badge.svg)](https://github.com/Feiyudevs/MiHomeHub/actions/workflows/build.yml)
[![Sponsor](https://img.shields.io/badge/Sponsor-%E2%9D%A4-ff5e8a)](docs/SPONSOR.md)

基于 **Avalonia 11 + .NET 10** 原生构建，不是套壳、不是 Web 页面包装——一套 C# 代码同时产出 Windows 与 macOS。
扫码登录即可接管你的全部米家设备——灯、空调、窗帘、开关、传感器、音箱、摄像头、场景与自动化。

</div>

<p align="center">
  <img src="docs/screenshots/hero.jpg" alt="MiHomeHub 控制中心与桌面组件同屏" width="100%">
  <br>
  <sub>控制中心与桌面组件同屏：主界面看全屋，桌面上的分区、空调、监控、媒体与数据卡随手可控</sub>
</p>

## 为什么是 MiHomeHub

市面上不缺米家第三方客户端，缺的是**既好看又能真的把设备管全**的那一个。
MiHomeHub 的取舍很明确：视觉不将就，控制不打折。

### 界面是设计出来的，不是拼出来的

- **深色 / 浅色双主题共享同一套玻璃拟态语言**——半透明卡片、分层圆角、克制的光影，不是简单地反色，而是两套各自成体系的配色。
- **无边框窗口 + 自定义标题栏**，标题栏与内容区无缝衔接，没有系统灰边和丑陋的原生控件。
- **每台设备自动拉取真机产品图**，矢量图标兜底：灯带、筒灯、磁吸格栅灯、网关、电视，一眼可辨，而不是清一色的通用图标。
- **图标可以自己换**：房间、场景、设备都能贴 SVG 或选 PNG，SVG 还能统一改色；不换也能用那套按语义画好的线稿——灯按开灯 / 关灯 / 灯带拆开，窗帘、空调、清洁、观影、电竞各有各的图形。
- **统一的动效与状态反馈**：场景卡悬停浮起、设备卡电源键由灰转紫、抽屉从右侧滑入，点哪里都有回应。

### 数据不再是摆设

- **首页「数据看板」**：温度、湿度、用电、用水、用气、水质、体重七张带曲线的大卡，加 PM2.5、PM10、甲醛、TVOC、二氧化碳五张空气小卡——一共十二张，一屏读完整个家。
- **每张卡都能换口径**：时间范围从今日逐小时到近一年，数据源可按房间或单台设备切；曲线、柱状、点阵各有各的画法，悬停能看到某一刻的具体数值。
- **编辑就在看板上**：逐张开关、拖动排序、调更新频率，「＋首页」「＋桌面」两枚开关决定这张卡出现在哪；全部关掉时整块收起，设置里随时叫回来。
- **没设备也不空着**：没有对应设备的卡片先铺一份示例预览，鼠标移入才浮出「预览」标识，接入设备后自动换成真实读数。
- **同一套数据卡还能钉到桌面**：十二张卡一一对应，大小、底色、外观与首页同源，曲线和读数跟着设备走。

### 控制齐全，不挑型号

- **常用品类做深**：灯的亮度 / 色温 / 模式，空调的模式 / 温度 / 风速 / 摆风，窗帘的开合 / 暂停 / 百分比，**风扇的挡位 / 无级调速 / 摆风 / 模式**，开关插座、传感器、环境读数、耗材寿命；空调、浴霸这类只报累计电量的设备还能按本次开机折算平均功率。
- **摄像头**：设备本身照常控制（开关、侦测、耗材读数全走云端属性）；**实时画面**由程序内置的画面源（[go2rtc](https://github.com/AlexxIT/go2rtc)）在局域网直连摄像机取流，再由程序自己解开——不开浏览器、不装播放器、不依赖系统 HEVC 组件（Windows 走随包软解，macOS 走系统 VideoToolbox）。画面里能听声音、能**截图存 PNG**、能**按原始码流录像存 MP4**（有声音的再存一份同名 WAV）、能**弹出独立窗口放大看**，带云台的机型还能用方向键转镜头。
- **监控能上桌面**：桌面监控卡直接播实时画面，多台摄像头可以各摆一张，各自播放 / 停止 / 静音；门锁猫眼、带摄像头的家庭屏也能在内置画面里看。
- **冷门型号也能控**：面板按设备自己的能力自动生成——该出现滑杆就滑杆，该出现下拉就下拉，新买的设备不用等适配，**不为单个型号写死**。
- **设备组与组内成员**（灯组、开关组）一起开关，组里任何一台状态变了都会同步；单盏灯也能查出它所在灯组的场景和自动化。
- **小爱音箱**：语音指令下发、音量与播放控制，正在播放的曲目、封面、进度和队列都能在主界面浮层与桌面媒体卡里看到。

### 自动化一直做到桌面

- **场景 / 自动化可视化编辑**：改名、启停、改图标、**拖拽调整执行顺序**、增删动作，触发条件与状态条件都能改，改完直接写回米家云端，手机 App 同步生效——不是在本地做假动作。
- **桌面组件不是一张卡，是一层桌面**：设备分区、媒体、空调、监控、数据卡五类，跨房间混着摆，多块屏分别记住位置和大小，不打开主界面也能控制。
- **摆得乱也能一键收**：智能排序把同类型分区聚在一起、大卡在前、按设定方向一列列铺；排列规则可以指定优先屏和起排方向，换分辨率、拔插屏后仍认得出来。
- **全局快捷键**：一条组合键按顺序执行一串控制动作，比如「关灯 + 关空调 + 拉窗帘」，窗口收进托盘后照样生效。
- **托盘常驻 + 快捷菜单 + 开机自启**：开机默认静默进托盘，不打断登录后的第一件事；需要时再叫出界面。
- **更新在应用里完成**：发现新版本时标题栏提示，看更新说明、下载、安装一条龙，Windows 与 macOS 各走各的通道。

### 流畅靠架构，不靠祈祷

- **滚动时不重建**：整屏设备卡滑动是复用而不是反复创建，五十多台设备的房间照样跟手。
- **首屏不等网络**：启动先用上次的设备快照把界面铺满，再在后台悄悄刷新——不用对着转圈等。
- **重活都在后台**：真机产品图、设备能力、数据曲线都在后台算好再上屏，鼠标和动画不受牵连。
- **一个 exe 就够**：Windows 单文件自包含，不用装 .NET 运行时，双击即用。
- **轻量常驻**：主窗口收进托盘时，整个界面是被**卸下**而不是藏起来，桌面只留卡片，内存回落到几兆 —— 详见[资源占用](#资源占用)。

## 界面

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/home-dark.png" alt="深色主题首页"><br>
      <sub><b>深色主题</b> · 数据看板、房间导航与设备卡</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/home-light.png" alt="浅色主题首页"><br>
      <sub><b>浅色主题</b> · 同一套布局，完全不同的呼吸感</sub>
    </td>
  </tr>
</table>

<p align="center">
  <img src="docs/screenshots/scene-editor.png" alt="自动化编辑" width="880">
  <br>
  <sub><b>自动化编辑</b> · 触发条件、状态条件与执行顺序同屏，改完直写云端</sub>
</p>

## 桌面组件

主界面之外还有一层：把设备、场景、空调、摄像头和仪表**钉到桌面本身**，不打开窗口也能随手控制。
卡片是半透明的，壁纸的颜色会从底下透上来——和系统长在一起，而不是桌面上多了一块板子。

<p align="center">
  <img src="docs/screenshots/desktop-widgets.jpg" alt="桌面组件：数据卡、媒体、分区、空调与监控" width="880">
  <br>
  <sub><b>桌面组件</b> · 数据卡 + 媒体 + 设备分区 + 空调 + 监控，随壁纸透光的玻璃拟态</sub>
</p>

- **五类卡片，各管一摊**：设备分区放开关与场景，媒体分区管音箱，空调分区调温度与风速，监控分区看实时画面，数据卡把十二个指标单独拎出来。
- **一张卡就是一处置物架**：放什么自己挑，客厅的灯可以和书房的空调摆进同一张卡，不必按房间分组。
- **开着几个，一眼看到**：标题栏的 `6/8` 是「当前开着 6 个 / 共 8 个」——扫一眼就知道有没有忘了关的灯。传感器的温度湿度直接印在设备行上，掉线的设备灰下去并标「离线」。
- **开关就在格子上**：灯、插座、窗帘、空调直接点；空调卡在温度环里加减，模式与风速排成一行；监控卡点播放才取流，关掉即停。
- **尺寸随你拖**：四条边、四个角都能按住改大小，拖过就记住；各组件保留一档最小尺寸，拖不出畸形比例。
- **摆乱了一键收**：右键「一键智能排序」按类型聚拢、从设定方向一列列铺满；「排列规则」还能指定优先屏与起排方向，多屏也整齐。
- **外观统一可调**：底色浓度、纸白卡面、图标颜色（预设色或调色盘取 HEX），换完立刻落到桌面。
- **贴着桌面，不挡路**：默认嵌在壁纸层，开别的窗口不会被它挡着；需要时点图钉浮到最前，再点一次放回桌面。Windows 双击桌面即可隐藏 / 恢复，macOS 用默认 `Alt+Cmd+D`。

## 资源占用

界面做得厚，不代表要吃得重。

- **前台也不重**：上百台设备、几十张卡片的房间照样轻快，不靠堆控件堆出来的华丽。
- **后台只留几兆**：收进托盘时主界面整个被卸下，桌面上只剩卡片那一小份 UI，挂着不心疼。
- **空闲会自己瘦下来**：滚动停下、切页之后、闲置一阵，都会把已经释放的东西还回去，高峰过后自动回落。
- **不拿流畅度换内存**：拖滚动条、切页动画期间一律不整理内存，宁可晚一点回收。

## 功能一览

| 分类 | 能力 |
| --- | --- |
| 账号 | 扫码登录、免扫码一键登录（沿用本机已保存的登录状态）、退出登录、多家庭切换 |
| 设备 | 房间分组、全局搜索、设备详情抽屉、状态轮询、离线标记、耗材与环境读数、手动归房间、设备 / 房间 / 场景自定义图标 |
| 控制 | 灯 / 空调 / 窗帘 / 风扇 / 摄像头属性 / 开关插座面板，没适配过的型号也能自动生成控制项，设备组统一开关，空调运行功率估算 |
| 数据看板 | 温度、湿度、用电、用水、用气、水质、体重七张大卡 + PM2.5、PM10、甲醛、TVOC、二氧化碳五张小卡，范围与来源切换，编辑 / 排序 / 更新频率，一键投到桌面 |
| 摄像头 | 内置取流与解码、云台方向键、声音、截图 PNG、录像 MP4 + WAV、独立放大窗、桌面监控卡、电池电量提示 |
| 场景 | 手动执行、可视化编辑（触发条件 / 状态条件 / 启停 / 排序 / 增删动作）、与米家云端双向同步 |
| 快捷键 | 全局组合键按顺序执行控制卡片，窗口收进托盘后仍然生效 |
| 语音与音乐 | 小爱音箱语音指令、音量与播放控制、曲目封面与进度、播放队列切换 |
| 桌面 | 设备分区 / 媒体 / 空调 / 监控 / 数据卡五类组件，多显示器、智能排序、排列规则、任意改尺寸、外观自定义 |
| 外观 | 深浅双主题、纸白卡面、图标颜色与底色浓度、侧栏图标风格、硬件加速开关 |
| 更新 | 应用内检查更新、一键下载安装，Windows 与 macOS 分架构各走独立通道 |

## 技术栈

| 项目 | 内容 |
| --- | --- |
| UI | Avalonia 11.3.9（Themes.Fluent、Svg.Skia） |
| 运行时 | .NET 10；Windows `win-x64` 自包含单文件，macOS `osx-x64` / `osx-arm64` |
| MVVM | CommunityToolkit.Mvvm 8.4.0 |
| 二维码 | QRCoder 1.6.0 |
| 摄像头 | 内置 go2rtc 画面源（按平台分份）+ 平台解码（Windows 随包软解 / macOS VideoToolbox） |
| 构建 / 打包 | Windows：`build.cmd`、`package.cmd`、Inno Setup 6；macOS：`build/macos/*.sh`、`.dmg` |

性能相关的几处关键设计：

- 编译绑定 + 虚拟化网格（`VirtualizingAdaptiveGridPanel` / `RecyclingItemsControl`），复用卡片而非每次重建
- 缓存优先渲染，网络请求与曲线计算异步补齐
- 设备图标与 MIoT 规格分离加载，失败自动降级到矢量图标
- 后台驻留时卸载界面树并归还内存（`MemoryTrimmer`），空闲与滚停自动整理，避让滚动和动画
- 发布不做裁剪：界面绑定与数据序列化依赖运行时反射，裁掉会让界面变空壳（因此以体积换稳定）

## 目录

```
MiHomeHub/
├── MiHomeHub.csproj / Program.cs / App.axaml(.cs)
├── Assets/          # 矢量图标、程序图标与按平台的摄像头画面源
├── Controls/        # 自定义控件（虚拟化网格、拖拽排序、浮层等）
├── Converters/      # XAML 值转换器
├── Themes/          # 画笔、模板与样式
├── Models/          # 设备、场景、规格、桌面组件与设置等模型
├── Services/        # 登录与加解密、云端 API、规格/图标、缓存、托盘、摄像头与桌面钩子
│   └── MacOS/       # AppKit / CoreGraphics / Carbon 的薄封装
├── ViewModels/      # MVVM 视图模型（按功能拆分 partial）
├── Views/           # AXAML 视图与 code-behind
├── build/macos/     # macOS 打包脚本、Info.plist、DMG 背景
├── docs/            # 构建与技术文档、社区文档、界面截图
├── installer/       # Inno Setup 脚本
├── scripts/         # 编译、发布、打包与 GitHub Release 脚本
└── .github/         # CI、issue 模板与赞助入口（FUNDING.yml / sponsor）
```

## 快速开始

不愿编译的话，直接下载现成的：**[最新版安装包](https://github.com/Feiyudevs/MiHomeHub/releases/latest)**
（Windows 安装包约 53 MB，双击安装，免管理员、装到当前用户目录；装好就是自包含单文件，不需要 .NET 运行时）。下载后可对照 Release 说明核对 SHA256。

想自己编译：Windows x64、.NET 10 SDK（版本由 `global.json` 固定为 `10.0.301`，允许 `latestPatch`）。
仅生成安装包时需要 Inno Setup 6。

```bat
build.cmd                  :: 编译 + 单文件发布 + 启动
build.cmd -NoRun           :: 只编译
package.cmd                :: 按当前版本打包（exe + 安装包 + SHA256）
package.cmd -Bump patch    :: 升版本后打包
package.cmd -SkipInstaller :: 只出单文件 exe
```

产物：`publish\sc-win-x64\MiHomeHub.exe`（启动与回归的固定路径）、
`publish\release\<版本>\`（发版目录）。完整流程见 [docs/一键编译与打包.md](docs/一键编译与打包.md)。

> 只运行 publish 产物，不要运行 `bin\Release` 下的中间产物（裁剪与自包含行为不一致）。
> 应用为托盘常驻，关闭窗口只收进托盘；发布脚本会精确结束占用发布 exe 的旧实例。

等价的 PowerShell 入口：`.\scripts\build.ps1 [-NoRun]`、`.\scripts\release.ps1 [-Bump patch] [-SkipInstaller]`。

macOS 版直接看下一节，两条命令就能出 `.app` 与 `.dmg`。

## macOS 版

同一套 C# / .NET 10 + Avalonia 代码也能编出 macOS 版，Windows 端一行代码不用改：
设备控制、数据看板、桌面分区组件（设备 / 媒体 / 空调 / 监控）、全局快捷键、托盘菜单、开机自启、
摄像头实时画面与更新检查都可用。
macOS 专用的部分收在 `Services/MacOS/`（AppKit / CoreGraphics / Carbon 的薄封装），
Windows 专用的部分收在 `Services/Setup/` 与 `Services/DesktopEmbed.cs` 等处，
两边用 `OperatingSystem.IsWindows()` / `IsMacOS()` 分开，不互相牵扯。

自己编一份：

```bash
git clone https://github.com/Feiyudevs/MiHomeHub.git
cd MiHomeHub
bash build/macos/publish-test-build.sh          # 两个架构一起出：osx-arm64 + osx-x64
bash build/macos/publish-test-build.sh --rid osx-arm64   # 只出 Apple Silicon
```

脚本会出 `.app` 与 `.dmg`（`output/macos-build-next/<rid>/`），并校验包内版本戳与当前提交一致。
产物是自签（未公证）的，第一次打开需要放行：右键点 app 或 dmg →「打开」→ 再点「打开」，
或在「系统设置 → 隐私与安全性」里点「仍要打开」。

macOS 上有几处和 Windows 不一样，都是有意为之：

- **桌面分区组件**贴的是访达桌面那一层（比访达图标层高一层、比普通窗口低），
  不抢焦点、点它不会把正在用的窗口顶掉；毛玻璃走系统 `NSVisualEffectView`，圆角与卡片同为 20px。
- **全局快捷键**走系统的 `RegisterEventHotKey`，不需要「辅助功能」权限，可以同时注册多条；
  录制组合键时才可能用到 `CGEventTap`，没授权也能在设置窗口里直接按键录入。
- **开机自启**用 `~/Library/LaunchAgents` 下的 launchd 任务；写入失败（比如目录被锁）
  不会带崩启动，只在设置页写明原因。
- **更新**读按架构分开的 `update-macos-<rid>.json`，与仓库根目录里给 Windows 用的 `update.json`
  是两条互不干扰的通道。
- **桌面组件的浮层**（菜单、下拉、音量条）改成固定深色底：Mac 上抓不到桌面画面做磨砂，
  与其透出壁纸，不如铺一块实心底，观感仍是同一套墨色玻璃。

这一版还没适配 macOS 的只剩 **桌面数据卡**（首页数据看板里的卡片投不到桌面），入口在 Mac 上不显示，其余功能不受影响；
家庭屏 6 这类要先唤醒麦克风的设备，Mac 上暂时只有画面、没有声音，声音键会置灰。

## 使用

1. 运行 `publish\sc-win-x64\MiHomeHub.exe`。
2. 首次在设置 → 账号中点「获取二维码」，用米家 App 扫码登录。
3. 登录后自动同步家庭、房间、设备与场景；后续启动可一键登录。

登录凭证保存在 `%APPDATA%\Feiyu\MiHomeHub\auth.json`，以 Windows DPAPI 加密（仅当前用户可解密）；
macOS 同一份文件在 `~/Library/Application Support/Feiyu/MiHomeHub/`，以本机密钥派生的 AES-256-GCM 加密
（换机器解不开，也不写系统钥匙串）。**不要提交或分享**，详见 [SECURITY.md](docs/SECURITY.md)。

### 匿名使用统计（默认开启，可关闭）

Windows 在安装界面的「匿名使用统计」勾选决定初始开关（默认勾选）；macOS 没有安装引导，首次运行默认开启。
开关在「设置 → 隐私」里，随时可以关掉，关掉后不会产生任何上报请求。开启后只上报以下事件，用于判断版本分布、控制可靠性与更新链路健康度：

- `app_launch`：启动（附版本、平台、是否静默启动）
- `mijia_login`：登录方式（auto / quick / qr）与结果
- `devices_loaded`：设备数量区间（0 / 1-5 / 6-20 / 20+）与加载耗时
- `device_control`：控制设备类别（light / air-conditioner / curtain …）与成败、耗时；成功的那几次按会话合批上报（一条事件里的 `_merge_n` 就是实际操作次数），失败逐条上报
- `scene_run`：执行场景的成败与耗时
- `update_check` / `update_download` / `update_install`：更新通道、结果

**不会上报**：账号、昵称、家庭与设备名称、设备 did、令牌、米家服务器地址、IP 之外的地理位置。
设备标识是本机随机 UUID（`telemetry.json` 里的 `deviceId`），与硬件无关，删掉该文件即重置。

## 文档

- [构建与打包](docs/一键编译与打包.md)
- [贡献指南](docs/CONTRIBUTING.md)
- [贡献者行为准则](docs/CODE_OF_CONDUCT.md)
- [安全说明](docs/SECURITY.md)

## 支持这个项目

MiHomeHub 是业余时间一台设备一台设备调出来的：没有团队、没有广告，也没有内购和付费墙，所有功能免费、源码按 GPL-3.0 全开。
如果它确实帮你把家里那堆灯、空调和场景管顺了，可以扫码请作者喝杯咖啡——金额随意，不打赏也照样用，不会少任何功能。

<table>
  <tr>
    <td width="50%" align="center">
      <img src=".github/sponsor/alipay.jpg" alt="支付宝赞赏码" width="300"><br>
      <b>支付宝</b><br>
      <sub>扫码转账，金额随意</sub>
    </td>
    <td width="50%" align="center">
      <img src=".github/sponsor/wechat.png" alt="微信赞赏码" width="300"><br>
      <b>微信</b><br>
      <sub>扫码赞赏，可附一句留言</sub>
    </td>
  </tr>
</table>

一分钱不花也能帮上忙：给仓库点一颗 Star、在 [Issues](https://github.com/Feiyudevs/MiHomeHub/issues) 里报一个能复现的问题、或者推荐给同样在折腾米家的朋友。
完整说明与其它支持方式见 [赞助页](docs/SPONSOR.md)。

## 致谢

感谢以下开源项目：

- **[Do1e/mijia-api](https://github.com/Do1e/mijia-api)** —— 米家云端 API 的 Python 实现，本项目的登录、签名与加解密流程移植自该项目。
- **[AlexxIT/go2rtc](https://github.com/AlexxIT/go2rtc)** —— 局域网取流用的画面源，本项目按平台内置一份，用于摄像头实时画面。

上游以 GNU GPL v3 发布，移植部分同样依 GPL-3.0 提供，版权归原作者所有。完整版权声明见 [NOTICE](NOTICE)。

## 许可证

GNU General Public License v3（`GPL-3.0-only`）。许可证全文见 [LICENSE](LICENSE)，
移植代码来源与版权声明见 [NOTICE](NOTICE)。

依据 GPL-3.0 第 6 节：分发本项目的可执行文件（单文件 exe、安装包、dmg）时，
对应版本的完整源代码可通过仓库 https://github.com/Feiyudevs/MiHomeHub 获取，
每个发布版本均以 Git 标签（如 `v1.0.0`）固定，标签上的源码即对应二进制的构建来源，
标签与源码将长期保留。本项目不附加任何超出 GPL-3.0 的限制条款。

---

<div align="center">
<sub>本项目与小米科技无隶属关系，米家、小米为小米科技有限责任公司商标。</sub>
</div>
