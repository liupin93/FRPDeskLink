# FRPDeskLink

简体中文 · [English](README.en.md) | [使用指南](docs/UserGuide.zh-CN.md) · [User guide](docs/UserGuide.en.md) | [Apache-2.0](LICENSE)

FRPDeskLink 是一款适用于 Windows 10 及以上 x64 系统的远程桌面托盘工具。它通过已有的 FRP 服务器连接组内电脑。你可以在设备列表里选一台电脑，直接打开 Windows 远程桌面。

**[下载 FRPDeskLink 1.9.5 · Windows x64 完整包（约 81 MiB）](dist/full/FRPDeskLink-v1.9.5-full-win-x64.zip?raw=true)**

将完整包解压到一个空目录，运行 `FRPDeskLink.exe`。保留随包的 `dotnet`、`tools`、`frpc.exe` 和 `release.json`，无需另装 .NET。

![主控的设备列表，含本机标识、端口和连接地址](docs/images/devices.zh-CN.png)

## 快速开始

1. 准备可用的 frps 服务器。将发布包完整解压到两台电脑各自的固定目录，打开 `FRPDeskLink.exe`。
2. 在 A 打开「服务器 → 添加服务器」，填写名称、地址、端口和令牌。在「本机设置」中填写唯一机器名，勾选「将本机设为主控」。保存后点击卡片上的「启用」。每组只指定一台主控。
3. 在 B 添加相同的服务器和认证设置，使用不同机器名，保留普通客户端身份。确认 Windows 已启用远程桌面，勾选「允许其他设备连接本机桌面」，保存并启用。
4. 在 A 的设备列表点击 B 的「远程桌面」。以上图为例，在 WORK-A 上使用 `127.0.0.1:17511` 即可访问 OFFICE-B。登录时使用 OFFICE-B 上有远程访问权限的 Windows 帐户。

只向信任的设备提供服务器令牌。桌面发布默认关闭。程序使用 STCP 连接，无需在公网逐台开放桌面端口。

## 日常使用

