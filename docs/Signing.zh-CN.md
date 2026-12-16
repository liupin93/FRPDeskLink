# 发布签名与密钥备份

适用于维护者。使用客户端无需私钥。请在 Windows 上用 PowerShell 7.5 或更高版本，在可信的项目目录操作。

## 备份

1. 只将加密私钥文件复制到你的备份位置。路径为 `%USERPROFILE%\AppData\Local\FRPDeskLink-Signing\release-signing.encrypted.pem`。请勿把整个目录、服务器配置或设备数据上传到云盘或仓库。
2. 在发布电脑的原 Windows 用户下运行下方命令，在本机窗口查看备份密码。将密码保存在独立的密码管理器中。避免截屏、录屏或在远程共享中显示密码。

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action ShowPassword
```

`release-password.dpapi` 由当前 Windows 用户保护，仅用于本机发布。迁移到另一台电脑时，需要加密 PEM 和独立保存的密码。丢失任一项，都会影响已有客户端接受后续更新的能力。公钥位于 `src/ReleasePublicKey.txt`，可随源码发布。

## 恢复与检查

在新电脑上获取可信的项目副本，并把加密 PEM 放回上述相对用户目录。在本机交互式终端运行下列命令。密码使用隐藏输入。公钥匹配后才会保存新的本机密码副本。已有本机密码文件时脚本会停止。

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action RestorePassword
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action Check
```

## 构建

在 Windows x64 安装 .NET 10 SDK 或更新的兼容 SDK、Visual Studio C++ 桌面开发工具和 Windows SDK。用 PowerShell 7.5+ 执行 `pwsh -NoProfile -File .\build.ps1 -SignRelease`。可加 `-Preview` 在独立的 `.work/preview/dist` 目录演练签名发布。预览包也带正式签名，请妥善管理。

- 增加主程序三段版本号。构建时读取微软的 10.0 稳定补丁元数据，校验官方运行库 ZIP 的 SHA-512。frpc 由本地 `frp/frpc.exe -v` 提供版本号，请自行核实输入来源。
- 每个依赖版本对应唯一的 ZIP。版本不变时保留原件，禁止覆盖同名正式包。客户端通过内置公钥校验 ECDSA P-256 签名，`latest.json` 绑定所有分包和完整包的版本、路径、字节数、Git 文件标识和 SHA-256，`release.json` 绑定安装文件及依赖信息。签名范围为 `FRPDeskLink/v2`、一个换行和追加签名字段前的 UTF-8 JSON 原文。
- 运行 `components`、`update`、`update-network` 和 `update-group` 检查。镜像必须复制同一套正式包及清单，避免重新打包。仅将通过核对的 ZIP 和最新索引加入分发清单。私钥与备份密码不随包发布。
- 每次发布前按版本号核对最近三个正式版本的签名清单。保留三套 `client` 和 `full` 包、其中任一版本用到的 `runtime` 和 `frp` 包，以及最新的 `latest.json`。旧清单可从对应发布提交读取。清理过期包时同步更新 `.gitignore`，核对两个仓库的文件标识。日常发布保留提交历史。
- 已停止分发 1.7.2、1.7.5 过渡包。日常发布不使用 `-Bridge`。升级测试先读取当前分发目录，再从 `FRPDESKLINK_TEST_ARCHIVES` 读取旧版样本，默认目录为仓库旁的 `FRPDeskLink-Backups/upgrade-fixtures`。从可信备份按原 `dist/` 相对路径放置 [校验表](../checks/upgrade-fixtures.sha256)中的 ZIP，保留 `full/` 子目录。外部样本读取时会核对 SHA-256。下架测试仍需的版本前，先在仓库外归档相应 ZIP 并更新校验表。

`Initialize` 仅用于尚无密钥和公钥的全新发布渠道，会拒绝覆盖已有文件。已有渠道请使用原密钥。更换公钥需要单独设计迁移流程。
