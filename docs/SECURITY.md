# 安全说明

## 本地登录凭证

扫码登录后，凭证加密保存在用户目录：

```
Windows：%APPDATA%\Feiyu\MiHomeHub\auth.json
macOS  ：~/Library/Application Support/Feiyu/MiHomeHub/auth.json
```

- Windows 是 `dpapi:<Base64>`，只有登录该 Windows 账户的用户可解密；
- macOS 是 `mhhenc1:<Base64>`（AES-256-GCM），密钥由本机 IOPlatformUUID 派生：
  文件被拷到别的机器就解不开；同一台机器上的其他账户读不到这个文件（权限 0600）。

两边都不写系统钥匙串（macOS 版不会再弹「想使用登录钥匙串」的系统密码框）。
旧版本遗留的明文 `auth.json` 会在首次读取时自动改写为加密形式。
若需要换机迁移登录态，请在新机器重新扫码，不要拷贝该文件。

macOS 早期版本曾把凭证存进登录钥匙串；检测到只剩 `keychain:` 标记的文件时按未登录处理，
重新扫码一次即可，旧条目不会再被读取。

解密后的内容包括 `serviceToken`、`passToken`、`ssecurity`、`userId`、`cUserId`、`deviceId`。
这些字段等同于账号的完整访问权限，**请勿**：

- 将该文件或其所在目录提交到仓库、打包进附件、贴到 issue / 讨论区；
- 在截图、日志、探针输出里包含二维码、`serviceToken` 或 `passToken`；
- 把该文件同步到公开网盘或备份服务。

「退出登录」会直接把整份凭证连同 `passToken` 一起删掉（设备缓存、摄像头串流配置也一并清除），
下次必须重新扫码，机器上不会留下任何登录数据。

需要在意使用环境时（公共电脑、别人家电脑），扫码登录时把「仅本次生效」打开：凭证只留在内存里，
`auth.json`、`devices.json`、小爱令牌都不会写入，关掉应用即等于退出。

若还要连本地偏好一起清掉，可以直接删除整个 `%APPDATA%\Feiyu\MiHomeHub\` 目录
（会同时丢失主题、桌面分组与快捷键配置）。

`.gitignore` 已忽略 `auth.json`、`app.json`、`theme.json`、`devices.json`、`crash_*.txt`、
`*.log` 及各类探针输出。

## 调试探针

`MiHomeHub.exe` 的部分命令行参数（设备触发器、场景、音箱探测）会把真实设备 `did` 与云端
响应报文打印到控制台或写入本地文件。这些输出可能包含家庭与设备标识，分享前请自行脱敏。

## 网络与数据

应用在运行期直连米家云端接口与 miot-spec.org 规格服务，用于登录、设备/场景读写与规格解析；
项目依赖中未引入第三方统计或遥测组件。设备真机图标等资源由对应服务在运行期提供，不随源码分发。

## 报告漏洞

请优先通过 GitHub 仓库的 **Security → Report a vulnerability** 提交私有报告，
不要直接开公开 issue 描述可利用细节。报告请附：影响版本、复现步骤、最小化的日志片段
（务必先移除 token / userId / did）。
