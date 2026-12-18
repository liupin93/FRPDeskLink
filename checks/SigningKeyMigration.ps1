#requires -Version 7.5
# Run against a disposable checkout and two simulated user profiles. Never load production keys.
$ErrorActionPreference = 'Stop'
$workspace = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$temp = Join-Path $workspace '.work'
if (Test-Path -LiteralPath $temp) {
    if ((Get-Item -LiteralPath $temp -Force).LinkType) { throw 'Refusing linked test workspace.' }
}
$sandbox = Join-Path $temp ("signing-" + [guid]::NewGuid().ToString('N'))
$checkout = Join-Path $sandbox 'test project'
$oldProfile = $env:USERPROFILE
function Assert-Result([bool]$ok, [string]$label) {
    if (!$ok) { throw "FAILED $label" }
    Write-Host "PASS $label"
}
function Assert-Rejected([scriptblock]$test, [string]$label) {
    $rejected = $false
    try { & $test | Out-Null } catch { $rejected = $true }
    Assert-Result $rejected $label
}
try {
    foreach ($name in 'tools','src') { [void][IO.Directory]::CreateDirectory((Join-Path $checkout $name)) }
    foreach ($name in 'ReleaseKey.ps1','SigningKeyMigration.ps1','SigningKey.cmd') {
        Copy-Item -LiteralPath (Join-Path $workspace "tools/$name") -Destination "$checkout/tools"
    }
    $signer = Join-Path $checkout 'tools/ReleaseKey.ps1'
    $env:USERPROFILE = Join-Path $sandbox 'original'
    # A new PC needs help before it has any signing files.
    & {
        $culture = [Globalization.CultureInfo]::CurrentUICulture
        function Read-Host { $answers.Dequeue() }
        try {
            foreach ($language in 'zh-CN','en-US') {
                [Globalization.CultureInfo]::CurrentUICulture = $language
                $answers = [Collections.Generic.Queue[string]]::new([string[]]@('5','','0'))
                $screen = & $signer -Action Migrate 6>&1 | Out-String
                $label = if ($language -eq 'zh-CN') { '5  使用帮助' } else { '5  Help' }
                Assert-Result ($answers.Count -eq 0 -and [regex]::Matches($screen, $label).Count -eq 2 -and
                    $screen.Contains('.fdlkey') -and $screen.Contains('.pem') -and
                    !(Test-Path -LiteralPath $env:USERPROFILE)) "Help and return without a key ($language)"
            }
        } finally { [Globalization.CultureInfo]::CurrentUICulture = $culture }
    }
    . $signer -Action Initialize | Out-Null
    . "$checkout/tools/SigningKeyMigration.ps1"
    $originalPem = $privateFile
    $originalPassword = Read-LocalPassword
    $phrase = ConvertTo-SecureString ("测试 " + [guid]::NewGuid()) -AsPlainText -Force
    $wrong = ConvertTo-SecureString ([guid]::NewGuid().ToString()) -AsPlainText -Force
    $backup = Join-Path $sandbox '签名 backup.fdlkey'
    $short = ConvertTo-SecureString 'short' -AsPlainText -Force
    Assert-Rejected { Export-SigningBackup $backup $short } 'Short migration passphrase'
    # Only the file picker and masked input are simulated. Exercise the same flow as the menu.
    & {
        function Select-BackupFile { $backup }
        function Read-Host { $phrase.Copy() }
        Invoke-KeyTransfer $true 6>$null
    }
    $content = Read-KeyFile $backup
    $text = [Text.Encoding]::UTF8.GetString($content)
    Assert-Result (!$text.Contains($originalPassword) -and !$text.Contains('PRIVATE KEY')) 'No plaintext passphrase or PEM'
    Assert-Rejected { Export-SigningBackup $backup $phrase } 'Backup cannot overwrite another file'
    Assert-Rejected { Export-SigningBackup "$checkout/tools/unsafe.fdlkey" $phrase } 'Project export blocked'
    $env:USERPROFILE = Join-Path $sandbox 'new PC'
    $directory = Join-Path $env:USERPROFILE 'AppData/Local/FRPDeskLink-Signing'
    $privateFile = Join-Path $directory 'release-signing.encrypted.pem'
    $protectedFile = Join-Path $directory 'release-password.dpapi'
    Assert-Rejected { Import-SigningBackup $backup $wrong } 'Incorrect migration passphrase'
    $content[-1] = $content[-1] -bxor 1
    [IO.File]::WriteAllBytes("$backup.bad", $content)
    Assert-Rejected { Import-SigningBackup "$backup.bad" $phrase } 'Modified backup'
    $trusted = [IO.File]::ReadAllText($publicFile)
    [IO.File]::WriteAllText($publicFile, 'different public key')
    Assert-Rejected { Import-SigningBackup $backup $phrase } 'Different pinned key'
    [IO.File]::WriteAllText($publicFile, $trusted)
    Assert-Result (!(Test-Path -LiteralPath $directory)) 'Rejected imports created no signing directory'
    Assert-Rejected {
        function Read-LocalPassword { throw 'Simulated failure to read back the new cache.' }
        Import-SigningBackup $backup $phrase
    } 'Failure to verify a newly written cache'
    Assert-Result ((Test-Path $directory) -and !(Test-Path $privateFile) -and !(Test-Path $protectedFile)) 'Failed registration rolls back both files'
    [IO.File]::WriteAllText($privateFile, 'existing file')
    Assert-Rejected { Import-SigningBackup $backup $phrase } 'Conflicting local key'
    Assert-Result ([IO.File]::ReadAllText($privateFile) -ceq 'existing file' -and !(Test-Path $protectedFile)) 'Unrelated file unchanged'
    [IO.File]::Delete($privateFile)
    & {
        function Select-BackupFile { $backup }
        function Read-Host { $phrase.Copy() }
        Invoke-KeyTransfer $false 6>$null
    }
    Assert-Result ((Test-Path $privateFile) -and (Test-Path $protectedFile)) 'Fresh registration'
    & $signer -Action Check | Out-Null
    Assert-Result ((Read-LocalPassword) -ceq $originalPassword -and
        (Get-FileHash $privateFile).Hash -ceq (Get-FileHash $originalPem).Hash) 'Original key and passphrase preserved'
    $before = (Get-FileHash $protectedFile).Hash
    Assert-Result (!(Import-SigningBackup $backup $phrase) -and (Get-FileHash $protectedFile).Hash -ceq $before) 'Duplicate import is idempotent'
    $sample = Join-Path $sandbox 'test.json'
    [IO.File]::WriteAllText($sample, '{"test":true}')
    & $signer -Action SignManifest -Archive $sample | Out-Null
    $proof = [IO.File]::ReadAllText($sample) | ConvertFrom-Json
    $verifier = [Security.Cryptography.ECDsa]::Create()
    try {
        $n = 0
        $verifier.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($trusted), [ref]$n)
        Assert-Result ($verifier.VerifyData([Text.Encoding]::UTF8.GetBytes("FRPDeskLink/v2`n" + '{"test":true}'),
            [Convert]::FromBase64String($proof.signature), [Security.Cryptography.HashAlgorithmName]::SHA256)) 'New PC signs for original clients'
    } finally { $verifier.Dispose() }
    [IO.File]::Delete($protectedFile)
    $oldPass = ConvertTo-SecureString $originalPassword -AsPlainText -Force
    Assert-Rejected { Import-SigningBackup $originalPem $wrong } 'Wrong legacy PEM password'
    Assert-Result (Import-SigningBackup $originalPem $oldPass) 'Re-register an existing PEM without a cache'
    & $signer -Action Check | Out-Null
    [IO.File]::WriteAllText($protectedFile, 'unreadable cache')
    Assert-Rejected { Import-SigningBackup $backup $phrase } 'Unusable DPAPI cache requires manual review'
    Assert-Result ([IO.File]::ReadAllText($protectedFile) -ceq 'unreadable cache') 'Previous password cache preserved'
} finally {
    $env:USERPROFILE = $oldProfile
    if (Test-Path -LiteralPath $sandbox) {
        $resolved = (Resolve-Path -LiteralPath $sandbox).ProviderPath
        if ($resolved -cne $sandbox -or [IO.Path]::GetDirectoryName($resolved) -cne $temp -or
            (Get-Item -LiteralPath $sandbox -Force).LinkType -or
            (Get-ChildItem -LiteralPath $sandbox -Recurse -Force -Attributes ReparsePoint)) { throw 'Unsafe cleanup path.' }
        Remove-Item -LiteralPath $resolved -Force -Recurse
    }
}
