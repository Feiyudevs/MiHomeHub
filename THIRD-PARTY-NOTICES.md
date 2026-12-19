# 第三方组件与许可证

本项目自身以 **GPL-3.0-only** 发布（见 `LICENSE`、`NOTICE`）。以下列出随项目
使用的第三方组件；各组件许可证以对应官方仓库的 LICENSE 文件为准。

## 直接 NuGet 依赖

| 组件 | 版本 | 用途 | 许可证 |
| --- | --- | --- | --- |
| Avalonia | 11.3.9 | 跨平台 UI 框架 | MIT |
| Avalonia.Desktop | 11.3.9 | 桌面后端 | MIT |
| Avalonia.Themes.Fluent | 11.3.9 | Fluent 主题 | MIT |
| Avalonia.Svg.Skia | 11.3.0 | SVG 图标渲染 | MIT |
| CommunityToolkit.Mvvm | 8.4.0 | MVVM / RelayCommand | MIT |
| QRCoder | 1.6.0 | 登录二维码生成 | MIT |

参考链接：

- Avalonia：https://github.com/AvaloniaUI/Avalonia
- Avalonia.Svg.Skia：https://github.com/wieslawsoltes/Svg.Skia
- CommunityToolkit.Mvvm：https://github.com/CommunityToolkit/dotnet
- QRCoder：https://github.com/codebude/QRCoder

## 传递依赖（随上述组件引入）

SkiaSharp、ShimSkiaSharp、Svg.Skia、HarfBuzzSharp、System.Reactive 等，
均为 MIT / BSD 类宽松许可，具体以各自仓库为准。

## 运行时与构建工具（不随源码分发）

- .NET 10 SDK / Runtime：MIT（https://github.com/dotnet/runtime）
- Inno Setup 6：仅用于生成安装包，不随本项目源码分发
- GitHub Actions / setup-dotnet：仅 CI 使用

## 内置摄像头画面源与解码器（随程序内嵌）

| 组件 | 版本 | 用途 | 许可证 |
| --- | --- | --- | --- |
| go2rtc | 1.9.15（内置构建含本地补丁：x6a 音频 + 云台转向 + 摄像头对讲 + 室内机 subdid 转发，见 `Assets/camera/go2rtc-mihomehub.patch`） | 米家 P2P / MISS 协议桥接，输出本地 fMP4 / RTSP | MIT |
| VideoToolbox | 系统框架（macOS 10.13+） | macOS 上的 HEVC / H.264 内置解码 | 随系统提供 |
| libde265 | 1.0.15 | HEVC 软解 | LGPL-2.1 |
| OpenH264 | 2.4.1（Cisco win64 二进制） | H.264 软解 | BSD-2-Clause |
| MinGW 运行库（libgcc / libstdc++ / libwinpthread） | — | libde265 的 Windows 运行依赖 | GPL-3.0 with GCC exception / BSD 类 |
| Concentus | 2.2.3（NuGet） | 摄像机 Opus 音轨解码与对讲 Opus 编码（纯 C#，无原生库） | BSD-3-Clause |

参考链接：

- go2rtc：https://github.com/AlexxIT/go2rtc
  本地补丁：`startaudio=1` 时补发 MISS `cmdAudioStart`，为 CS2 3 号音频通道建立接收队列（家庭屏 6 麦克风），修正 `cs2.Conn.WritePacket` 把包头复制两次导致下发音箱没有声音的问题，并新增本机 `POST /api/xiaomi/speaker`（开喇叭 / 40ms 音频帧 / 停喇叭）供摄像头对讲使用。Windows 与 macOS 的内置构建都编译自同一份打了补丁的源码（macOS 为 amd64 / arm64 两份），改动仍按 MIT 许可随本程序分发。
- libde265：https://github.com/strukturag/libde265
- OpenH264：https://github.com/cisco/openh264
- Concentus：https://github.com/lostromb/concentus

OpenH264 使用 Cisco 官方发布的 win64 二进制，按其二进制分发政策使用；源码许可为 BSD-2-Clause。

## 协议与算法参考（非 NuGet 依赖）

米家云端登录、签名与 MIoT 规格相关实现参考了 mijia-api 等开源项目，
该部分为 **GPL-3.0**，详见 `NOTICE`。

设备规格数据在运行期从 miot-spec.org 获取，产品图标从米家产品库接口获取，
这些资源由各自服务方提供，不包含在本仓库源码中。
