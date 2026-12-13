# FRPDeskLink

[简体中文](README.md) · English | [User guide](docs/UserGuide.en.md) · [使用指南](docs/UserGuide.zh-CN.md) | [Apache-2.0](LICENSE)

FRPDeskLink is a tray app for 64-bit Windows 10 and later. It connects PCs through an existing FRP server. Pick a computer from the device list to launch Windows Remote Desktop.

**[Download FRPDeskLink 1.7.4 for Windows x64 (ZIP, about 70 MB)](dist/FRPDeskLink-v1.7.4-win-x64.zip?raw=true)**

Extract the ZIP and run `FRPDeskLink.exe`. The package includes `frpc.exe` and the .NET desktop runtime.

![Controller view showing this PC, the other PC, assigned ports and local addresses](docs/images/devices.en.png)

## Quick start

1. Have a working frps server ready. Extract the complete release to a permanent folder on each PC. Start `FRPDeskLink.exe`.
2. On A, open **Settings**, enter the server address, port, token and a unique device name. Select **Use this PC as the controller** and save. Choose one controller per group.
3. On B, enter the same server and credentials with a different name. Leave the controller option unchecked. Check that Windows Remote Desktop is enabled, select **Share this desktop with the group** and save.
4. On A, click **Connect** beside B. In the example above, use `127.0.0.1:17511` on WORK-A to reach OFFICE-B. Sign in with a Windows account authorized for remote access on OFFICE-B.

Share the server token only with trusted devices. Desktop sharing is off by default. FRPDeskLink uses STCP so you do not need a public desktop port for each PC.

## Everyday use

- **About** Select **About** in the sidebar to see the installed version and developer, copy the contact email or open the GitHub, Gitee and license pages.
- **Updates** From 1.7.0, select **New version** to compare mirrors, download, verify the release signature and restart. If Start at boot is enabled on 1.6.x, follow the [manual migration steps](docs/UserGuide.en.md) first to avoid an approval prompt after disconnection.
- **Download recovery** Starting in 1.7.4, the updater reads the current Windows proxy settings and tries GitHub Raw, the GitHub API and eligible Gitee mirrors. If this PC cannot download, select **Update via group**. The app picks an online helper automatically. The helper shows a status message and streams the ZIP without caching it. Both PCs need version 1.7.4 or later.
- **Configuration protection** Windows DPAPI encrypts server settings and backups. The client sends runtime configuration to frpc through a local pipe and leaves no plaintext runtime JSON files.

- **Language** follows the Windows display language on first launch. Chinese locales use Simplified Chinese. The fallback is English. A selection in **Settings → 语言 / Language** takes effect immediately.
- **Ports** stay with each device identity. The controller checks for conflicts before a change. You can also adjust a mapping on the connecting PC alone.
- **Tray** mode keeps connections active when you minimize or close the window. Hover over the icon for local status and the number of other PCs online. Click for details or settings. Exiting stops the connections and frpc processes managed by the app.
- **Start at boot** optionally uses Windows Task Scheduler to connect before sign-in. The app installs no Windows service.

The [user guide](docs/UserGuide.en.md) covers offline controllers, removal and readmission, port changes, upgrades, local data and troubleshooting. If you use a boot task, read the upgrade steps first. The task runs a separate copy of the program.

## Build and test

Use a .NET SDK that supports .NET 8 on Windows x64. Before building, place the FRP 0.68.1 Windows x64 client at `frp/frpc.exe`. You can extract it from the FRPDeskLink release ZIP. Integration checks also require `frps.exe` from the same FRP version in that folder. The build uses the .NET 8.0.34 runtime packages and verifies the packaged frpc against the input file.

The boot task installer verifies the SHA-256 hash of frpc. This version expects `3C1E9A6F9EABBE41D3A515819E3E4B5FD8CA340A84971C017479E9E25B75845D`.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Unsigned local builds go to `dist/local` for testing. The ZIP contains only `FRPDeskLink.exe`, `frpc.exe`, the project license and third-party notices. The [user guide](docs/UserGuide.en.md) and [example configuration](examples/frpc.toml) are available separately in the repository.

For development, run `dotnet run --project src/FRPDeskLink.csproj`. Use the single-file release to enable the boot task.

Run the three-node loopback test from the project root. Use a fresh directory for every run.

```powershell
$testDir = Join-Path $PWD ".work\check-$([guid]::NewGuid())"
dotnet run --project checks/DeskLink.Checks.csproj -- $PWD.Path $testDir
```

Append `ui` to exercise the window and tray, `cleanup` to test canceling and confirming a reset, or `boot` to validate the task definition, background attachment and connection continuity. Checks use synthetic credentials and isolated registry keys. They do not register a real task.

Append `language` to check Chinese and English resources, configuration imports and error messages without starting FRP. With a matching signed release in `dist`, append `update` to test signatures, license folder migration, boot selection and rollback. Use `rejoin` for client resets. The `update-live` check needs a signed version from 1.7.2 onward on the public mirrors.

`update-network` simulates switching sources, sign-in restrictions, partial downloads and corrupt files. `update-group` uses local frps, three isolated clients and a signed ZIP in `dist` to test automatic selection, failover, cancellation and revocation.

## Publishing an update

To publish with PowerShell 7.5 or later, run `pwsh -NoProfile -File ./build.ps1 -SignRelease`. Signed builds go to `dist`. The ZIP comment carries an ECDSA P-256 signature. The verification key is in `src/ReleasePublicKey.txt`. Keep the private key and its password separate and outside the repository. See [release signing and backup](docs/Signing.en.md).

Increment the three-part version in `src/FRPDeskLink.csproj`, build and verify the release. Allow the new ZIP in `.gitignore` and update both README links. Publish the same `FRPDeskLink-vX.Y.Z-win-x64.zip` under `dist/` on the `main` branch in both repositories. Mirroring the original archive preserves the Git blob ID. Rebuilding the same version for each host can produce different IDs. The current client requires the pinned frpc SHA-256, so plan a compatible migration before changing frpc.

Version 1.7.2 also builds `FRPDeskLink-1.7.2-win-x64.zip` for older updaters that require the legacy folder structure. Keep this file available while supporting upgrades from those versions. Publish only the archive with the `v` prefix for subsequent releases.

## License

FRPDeskLink code and documentation use the [Apache License 2.0](LICENSE). FRP, .NET and the Windows Desktop runtime retain their respective licenses and notices. The source tree includes the FRP license at `licenses/frp-LICENSE.txt`. The release contains third-party notices in `licenses`.
