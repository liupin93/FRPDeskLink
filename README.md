# FRPDeskLink

简体中文 · [English](README.en.md) | [使用指南](docs/UserGuide.zh-CN.md) · [User guide](docs/UserGuide.en.md) | [Apache-2.0](LICENSE)

FRPDeskLink 是一款适用于 Windows 10 及以上 x64 系统的远程桌面托盘工具。它通过已有的 FRP 服务器连接组内电脑。你可以在设备列表里选一台电脑，直接打开 Windows 远程桌面。

**[下载 FRPDeskLink 1.7.4 · Windows x64（ZIP，约 70 MB）](dist/FRPDeskLink-v1.7.4-win-x64.zip?raw=true)**

解压后运行 `FRPDeskLink.exe`。包内已包含 `frpc.exe` 和 .NET 桌面运行时。

![主控的设备列表，含本机标识、端口和连接地址](docs/images/devices.zh-CN.png)

## 快速开始

1. 准备可用的 frps 服务器。将发布包完整解压到两台电脑各自的固定目录，打开 `FRPDeskLink.exe`。
2. 在 A 的「设置」中填入服务器地址、端口、令牌和唯一机器名，勾选「将本机设为主控」并保存。每组只指定一台主控。
3. 在 B 填写相同服务器和认证设置，使用不同机器名，保留普通客户端身份。确认 B 的 Windows 已启用远程桌面，勾选「允许其他设备连接本机桌面」并保存。
4. 在 A 的设备列表点击 B 的「远程桌面」。以上图为例，在 WORK-A 上使用 `127.0.0.1:17511` 即可访问 OFFICE-B。登录时使用 OFFICE-B 上有远程访问权限的 Windows 帐户。

只向信任的设备提供服务器令牌。桌面发布默认关闭。程序使用 STCP 连接，无需在公网逐台开放桌面端口。

## 日常使用

- **关于**　点击左侧「关于」查看当前版本、开发者和邮箱，复制联系地址或打开 GitHub、Gitee 项目首页及开源许可。
- **更新**　从 1.7.0 开始，点击左下角「新版本」后，程序会测速、下载、验证发布签名并重启。已启用开机自启动的 1.6.x 用户请先按[手动升级步骤](docs/UserGuide.zh-CN.md)迁移，避免在远程连接断开后遇到管理员提示。
- **下载失败时**　1.7.4 起，更新器会重新读取 Windows 系统代理，尝试 GitHub 直链、GitHub API 和可用的 Gitee 镜像。本机下载失败后，可确认「通过组内更新」。程序会自动挑选在线设备代下，协助方只显示提示，不缓存安装包。双方都需要 1.7.4 或更高版本。
- **配置保护**　服务器设置和备份使用 Windows DPAPI 加密。frpc 通过本机管道读取配置，程序不再生成明文配置 JSON。

- **语言**　首次启动跟随 Windows 显示语言。中文系统显示简体中文，其他系统显示英文。在「设置 → 语言 / Language」里手动切换后立即保存。
- **端口**　主控按设备身份保留访问端口，修改前检查冲突。也可只调整发起连接一侧的本地映射。
- **托盘**　最小化或关闭窗口后连接继续。悬停可查看本机状态和其他在线设备数，点击可查看异常原因或打开设置。退出程序会停止本程序管理的连接和 frpc。
- **开机自启动**　需要在登录前上线时，可以授权创建 Windows 计划任务。应用不安装 Windows 服务。

[完整使用指南](docs/UserGuide.zh-CN.md) 介绍主控离线时的行为、移除与解除、端口变更、升级、数据清理和故障排查。已启用开机任务的电脑请先阅读升级步骤，任务运行的是单独的程序副本。

## 从源码构建与验证

在 Windows x64 上安装支持 .NET 8 的 SDK。构建前把 FRP 0.68.1 的 Windows x64 客户端放到 `frp/frpc.exe`。可以从本项目的发布包中提取该文件。集成测试还需要在同目录放入同版本的 `frps.exe`。发布脚本使用 .NET 8.0.34 运行时包，并核对随包 frpc 与输入文件一致。

开机任务会校验 frpc 的 SHA-256。当前版本预期的值为 `3C1E9A6F9EABBE41D3A515819E3E4B5FD8CA340A84971C017479E9E25B75845D`。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

普通构建生成的未签名版本位于 `dist/local`，仅用于本地测试。ZIP 仅包含 `FRPDeskLink.exe`、`frpc.exe`、项目许可和第三方许可声明。[使用指南](docs/UserGuide.zh-CN.md)和[示例配置](examples/frpc.toml)可从仓库单独获取。

开发时可运行 `dotnet run --project src/FRPDeskLink.csproj`。启用开机任务请使用正式单文件发布包。

在项目根目录运行以下命令进行三节点回环测试。每次使用新的测试目录。

```powershell
$testDir = Join-Path $PWD ".work\check-$([guid]::NewGuid())"
dotnet run --project checks/DeskLink.Checks.csproj -- $PWD.Path $testDir
```

在命令末尾追加 `ui` 可验证窗口和托盘，`cleanup` 验证取消与确认清理，`boot` 验证计划任务定义、后台接入和连接保持。测试使用模拟凭据及独立注册表项，不会注册真实任务。

追加 `language` 可单独检查中英文资源、配置导入和错误提示，无需启动 FRP。仓库内有对应的正式签名 ZIP 时，追加 `update` 可验证签名、许可目录迁移、后台副本选择和回滚。`rejoin` 验证清空后的重新登记。`update-live` 会从公开目录下载最新包并验证，要求远端已有 1.7.2 或更高的签名版本。

`update-network` 模拟下载源切换、登录限制、断点续传和损坏文件。`update-group` 使用本地 frps、三个隔离客户端和 `dist` 中的签名包，检查自动选择、切换设备、取消及撤销授权。

## 发布更新

正式发布使用 PowerShell 7.5 及以上版本。维护者使用 `pwsh -NoProfile -File ./build.ps1 -SignRelease`，在 `dist` 生成正式版本。签名使用 ECDSA P-256，保存在 ZIP 注释中。验证公钥在 `src/ReleasePublicKey.txt`。私钥和备份密码须分开保存，切勿提交到仓库。详见[发布与密钥备份](docs/Signing.zh-CN.md)。

增加 `src/FRPDeskLink.csproj` 中的三段版本号，运行构建并验证产物。将新 ZIP 文件名加入 `.gitignore` 的例外清单，更新中英文首页链接。把同一个 `FRPDeskLink-vX.Y.Z-win-x64.zip` 放进两个仓库的 `main/dist`，可通过镜像同步。请勿对不同镜像分别打包。客户端按文件名识别版本，并要求镜像具有相同的 Git 文件标识。当前版本只接受与内置 SHA-256 一致的 frpc，升级 frpc 需要另外安排兼容迁移。

仅 1.7.2 额外生成 `FRPDeskLink-1.7.2-win-x64.zip`，供校验旧目录结构的更新器使用。在支持旧版本自动升级期间，请保留此包。后续版本只发布带 `v` 的包。

## 许可

FRPDeskLink 的代码和文档采用 [Apache License 2.0](LICENSE)。随包 FRP、.NET 和 Windows Desktop 运行时保留各自的许可与声明。源码目录中的 FRP 许可位于 `licenses/frp-LICENSE.txt`，发布包的第三方文件位于 `licenses` 目录。
