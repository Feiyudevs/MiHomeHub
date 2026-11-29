<div align="center">

# MiHomeHub

**把米家设备管得又好看、又好用的 Windows 桌面控制中心**

深色玻璃拟态 · 深浅双主题 · 全屋设备与场景尽在掌握 · 可视化自动化编辑 · 轻量常驻，后台仅几兆

[![License](https://img.shields.io/badge/license-GPL--3.0--only-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/Feiyudevs/MiHomeHub?color=27ae60&label=release)](https://github.com/Feiyudevs/MiHomeHub/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com)
[![Avalonia](https://img.shields.io/badge/Avalonia-11.3-8B44D0.svg)](https://avaloniaui.net)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D4.svg)](#快速开始)
[![Build](https://github.com/Feiyudevs/MiHomeHub/actions/workflows/build.yml/badge.svg)](https://github.com/Feiyudevs/MiHomeHub/actions/workflows/build.yml)
[![Sponsor](https://img.shields.io/badge/Sponsor-%E2%9D%A4-ff5e8a)](docs/SPONSOR.md)

基于 **Avalonia 11 + .NET 10** 原生构建，不是套壳、不是 Web 页面包装——代码一套到底，架构跨平台，当前发布 Windows x64。
扫码登录即可接管你的全部米家设备——灯、空调、窗帘、开关、传感器、音箱、场景与自动化。

</div>

<p align="center">
  <img src="docs/screenshots/home-dark.png" alt="MiHomeHub 深色主题首页" width="880">
  <br>
  <sub>深色主题 · 首页总览：房间导航、环境读数、设备概览与场景快捷入口</sub>
</p>

## 为什么是 MiHomeHub

市面上不缺米家第三方客户端，缺的是**既好看又能真的把设备管全**的那一个。
MiHomeHub 的取舍很明确：视觉不将就，控制不打折。

### 界面是设计出来的，不是拼出来的

- **深色 / 浅色双主题共享同一套玻璃拟态语言**——半透明卡片、分层圆角、克制的光影，不是简单地反色，而是两套各自成体系的配色。
- **无边框窗口 + 自定义标题栏**，标题栏与内容区无缝衔接，没有系统灰边和丑陋的原生控件。
- **每台设备自动拉取真机产品图**，矢量图标兜底：灯带、筒灯、磁吸格栅灯、网关、电视，一眼可辨，而不是清一色的通用图标。
- **统一的动效与状态反馈**：场景卡悬停浮起、设备卡电源键由灰转紫、抽屉从右侧滑入，点哪里都有回应。
- 场景卡按语义着色——电竞是紫、温馨是红、清洁是青，一眼扫过去就知道该点哪个。

### 流畅靠架构，不靠祈祷

- **滚动时不重建**：整屏设备卡滑动是复用而不是反复创建，五十多台设备的房间照样跟手。
- **首屏不等网络**：启动先用上次的设备快照把界面铺满，再在后台悄悄刷新——不用对着转圈等。
- **重活都在后台**：真机产品图、设备能力都在后台加载好再上屏，鼠标和动画不受牵连。
- **一个 exe 就够**：单文件自包含，不用装 .NET 运行时，双击即用。
- **轻量常驻**：主窗口收进托盘时，整个界面是被**卸下**而不是藏起来，桌面只留卡片，内存回落到几兆 —— 详见[资源占用](#资源占用)。

### 控制齐全，不挑型号

- **常用品类做深**：灯的亮度 / 色温 / 模式，空调的模式 / 温度 / 风速 / 摆风，窗帘的开合 / 暂停 / 百分比，**风扇的挡位 / 无级调速 / 摆风 / 模式**，开关插座、传感器、环境读数、耗材寿命。
- **摄像头**：设备本身照常控制（开关、侦测、耗材读数全走云端属性）；**实时画面**由程序内置的画面源（[go2rtc](https://github.com/AlexxIT/go2rtc)）在局域网直连摄像机取流，再由程序自己解开铺在详情页 / 桌面监控卡里——不开浏览器、不装播放器、不依赖系统 HEVC 组件（Windows 走随包软解，macOS 走系统 VideoToolbox）。米家云端接口不含视频流，画面必须走局域网 P2P，排查说明见 `docs/摄像头与风扇兼容.md`。
- **冷门型号也能控**：面板按设备自己的能力自动生成——该出现滑杆就滑杆，该出现下拉就下拉，新买的设备不用等适配，**不为单个型号写死**。
- **设备组与组内成员**（灯组、开关组）一起开关，组里任何一台状态变了都会同步；单盏灯也能查出它所在灯组的场景和自动化。
- **小爱音箱**：语音指令下发、音量与播放控制。

### 功能强大，一直做到自动化编辑

- **场景 / 自动化可视化编辑**：改名、启停、**拖拽调整执行顺序**、增删动作，改完直接写回米家云端，手机 App 同步生效——不是在本地做假动作。
- **设备详情抽屉**：控制项与关联的智能场景、自动化清单同屏呈现，并标注「场景 / 控制 / 仅本机」来源，不用再回手机翻。
- **全局搜索、房间分组、多家庭切换**，设备再多也能三步之内找到。
- **桌面分区卡片**：把常用设备与场景贴到桌面，可以跨房间混着摆，多块屏幕都能放——不打开主界面也能控制，详见[桌面组件](#桌面组件)。
- **托盘常驻 + 快捷菜单 + 开机自启**，深浅主题与外观细节可调。

## 界面

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/home-light.png" alt="浅色主题首页"><br>
      <sub><b>浅色主题</b> · 同一套布局，完全不同的呼吸感</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/device-drawer.png" alt="设备控制抽屉"><br>
      <sub><b>设备抽屉</b> · 亮度色温滑杆 + 关联场景清单</sub>
    </td>
  </tr>
</table>

<p align="center">
  <img src="docs/screenshots/scene-editor.png" alt="场景编辑" width="880">
  <br>
  <sub><b>场景编辑</b> · 执行顺序可拖拽，逐条动作带设备图标，改完直写云端</sub>
</p>

## 桌面组件

主界面之外还有一层：把常用的设备、场景和音箱**钉到桌面本身**，不打开窗口也能随手控制。
卡片是半透明的，壁纸的颜色会从底下透上来——和系统长在一起，而不是桌面上多了一块板子。

<p align="center">
  <img src="docs/screenshots/desktop-widgets.jpg" alt="桌面分区卡片：设备分区卡与音箱播放卡" width="880">
  <br>
  <sub><b>桌面组件</b> · 设备分区卡 + 音箱播放卡，随壁纸透光的玻璃拟态</sub>
</p>

- **一张卡就是一处置物架**：放什么自己挑，客厅的灯可以和书房的空调摆进同一张卡，不必按房间分组。
- **开着几个，一眼看到**：标题栏的 `6/8` 是「当前开着 6 个 / 共 8 个」——扫一眼就知道有没有忘了关的灯。
  传感器的温度湿度直接印在设备行上，掉线的设备灰下去并标「离线」，不用点进去猜。
- **标题栏就几个按钮**：置顶、折叠 / 展开、添加设备或场景、分区菜单；点标题还能直接改名。
- **开关就在格子上**：灯、插座、窗帘、空调直接点，不用先进详情页。
- **音箱单独一张卡**：换哪台音箱、播放与暂停、上一首 / 下一首、音量，都在手边。
- **贴着桌面，不挡路**：默认嵌在壁纸层，开别的窗口不会被它挡着；需要时点图钉浮到最前，再点一次放回桌面。
- **多屏也能摆**：分区记住自己在哪块屏、摆在什么位置，重开还原。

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
| 设备 | 房间分组、全局搜索、设备详情抽屉、状态轮询、离线标记、耗材与环境读数 |
| 控制 | 灯 / 空调 / 窗帘 / 风扇 / 摄像头属性 / 开关插座面板，没适配过的型号也能自动生成控制项，设备组统一开关 |
| 场景 | 手动执行、可视化编辑（启停 / 排序 / 增删动作）、与米家云端双向同步 |
| 语音 | 小爱音箱语音指令、音量与播放控制 |
| 桌面 | 多显示器分区卡片、拖拽排序、托盘快捷菜单、开机自启 |
| 外观 | 深浅双主题、侧栏图标风格等外观选项，设置会记住 |

## 技术栈

| 项目 | 内容 |
| --- | --- |
| UI | Avalonia 11.3.9（Themes.Fluent、Svg.Skia） |
| 运行时 | .NET 10，`win-x64` 自包含单文件发布 |
| MVVM | CommunityToolkit.Mvvm 8.4.0 |
| 二维码 | QRCoder 1.6.0 |
| 构建 / 打包 | `build.cmd`、`package.cmd`、Inno Setup 6 |

性能相关的几处关键设计：

- 编译绑定 + 虚拟化网格（`VirtualizingAdaptiveGridPanel` / `RecyclingItemsControl`），复用卡片而非每次重建
- 缓存优先渲染，网络请求异步补齐
- 设备图标与 MIoT 规格分离加载，失败自动降级到矢量图标
- 后台驻留时卸载界面树并归还内存（`MemoryTrimmer`），空闲与滚停自动整理，避让滚动和动画
- 发布不做裁剪：界面绑定与数据序列化依赖运行时反射，裁掉会让界面变空壳（因此以体积换稳定）

## 目录

```
MiHomeHub/
├── MiHomeHub.csproj / Program.cs / App.axaml(.cs)
├── Assets/          # 矢量图标与程序图标
├── Controls/        # 自定义控件（虚拟化网格、拖拽排序、浮层等）
├── Converters/      # XAML 值转换器
├── Themes/          # 画笔、模板与样式
├── Models/          # 设备、场景、规格、设置等模型
├── Services/        # 登录与加解密、云端 API、规格/图标、缓存、托盘与桌面钩子
├── ViewModels/      # MVVM 视图模型（按功能拆分 partial）
├── Views/           # AXAML 视图与 code-behind
├── docs/            # 构建与技术文档、社区文档、界面截图
├── installer/       # Inno Setup 脚本
├── scripts/         # 编译、发布、打包与 GitHub Release 脚本
└── .github/         # CI、issue 模板与赞助入口（FUNDING.yml / sponsor）
```

## 快速开始

不愿编译的话，直接下载现成的：**[最新版安装包](https://github.com/Feiyudevs/MiHomeHub/releases/latest)**
（约 52 MB，双击安装，免管理员、装到当前用户目录；装好就是自包含单文件，不需要 .NET 运行时）。下载后可对照 Release 说明核对 SHA256。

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

## macOS 版

同一套 C# / .NET 10 + Avalonia 代码也能编出 macOS 版：设备控制、桌面分区组件、
全局快捷键、托盘菜单、开机自启、更新检查都可用，Windows 端一行代码不用改。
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
  不抢焦点、点它不会把正在用的窗口顶掉；拖动、拉伸、悬停展开的逻辑与 Windows 版一致。
- **全局快捷键**走系统的 `RegisterEventHotKey`，不需要「辅助功能」权限，可以同时注册多条；
  录制组合键时才可能用到 `CGEventTap`，没授权也能在设置窗口里直接按键录入。
- **开机自启**用 `~/Library/LaunchAgents` 下的 launchd 任务；写入失败（比如目录被锁）
  不会带崩启动，只在设置页写明原因。
- **更新**读按架构分开的 `update-macos-<rid>.json`，与仓库根目录里给 Windows 用的 `update.json`
  是两条互不干扰的通道。

这一版还没适配的两项（都依赖 Windows 专属实现）：**监控分区**（摄像头实时预览，
依赖 Media Foundation / D3D11 解码链）和**桌面数据卡**（依赖 Win32 玻璃宿主）。
macOS 上这两项的入口不显示（设备详情里的「实时画面」也不会出现），其余功能不受影响。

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

上游以 GNU GPL v3 发布，移植部分同样依 GPL-3.0 提供，版权归原作者所有。完整版权声明见 [NOTICE](NOTICE)。

## 许可证

GNU General Public License v3（`GPL-3.0-only`）。许可证全文见 [LICENSE](LICENSE)，
移植代码来源与版权声明见 [NOTICE](NOTICE)。

依据 GPL-3.0 第 6 节：分发本项目的可执行文件（单文件 exe、安装包）时，
对应版本的完整源代码可通过仓库 https://github.com/Feiyudevs/MiHomeHub 获取，
每个发布版本均以 Git 标签（如 `v1.0.0`）固定，标签上的源码即对应二进制的构建来源，
标签与源码将长期保留。本项目不附加任何超出 GPL-3.0 的限制条款。

---

<div align="center">
<sub>本项目与小米科技无隶属关系，米家、小米为小米科技有限责任公司商标。</sub>
</div>
