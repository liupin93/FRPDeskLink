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

确认提交内容和版本后执行 `pwsh -NoProfile -File .\build.ps1 -SignRelease`。签名绑定版本、主程序 SHA-256 和原始 ZIP 的 SHA-256。解压后的程序不会包含发布私钥。保留 ZIP 原样，将同一文件同步到各发布源。重新压缩会使验签失败。

`Initialize` 仅用于尚无密钥和公钥的全新发布渠道，会拒绝覆盖已有文件。已有渠道请使用原密钥。更换公钥需要单独设计迁移流程。
