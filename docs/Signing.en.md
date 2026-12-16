# Release signing and backup

These steps are for maintainers. Clients only need the embedded public key. Use a trusted checkout on Windows with PowerShell 7.5 or later.

## Back up the key

1. Copy only the encrypted key at `%USERPROFILE%\AppData\Local\FRPDeskLink-Signing\release-signing.encrypted.pem` to your backup location. Keep the rest of the folder, device data and server settings out of cloud storage and source control.
2. Run the following command as the original Windows user on the signing PC. Reveal the passphrase in the local window and save it separately in a password manager. Avoid screenshots, recordings and shared screens.

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action ShowPassword
```

Windows protects `release-password.dpapi` for local use by the current account. Restoring on another PC requires both the encrypted PEM and the separately stored password. Losing either can prevent existing clients from accepting future releases. The public key in `src/ReleasePublicKey.txt` belongs in the repository.

## Restore and check

On a new PC, obtain a trusted checkout and place the encrypted PEM at the same user-relative path. Enter the passphrase at the hidden prompt in a local interactive terminal. The script verifies the public key before saving the local password cache. It stops if a cache already exists.

```powershell
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action RestorePassword
pwsh -NoProfile -File .\tools\ReleaseKey.ps1 -Action Check
```

## Build a release

On Windows x64, install an SDK supporting .NET 10, Visual Studio C++ desktop tools and a Windows SDK. Run `pwsh -NoProfile -File .\build.ps1 -SignRelease` with PowerShell 7.5+. Add `-Preview` to stage a signed release in `.work/preview/dist`. These preview files carry production signatures.

- Increment the three-part app version. The build reads the stable .NET 10.0 patch metadata and verifies the Microsoft runtime ZIPs against their SHA-512 hashes. Verify the source of `frp/frpc.exe` before building. Its version comes from `frpc.exe -v`.
- Each component version identifies one immutable ZIP. Unchanged dependencies retain their original bytes. The built-in public key verifies ECDSA P-256 signatures. The `latest.json` catalog binds versions, paths, sizes, Git blob IDs and SHA-256 hashes for all four ZIPs. The `release.json` inventory authenticates files and dependencies. Each signature covers `FRPDeskLink/v2`, an LF and the original UTF-8 JSON before appending the signature field.
- Run the `components`, `update`, `update-network` and `update-group` checks. Mirror identical ZIPs and the same catalog. Keep the private key and password out of all release files.
- Check the signed catalogs for the three latest stable app versions in version order. Keep each version’s `client` and `full` ZIPs, every `runtime` and `frp` package referenced by any of the three, and the newest `latest.json`. Read earlier catalogs from their release commits. Remove expired ZIPs and their `.gitignore` exceptions together, preserve commit history during routine releases, and compare the file IDs on both mirrors.
- The 1.7.2 and 1.7.5 bridges are retired. Omit `-Bridge` for regular releases. Upgrade tests look in the current distribution first, then in `FRPDESKLINK_TEST_ARCHIVES`, which defaults to `FRPDeskLink-Backups/upgrade-fixtures` next to the repository. Restore the ZIPs in the [checksum list](../checks/upgrade-fixtures.sha256) from a trusted backup, preserving paths relative to `dist/`, including `full/`. Tests verify the SHA-256 of each external sample. Before retiring a version still needed by tests, archive its ZIPs outside the repository and update the checksum list.

Use `Initialize` only for a new distribution without an existing key pair or public key. It refuses to overwrite existing files. Preserve the original key for future releases. Public key rotation requires a separate migration plan.