- **服务器**　1.9.0 首次启动时，已配置的旧服务器会自动成为启用的「默认服务器」。默认名称跟随显示语言，自定义名称保持不变。可以保存多台服务器，同时只运行一台。切换前会先测试登录，确认后才断开旧连接。修改已有卡片保留身份和端口，新建卡片独立登记。
- **设备**　从「设备」页连接或复制地址。A 连接 B 时，组内设备能看到 A「正在远程连接」、B「桌面正被使用」。其他设备只收到各自的使用状态。改端口、移除、解除和审核重新登记请点「管理服务器」。
- **日志**　在「设置」与「关于」之间。默认跟随当前服务器，可选停用服务器、级别和日期，支持搜索、复制和清空。按服务器和日期加密保存，默认 30 天，可在「设置」中调整为 1～99 天。
- **关于**　查看主程序、.NET 及当前 frpc 版本、运行状态、开发者和邮箱。可复制联系地址或打开项目首页及开源许可。
- **FRP 组件**　在「设置」导入可信的 Windows x64 ZIP 或同版本的 frpc.exe 和 frps.exe。通过本机互测后，可为本机所有服务器切换到更高版本。切换失败自动回退，亦可手动恢复随包版本。详见[组件管理](docs/UserGuide.zh-CN.md#管理-frp-组件)。
- **共享状态**　从 1.9.3 起可区分「未开启共享」「已发布」「发布失败」。升级组内各台设备可同步查看，远程使用方向独立显示。
- **更新**　1.7.5 及以上版本可直接更新到最新版。1.7.4 及更早版本请按[手动升级步骤](docs/UserGuide.zh-CN.md#首次迁移或手动升级)使用最新完整包。只有主程序发布新版才检查配套的 .NET 和 frpc，版本相同且文件完整时只下载客户端包。
- **更新来源**　从 1.9.1 起，程序通过当前 Windows 系统代理设置并行检查 GitHub 直链和 Gitee。每个需要下载的包都会优先使用测速较快的直连源。两条直连都无法取得有效文件时才使用 GitHub API。更新按钮显示实际来源和进度。
- **下载失败时**　可确认「通过组内更新」。程序会自动挑选在线设备代下，协助方只显示提示，不缓存安装包。转发分包需要双方都运行 1.7.5 或更高版本。
- **配置保护**　服务器设置和备份使用 Windows DPAPI 加密。frpc 通过本机管道读取配置，程序不再生成明文配置 JSON。

- **语言**　首次启动跟随 Windows 显示语言。中文系统显示简体中文，其他系统显示英文。在「设置 → 语言 / Language」里手动切换后立即保存。
- **与 FRPLINK 共用服务器**　两款程序可使用同一 frps 地址、端口（通常为 7000）和令牌，各自管理 frpc。新增桌面入口和本机映射使用 **7001～7999**，FRPLINK 从 **8000** 起按需使用。旧端口继续有效。内部端口发生冲突时自动恢复，不改动你的桌面地址。
- **托盘**　最小化或关闭窗口后连接继续。悬停可查看当前服务器、本机名称与角色、连接状态、本机桌面使用方向和其他在线设备数。单击查看异常原因和处理建议。退出程序会停止本程序管理的连接和 frpc。
- **开机自启动**　需要在登录前上线时，可以授权创建 Windows 计划任务。应用不安装 Windows 服务。

[完整使用指南](docs/UserGuide.zh-CN.md) 介绍主控离线时的行为、移除与解除、端口变更、升级、数据清理和故障排查。已启用开机任务的电脑请先阅读升级步骤，任务运行的是单独的程序副本。

## 从源码构建与验证

需要 Windows x64、PowerShell 7.5+、支持 .NET 10 的 SDK，以及 Visual Studio 的「使用 C++ 的桌面开发」工作负载和 Windows SDK。把可信的 Windows x64 客户端放到 `frp/frpc.exe`。集成测试还需要同目录下同版本的 `frps.exe`。

```powershell
pwsh -NoProfile -File ./build.ps1
```

普通构建输出到 `dist/local`，使用 `full` 下的 ZIP 运行。未签名构建不启用在线更新或正式开机任务。开发时可用 `dotnet run --project src/FRPDeskLink.csproj`。

在项目根目录运行以下命令进行三节点回环测试。每次使用新的测试目录。

```powershell
$testDir = Join-Path $PWD ".work\check-$([guid]::NewGuid())"
dotnet run --project checks/DeskLink.Checks.csproj -- $PWD.Path $testDir
```

在命令末尾追加 `ui` 可验证窗口和托盘，`cleanup` 验证取消与确认清理，`boot` 验证计划任务定义、后台接入和连接保持。测试使用模拟凭据及独立注册表项，不会注册真实任务。

追加 `profiles` 可验证三台回环服务器切换、身份隔离、迁移、加密日志与回退。追加 `language` 可单独检查中英文资源、配置导入和错误提示，无需启动 FRP。`presence` 模拟心跳和主控同步中断，验证桌面连接两端的在线状态和托盘计数。备好签名升级样本后，追加 `update` 可验证签名、许可目录迁移、后台副本选择和回滚。`rejoin` 验证清空后的重新登记。`update-live` 会从公开目录下载并验证分包，需等 1.8.0 或更高版本的签名清单发布后运行。

`update-network` 模拟下载源切换、登录限制、断点续传和损坏文件。`update-group` 使用本地 frps、三个隔离客户端和签名包，检查自动选择、切换设备、取消及撤销授权。`update`、`update-group` 和 `components` 涉及已下架的版本。请按[签名与测试说明](docs/Signing.zh-CN.md)准备旧版 ZIP，将 `FRPDESKLINK_TEST_ARCHIVES` 指向样本目录。`update-network` 无需旧版 ZIP。

追加 `frpc` 可检查本机组件导入、双向 STCP 互测、恢复及中断回退。追加 `components` 可检查真实分包的签名、下载请求、完整包一致性、组件修复和后台回滚。使用签名预览目录测试时设置 `FRPDESKLINK_TEST_DIST` 指向该目录。

## 维护者发布流程

换发布电脑时，在可信的项目副本中双击 [tools/SigningKey.cmd](tools/SigningKey.cmd)。旧电脑选 1 导出加密备份，新电脑选 2 导入并登记密码，选 3 验证。请将迁移密码与备份文件分开保存。

增加项目三段版本号，运行 `pwsh -NoProfile -File ./build.ps1 -SignRelease`。脚本只在构建时查询微软 .NET 10 稳定补丁，读取本地 frpc 的实际版本。依赖版本未变时沿用已有 ZIP 和哈希。版本相同但内容冲突时构建会停止。

`dist/client` 和 `dist/full` 各保留最近三个正式版本。`runtime` 和 `frp` 按组件版本保留这三版用到的所有依赖，`dist/latest.json` 只指向最新一版。每次发布同步更新 `.gitignore` 的文件白名单和两个首页链接。GitHub 和 Gitee 使用相同的文件，先放包、最后更新清单。详见[发布签名与备份](docs/Signing.zh-CN.md)。

## 许可

FRPDeskLink 的代码和文档采用 [Apache License 2.0](LICENSE)。随包 FRP、.NET 和 Windows Desktop 运行时保留各自的许可与声明。源码目录中的 FRP 许可位于 `licenses/frp-LICENSE.txt`，发布包的第三方文件位于 `licenses` 目录。
