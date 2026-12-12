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

Review the source and version, then run `pwsh -NoProfile -File .\build.ps1 -SignRelease`. The signature covers the version, SHA-256 of the executable and SHA-256 of the original ZIP. The release excludes the private key. Distribute the same ZIP through every mirror. Repackaging invalidates the signature.

Use `Initialize` only for a new distribution without an existing key pair or public key. It refuses to overwrite existing files. Preserve the original key for future releases. Public key rotation requires a separate migration plan.
