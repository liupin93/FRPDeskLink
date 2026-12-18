#requires -Version 7.5
using namespace System.IO
using namespace System.Security.Cryptography
using namespace System.Text
using namespace System.Windows.Forms

# Loaded only by ReleaseKey.ps1 -Action Migrate. No signing secrets in process arguments.
$chinese = [Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName -eq 'zh'
function Localize([string]$zh, [string]$en) { if ($chinese) { $zh } else { $en } }

function Read-KeyFile([string]$path) {
    $file = [File]::OpenRead($path)
    try {
        if ($file.Length -lt 1 -or $file.Length -gt 16384) { throw 'Invalid key file size.' }
        $data = [byte[]]::new($file.Length)
        $file.ReadExactly($data, 0, $data.Length)
        return ,$data
    } finally { $file.Dispose() }
}

# FDLKEY01 | salt (16) | nonce (12) | tag (16) | ciphertext (UTF-8 password, LF, encrypted PEM).
# The format and KDF parameters are fixed for v1. Only the destination creates its own DPAPI cache.
$magic = [Encoding]::ASCII.GetBytes('FDLKEY01')
function New-MigrationCipher([securestring]$passphrase, [byte[]]$salt) {
    $derived = [Rfc2898DeriveBytes]::Pbkdf2(
        [Net.NetworkCredential]::new('', $passphrase).Password, $salt, 600000, [HashAlgorithmName]::SHA256, 32)
    try { return [AesGcm]::new($derived, 16) }
    finally { [CryptographicOperations]::ZeroMemory($derived) }
}

function Protect-SigningBackup([string]$pem, [string]$password, [securestring]$passphrase) {
    if ($passphrase.Length -lt 12) { throw 'Migration passphrase too short.' }
    $salt = [RandomNumberGenerator]::GetBytes(16)
    $nonce = [RandomNumberGenerator]::GetBytes(12)
    $tag = [byte[]]::new(16)
    $cipher = New-MigrationCipher $passphrase $salt
    $length = [Encoding]::UTF8.GetByteCount($password)
    $clear = [byte[]]::new($length + 1 + [Encoding]::UTF8.GetByteCount($pem))
    try {
        [void][Encoding]::UTF8.GetBytes($password, 0, $password.Length, $clear, 0)
        $clear[$length] = 10
        [void][Encoding]::UTF8.GetBytes($pem, 0, $pem.Length, $clear, $length+1)
        $encrypted = [byte[]]::new($clear.Length)
        $cipher.Encrypt($nonce, $clear, $encrypted, $tag, $magic)
        return ,([byte[]]($magic + $salt + $nonce + $tag + $encrypted))
    } finally {
        [CryptographicOperations]::ZeroMemory($clear)
        $cipher.Dispose()
    }
}

function Unprotect-SigningBackup([byte[]]$data, [securestring]$passphrase) {
    if ($data.Length -le 52 -or ![CryptographicOperations]::FixedTimeEquals($magic, [byte[]]$data[0..7])) {
        throw 'Invalid backup format.'
    }
    $cipher = New-MigrationCipher $passphrase $data[8..23]
    $clear = [byte[]]::new($data.Length - 52)
    try {
        $cipher.Decrypt($data[24..35], $data[52..($data.Length-1)], $data[36..51], $clear, $magic)
        $index = [Array]::IndexOf($clear, [byte]10)
        if ($index -lt 1) { throw 'Invalid backup payload.' }
        return @{
            Password = [Encoding]::UTF8.GetString($clear, 0, $index)
            Pem = [Encoding]::UTF8.GetString($clear, $index+1, $clear.Length-$index-1)
        }
    } finally {
        [CryptographicOperations]::ZeroMemory($clear)
        $cipher.Dispose()
    }
}

function Assert-SigningMaterial([string]$pem, [string]$password) {
    if ($pem -cnotmatch '\A-----BEGIN ENCRYPTED PRIVATE KEY-----\r?\n[A-Za-z0-9+/=\r\n]+-----END ENCRYPTED PRIVATE KEY-----\s*\z') {
        throw 'Expected one encrypted PKCS#8 key.'
    }
    $key = [ECDsa]::Create()
    try { Import-VerifiedReleaseKey $key $pem $password }
    finally { $key.Dispose() }
}

function Export-SigningBackup([string]$path, [securestring]$passphrase) {
    $root = [Path]::GetDirectoryName($PSScriptRoot) + [Path]::DirectorySeparatorChar
    if ([Path]::GetExtension($path) -ne '.fdlkey' -or
        [Path]::GetFullPath($path).StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a .fdlkey file outside the project.'
    }
    $pem = [File]::ReadAllText($privateFile)
    $password = Read-LocalPassword
    Assert-SigningMaterial $pem $password
    $packet = Protect-SigningBackup $pem $password $passphrase
    Write-NewKeyFile $path $packet
    $check = Unprotect-SigningBackup (Read-KeyFile $path) $passphrase
    if (![string]::Equals($check.Pem, $pem) -or ![string]::Equals($check.Password, $password)) { throw 'Backup verification failed.' }
}

function Import-SigningBackup([string]$path, [securestring]$passphrase) {
    $data = Read-KeyFile $path
    if ([Path]::GetExtension($path) -eq '.pem') {
        $pem = [Encoding]::UTF8.GetString($data)
        $password = [Net.NetworkCredential]::new('', $passphrase).Password
    } else {
        $material = Unprotect-SigningBackup $data $passphrase
        $pem = $material.Pem
        $password = $material.Password
    }
    # Authenticate the input and check the pinned key before changing anything on this PC.
    Assert-SigningMaterial $pem $password
    foreach ($item in $directory, $privateFile, $protectedFile) {
        if ((Test-Path -LiteralPath $item) -and ([File]::GetAttributes($item) -band [FileAttributes]::ReparsePoint)) {
            throw 'Linked signing paths are not supported.'
        }
    }
    if ([File]::Exists($protectedFile)) {
        try { $existingPassword = Read-LocalPassword }
        catch { throw [InvalidDataException]::new('Unreadable local password cache.') }
        Assert-SigningMaterial ([File]::ReadAllText($privateFile)) $existingPassword
        return $false
    }
    $hasPem = [File]::Exists($privateFile)
    if ($hasPem) { Assert-SigningMaterial ([File]::ReadAllText($privateFile)) $password }
    Set-KeyDirectory
    $createdPem = $createdPassword = $false
    try {
        if (!$hasPem) {
            Write-NewKeyFile $privateFile ([Encoding]::UTF8.GetBytes($pem))
            $createdPem = $true
        }
        Save-LocalPassword $password
        $createdPassword = $true
        Assert-SigningMaterial ([File]::ReadAllText($privateFile)) (Read-LocalPassword)
        return $true
    } catch {
        if ($createdPassword) { [File]::Delete($protectedFile) }
        if ($createdPem) { [File]::Delete($privateFile) }
        throw
    }
}

function Select-BackupFile([bool]$saving) {
    if ($saving) {
        $dialog = [SaveFileDialog]::new()
        $dialog.Title = Localize '将加密备份保存到项目目录之外' 'Save the encrypted backup outside the project'
        $dialog.DefaultExt = 'fdlkey'
        $dialog.FileName = 'FRPDeskLink-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.fdlkey'
        $dialog.Filter = 'FRPDeskLink (*.fdlkey)|*.fdlkey'
        $dialog.OverwritePrompt = $false # The exclusive create below always refuses overwrites.
    } else {
        $dialog = [OpenFileDialog]::new()
        $dialog.Title = Localize '选择加密备份或原加密私钥' 'Select your backup or original encrypted PEM'
        $dialog.Filter = 'FRPDeskLink (*.fdlkey, *.pem)|*.fdlkey;*.pem'
    }
    try {
        $dialog.InitialDirectory = [Environment]::GetFolderPath('MyDocuments')
        $dialog.RestoreDirectory = $true
        if ($dialog.ShowDialog() -eq [DialogResult]::OK) { return $dialog.FileName }
    } finally { $dialog.Dispose() }
}

function Invoke-KeyTransfer([bool]$saving) {
    $path = Select-BackupFile $saving
    if (!$path) { return }
    if ($saving -and (Test-Path -LiteralPath $path)) {
        Write-Host (Localize '文件已存在，请换一个文件名。' 'File already exists. Choose a different name.') -ForegroundColor Yellow
        return
    }
    $prompt = if ($saving) {
        Localize '设置独立的迁移密码（至少 12 个字符）' 'Choose a separate migration passphrase (12+ characters)'
    } elseif ([Path]::GetExtension($path) -eq '.pem') {
        Localize '输入原 PEM 私钥密码' 'Enter the original PEM passphrase'
    } else {
        Localize '输入导出时设置的迁移密码' 'Enter the migration passphrase chosen at export'
    }
    $pass = Read-Host $prompt -AsSecureString
    try {
        if (!$pass.Length) { return }
        if ($saving) {
            if ($pass.Length -lt 12) {
                Write-Host (Localize '密码至少需要 12 个字符。' 'Use at least 12 characters.') -ForegroundColor Yellow
                return
            }
            $confirm = Read-Host (Localize '再次输入迁移密码' 'Confirm the migration passphrase') -AsSecureString
            try {
                if (![string]::Equals([Net.NetworkCredential]::new('', $pass).Password, [Net.NetworkCredential]::new('', $confirm).Password)) {
                    Write-Host (Localize '两次密码不一致，已取消。' 'Passphrases differ. Export cancelled.') -ForegroundColor Yellow
                    return
                }
            } finally { $confirm.Dispose() }
            Export-SigningBackup $path $pass
            Write-Host (Localize '备份已导出并验证。请将迁移密码单独保存在密码管理器中。' 'Backup exported and verified. Save the passphrase separately in a password manager.') -ForegroundColor Green
            Write-Host $path
        } elseif (Import-SigningBackup $path $pass) {
            Write-Host (Localize '导入成功，已为当前 Windows 用户登记密码并验证签名密钥。' 'Imported and verified. The signing passphrase is registered for this Windows user.') -ForegroundColor Green
        } else {
            Write-Host (Localize '本机已登记正确的签名密钥，无需覆盖。' 'The correct key is already registered. No changes made.') -ForegroundColor Green
        }
    } finally { $pass.Dispose() }
}

function Show-SigningKeyHelp {
    Write-Host ''
    Write-Host (Localize '使用帮助 · 发布签名换机' 'Help · Move release signing to a new PC') -ForegroundColor Cyan
    if ($chinese) {
        Write-Host @'
两台电脑都需要 PowerShell 7.5+ 和可信的项目副本。

旧电脑 · 导出
  用原发布账号选 1，在项目目录外保存新的 .fdlkey 文件。
  设置并确认至少 12 个字符的迁移密码，等到提示备份已验证。
  备份可存入 OneDrive。请将密码单独保存在密码管理器中。

新电脑 · 导入和验证
  用将来发布的 Windows 账号选 2，选择备份文件并输入对应密码。
  工具会核对项目公钥，再为当前账号登记密码。无需复制 .dpapi 文件。
  选 3 检查密钥，确认通过后再停用旧电脑。选 0 退出。

应该输入哪个密码？
  .fdlkey  用导出时设置的迁移密码。如果忘了，旧电脑仍能签名时可重新导出。
  .pem     用原私钥密码。旧电脑选 4 只能查看这个密码。

导入失败时请检查文件、密码和项目公钥。请勿删除原密钥或生成新密钥。
更多排查步骤见项目中的 docs\Signing.zh-CN.md。
'@
    } else {
        Write-Host @'
Use PowerShell 7.5+ and a trusted project copy on both PCs.

Old PC · Export
  Use the original signing account. Choose 1 and save a new .fdlkey file
  outside the project. Set and confirm a migration passphrase of at least
  12 characters. Wait for verification. You can store the file in OneDrive.
  Keep the passphrase separately in a password manager.

New PC · Import and verify
  Sign in as the Windows user who will publish releases. Choose 2, select
  the backup and enter its passphrase. The tool checks the project public
  key and registers the passphrase locally. Leave .dpapi files on the old PC.
  Choose 3 to verify before retiring the old PC. Choose 0 to exit.

Which passphrase?
  .fdlkey  Use the migration passphrase. If lost, export again on the old PC.
  .pem     Use the original key passphrase. Option 4 shows only this one.

If import fails, check the file, passphrase and pinned public key. Keep the
original key. See docs\Signing.en.md in the project for troubleshooting.
'@
    }
    Write-Host (Localize '按回车键返回主菜单' 'Press Enter to return to the main menu') -ForegroundColor Cyan
    [void](Read-Host)
}

function Start-SigningKeyMigration {
    Add-Type -AssemblyName System.Windows.Forms
    Write-Host (Localize 'FRPDeskLink 发布签名迁移' 'FRPDeskLink release key migration') -ForegroundColor Cyan
    Write-Host (Localize '请在自己的电脑上操作。密码输入留空可取消。' 'Use your own PC. Submit a blank password to cancel.')
    while ($true) {
        Write-Host ''
        Write-Host (Localize '  1  旧电脑 · 导出加密备份' '  1  Old PC · Export encrypted backup')
        Write-Host (Localize '  2  新电脑 · 导入并登记密码' '  2  New PC · Import and register passphrase')
        Write-Host (Localize '  3  检查本机签名密钥' '  3  Check local signing key')
        Write-Host (Localize '  4  查看原 PEM 私钥密码' '  4  View original PEM passphrase')
        Write-Host (Localize '  5  使用帮助' '  5  Help')
        Write-Host (Localize '  0  退出' '  0  Exit')
        $choice = Read-Host (Localize '输入序号' 'Select a number')
        if ($null -eq $choice) { return }
        try {
            switch ($choice) {
                '1' { Invoke-KeyTransfer $true }
                '2' { Invoke-KeyTransfer $false }
                '3' {
                    & "$PSScriptRoot\ReleaseKey.ps1" -Action Check | Out-Null
                    Write-Host (Localize '检查通过，本机密钥与项目公钥匹配。' 'Verified. The signing key matches the project public key.') -ForegroundColor Green
                }
                '4' { & "$PSScriptRoot\ReleaseKey.ps1" -Action ShowPassword }
                '5' { Show-SigningKeyHelp }
                '0' { return }
                '' { return }
                default { Write-Host (Localize '请输入 0 到 5。' 'Enter a number from 0 to 5.') }
            }
        } catch {
            # Avoid printing exception data, which may contain sensitive input.
            if ($_.Exception.Message -eq 'Unreadable local password cache.') {
                Write-Host (Localize '无法读取已有的本机密码。若该文件是从旧电脑复制来的，请将它移出签名目录，妥善保存后再重试。' 'Cannot read the local cache. If copied from the old PC, move it to a safe place outside the signing folder and retry.') -ForegroundColor Yellow
                Write-Host $protectedFile
                continue
            }
            $reason = switch ($choice) {
                '1' { Localize '导出失败。请检查本机密钥，并选择项目目录以外的新文件。' 'Export failed. Check the local key and choose a new file outside the project.' }
                '2' { Localize '导入失败。请检查密码、备份文件和项目公钥。已有文件不会被覆盖。' 'Import failed. Check the passphrase, backup and project public key. Existing files are never overwritten.' }
                default { Localize '本机密钥不可用，请检查当前 Windows 用户和项目公钥。' 'Signing key unavailable. Check the Windows account and project public key.' }
            }
            Write-Host $reason -ForegroundColor Yellow
        }
    }
}
