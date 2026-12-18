#requires -Version 7.5
using namespace System.Security.Cryptography
using namespace System.Security.AccessControl
using namespace System.Security.Principal
using namespace System.IO
using namespace System.Text

[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Initialize','ShowPassword','RestorePassword','Sign','SignManifest','Check','Migrate')][string]$Action,
    [string]$Archive,
    [string]$Executable
)

$ErrorActionPreference = 'Stop'
$directory = Join-Path $env:USERPROFILE 'AppData\Local\FRPDeskLink-Signing'
$privateFile = Join-Path $directory 'release-signing.encrypted.pem'
$protectedFile = Join-Path $directory 'release-password.dpapi'
$publicFile = Join-Path $PSScriptRoot '..\src\ReleasePublicKey.txt'

function Write-NewKeyFile([string]$path, [byte[]]$bytes) {
    $file = [File]::Open($path, [FileMode]::CreateNew, [FileAccess]::Write, [FileShare]::None)
    try {
        try { $file.Write($bytes,0,$bytes.Length); $file.Flush($true) } finally { $file.Dispose() }
    } catch {
        [File]::Delete($path)
        throw
    }
}

function Save-LocalPassword([string]$value) {
    $clear = [Encoding]::UTF8.GetBytes($value)
    try {
        $cipher = [ProtectedData]::Protect($clear, $null, [DataProtectionScope]::CurrentUser)
        Write-NewKeyFile $protectedFile $cipher
    } finally { [CryptographicOperations]::ZeroMemory($clear) }
}

function Read-LocalPassword {
    $bytes = [ProtectedData]::Unprotect([File]::ReadAllBytes($protectedFile), $null, [DataProtectionScope]::CurrentUser)
    try { return [Encoding]::UTF8.GetString($bytes) } finally { [CryptographicOperations]::ZeroMemory($bytes) }
}

function Set-KeyDirectory {
    $acl = [DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $user = [WindowsIdentity]::GetCurrent().User
    $system = [SecurityIdentifier]::new([WellKnownSidType]::LocalSystemSid,$null)
    foreach ($sid in @($user,$system)) {
        $acl.AddAccessRule([FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $dir = [DirectoryInfo]::new($directory)
    if (!$dir.Exists) { [FileSystemAclExtensions]::Create($dir,$acl) }
    $dir.Refresh()
    if ($dir.Attributes -band [FileAttributes]::ReparsePoint) { throw 'Signing directory must not be a link.' }
    if ([FileSystemAclExtensions]::GetAccessControl($dir).GetOwner([SecurityIdentifier]).Value -ne $user.Value) {
        throw 'Unexpected signing directory owner.'
    }
    [FileSystemAclExtensions]::SetAccessControl($dir,$acl)
}

function Import-VerifiedReleaseKey([ECDsa]$key, [string]$pem, [string]$password) {
    $key.ImportFromEncryptedPem($pem,$password)
    if ([Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne [File]::ReadAllText($publicFile).Trim()) {
        throw 'Signing key does not match the pinned release public key.'
    }
}

if ($Action -eq 'Migrate') {
    . "$PSScriptRoot\SigningKeyMigration.ps1"
    Start-SigningKeyMigration
    return
}

$key = [ECDsa]::Create([ECCurve+NamedCurves]::nistP256)
try {
    if ($Action -eq 'Initialize') {
        foreach ($path in @($privateFile,$protectedFile,$publicFile)) {
            if (Test-Path -LiteralPath $path) { throw 'Existing key material detected. Initialization never replaces a key.' }
        }
        Set-KeyDirectory
        $pbe = [PbeParameters]::new([PbeEncryptionAlgorithm]::Aes256Cbc, [HashAlgorithmName]::SHA256, 600000)
        $password = [Convert]::ToBase64String([RandomNumberGenerator]::GetBytes(32))
        $encrypted = $key.ExportEncryptedPkcs8PrivateKeyPem($password,$pbe)
        Save-LocalPassword $password
        Write-NewKeyFile $privateFile ([Encoding]::ASCII.GetBytes($encrypted))
        $public = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
        [File]::WriteAllText($publicFile,$public + [Environment]::NewLine,[Encoding]::ASCII)
    }
    if ($Action -eq 'RestorePassword') {
        if (Test-Path -LiteralPath $protectedFile) { throw 'A local password already exists. No files changed.' }
        Set-KeyDirectory
        $secret = Read-Host 'Enter your backup passphrase' -AsSecureString
        $password = [Net.NetworkCredential]::new('',$secret).Password
    } else { $password = Read-LocalPassword }
    Import-VerifiedReleaseKey $key ([File]::ReadAllText($privateFile)) $password
    if ($Action -eq 'RestorePassword') { Save-LocalPassword $password }
    if ($Action -eq 'ShowPassword') {
        # Only an explicit interactive command displays the backup password. Never print it to a terminal or log.
        Add-Type -AssemblyName System.Windows.Forms
        $form = [System.Windows.Forms.Form]::new()
        $form.Text = 'FRPDeskLink | 发布私钥备份密码 / Backup passphrase'
        $form.Width = 630
        $form.Height = 145
        $form.StartPosition = 'CenterScreen'
        $field = [System.Windows.Forms.TextBox]::new()
        $field.ReadOnly = $true
        $field.UseSystemPasswordChar = $true
        $field.Text = $password
        $field.Dock = 'Top'
        $field.Font = [System.Drawing.Font]::new('Consolas',12)
        $toggle = [System.Windows.Forms.CheckBox]::new()
        $toggle.Text = '显示密码 / Reveal password'
        $toggle.Dock = 'Bottom'
        $toggle.Add_CheckedChanged({ $field.UseSystemPasswordChar = !$toggle.Checked })
        $form.Controls.Add($field)
        $form.Controls.Add($toggle)
        try { [void]$form.ShowDialog() } finally { $field.Clear(); $form.Dispose() }
    } elseif ($Action -eq 'SignManifest') {
        $body = [File]::ReadAllText($Archive, [Encoding]::UTF8)
        if (!$body.EndsWith('}') -or $body.Contains('"signature":')) { throw 'Expected an unsigned JSON manifest.' }
        $signature = $key.SignData([Encoding]::UTF8.GetBytes("FRPDeskLink/v2`n" + $body),[HashAlgorithmName]::SHA256)
        [File]::WriteAllText($Archive, $body.Substring(0,$body.Length-1) + ',"signature":"' + [Convert]::ToBase64String($signature) + '"}')
    } elseif ($Action -eq 'Sign') {
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($Executable)
        if ($version.ProductName -ne 'FRPDeskLink' -or $version.FilePrivatePart -ne 0) { throw 'Unexpected program metadata.' }
        $number = '{0:D5}.{1:D5}.{2:D5}' -f $version.FileMajorPart,$version.FileMinorPart,$version.FileBuildPart
        $exeHash = (Get-FileHash -LiteralPath $Executable -Algorithm SHA256).Hash
        $stream = [File]::Open($Archive,[FileMode]::Open,[FileAccess]::ReadWrite,[FileShare]::None)
        try {
            $stream.Position = $stream.Length - 22
            $end = [BinaryReader]::new($stream,[Encoding]::ASCII,$true)
            if ($end.ReadUInt32() -ne 0x06054b50) { throw 'Expected a ZIP with an empty comment.' }
            $stream.Position = $stream.Length - 2
            if ($end.ReadUInt16() -ne 0) { throw 'Already signed.' }
            $stream.Position = 0
            $archiveHash = [Convert]::ToHexString([SHA256]::HashData($stream))
            $body = "FDL1|$number|$exeHash|$archiveHash"
            $signature = $key.SignData([Encoding]::ASCII.GetBytes($body),[HashAlgorithmName]::SHA256)
            $receipt = [Encoding]::ASCII.GetBytes($body + '|' + [Convert]::ToBase64String($signature))
            if ($receipt.Length -ne 241) { throw 'Unexpected release signature size.' }
            $stream.Position = $stream.Length - 2
            $stream.Write([BitConverter]::GetBytes([uint16]$receipt.Length))
            $stream.Write($receipt)
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        Write-Output 'Signed ZIP with the pinned release key.'
    } else {
        Write-Output "Verified release key. Encrypted backup: $privateFile"
    }
} finally {
    $key.Dispose()
    $password = $null
    $secret = $null
}
