#requires -Version 7.5
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Security.Cryptography

param([switch]$SignRelease, [switch]$Bridge, [switch]$Preview)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$project = $PSScriptRoot
$dist = Join-Path $project 'dist'
if ($Preview) { $dist = Join-Path $project '.work/preview/dist' }
$signer = Join-Path $project 'tools/ReleaseKey.ps1'
if ($SignRelease) { & $signer -Action Check }
else { $dist = Join-Path $dist 'local' }
$clientProject = Join-Path $project 'src/FRPDeskLink.csproj'
$version = ([xml][File]::ReadAllText($clientProject)).Project.PropertyGroup.Version
$temporary = Join-Path $project ('.work/release-' + [guid]::NewGuid().ToString('N'))
$delivery = Join-Path $temporary 'dist'
$layout = Join-Path $temporary 'layout'
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$frpc = Join-Path $project 'frp/frpc.exe'
$frpVersion = (& $frpc -v).Trim()
if ($LASTEXITCODE -ne 0 -or $frpVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Unexpected frpc version.' }
$metadata = Invoke-RestMethod 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json' -TimeoutSec 30
$runtime = $metadata.'latest-runtime'
if ($runtime -notmatch '^10\.0\.\d+$') { throw 'Invalid .NET 10 metadata.' }
$release = $metadata.releases | Where-Object { $_.runtime.version -eq $runtime -and $_.windowsdesktop.version -eq $runtime } | Select-Object -First 1
if (!$release) { throw 'Matching stable Core and Desktop runtimes are required.' }

function Write-ReleaseManifest([string]$path, $body) {
    [File]::WriteAllText($path, (ConvertTo-Json -InputObject $body -Depth 8 -Compress))
    if ($SignRelease) { & $signer -Action SignManifest -Archive $path }
}

function Read-ReleaseCatalog([string]$path) {
    $text = [File]::ReadAllText($path)
    if ($SignRelease) {
        if ($text -cnotmatch ',"signature":"([A-Za-z0-9+/]{86}==)"}$') { throw 'Missing catalog signature.' }
        $signature = [Convert]::FromBase64String($Matches[1])
        $body = $text.Substring(0,$text.Length-$Matches[0].Length) + '}'
        $public = [File]::ReadAllText((Join-Path $project 'src/ReleasePublicKey.txt'))
        $key = [ECDsa]::Create()
        try {
            $consumed = 0
            $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($public), [ref]$consumed)
            if (!$key.VerifyData([Text.Encoding]::UTF8.GetBytes("FRPDeskLink/v2`n" + $body),$signature,[HashAlgorithmName]::SHA256)) {
                throw 'Invalid catalog signature. Refusing to reuse archives.'
            }
        } finally { $key.Dispose() }
    }
    return ConvertFrom-Json -InputObject $text
}

function Get-ReleaseHash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }

function Get-ArchiveMetadata([string]$path, [string]$relative, [string]$number) {
    $stream = [File]::OpenRead($path)
    $sha = [IncrementalHash]::CreateHash([HashAlgorithmName]::SHA1)
    try {
        $sha.AppendData([Text.Encoding]::ASCII.GetBytes("blob $($stream.Length)" + [char]0))
        $buffer = [byte[]]::new(131072)
        while (($count = $stream.Read($buffer)) -gt 0) { $sha.AppendData($buffer,0,$count) }
        return [ordered]@{version=$number;file=$relative;size=$stream.Length;sha256=(Get-ReleaseHash $path);
            blob=[Convert]::ToHexString($sha.GetHashAndReset()).ToLowerInvariant()}
    } finally { $sha.Dispose(); $stream.Dispose() }
}

function New-ReleaseArchive([string]$relative, [string]$number, [string[]]$names) {
    $path = Join-Path $delivery $relative
    $prior = Join-Path $dist $relative
    if ((Test-Path -LiteralPath $prior) -and ($SignRelease -or $relative -match '^(runtime|frp)/')) {
        $existing = [ZipFile]::OpenRead($prior)
        try {
            if ($existing.Entries.Count -ne $names.Count) { throw "Existing archive differs: $relative" }
            foreach ($name in $names) {
                $entry = $existing.GetEntry($name)
                if (!$entry) { throw "Missing $name in $relative" }
                $inputStream = $entry.Open()
                try { $hash = [Convert]::ToHexString([SHA256]::HashData($inputStream)) }
                finally { $inputStream.Dispose() }
                if ($hash -ne (Get-ReleaseHash (Join-Path $layout $name))) { throw "Version content conflict: $relative / $name" }
            }
        } finally { $existing.Dispose() }
        $path = $prior
    } else {
        [void][Directory]::CreateDirectory([Path]::GetDirectoryName($path))
        $zip = [ZipFile]::Open($path,[ZipArchiveMode]::Create)
        try {
            foreach ($name in $names) {
                $entry = $zip.CreateEntry($name,[CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                $sourceStream = [File]::OpenRead((Join-Path $layout $name))
                $destinationStream = $entry.Open()
                try { $sourceStream.CopyTo($destinationStream) }
                finally { $destinationStream.Dispose(); $sourceStream.Dispose() }
            }
        } finally { $zip.Dispose() }
    }
    return Get-ArchiveMetadata $path $relative $number
}

function Initialize-DesktopRuntime {
    # Use only Microsoft's checksummed binaries. Do not copy a system-wide runtime.
    foreach ($pair in @(@($release.runtime,'dotnet-runtime-win-x64.zip'),@($release.windowsdesktop,'windowsdesktop-runtime-win-x64.zip'))) {
        $item = $pair[0].files | Where-Object { $_.name -eq $pair[1] -and $_.rid -eq 'win-x64' }
        if ($item.url -notmatch '^https://builds\.dotnet\.microsoft\.com/dotnet/' -or $item.hash -notmatch '^[0-9a-f]{128}$') { throw 'Unexpected runtime feed.' }
        $path = Join-Path $temporary $item.name
        Invoke-WebRequest $item.url -OutFile $path -TimeoutSec 300
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA512).Hash -ne $item.hash) { throw 'Runtime checksum mismatch.' }
        $archive = [ZipFile]::OpenRead($path)
        try {
            foreach ($entry in $archive.Entries) {
                $name = $entry.FullName
                if ($name -notmatch '^(host/fxr|shared/Microsoft\.(NETCore|WindowsDesktop)\.App)/10\.0\.\d+/(zh-Hans/)?[a-zA-Z0-9._-]+$') { continue }
                if ($entry.Name -in @('.','..')) { throw 'Invalid runtime entry.' }
                $target = Join-Path $layout "dotnet/$name"
                [void][Directory]::CreateDirectory([Path]::GetDirectoryName($target))
                [ZipFileExtensions]::ExtractToFile($entry,$target)
            }
        } finally { $archive.Dispose() }
    }
    $corePack = Join-Path $nuget "microsoft.netcore.app.runtime.win-x64/$runtime"
    $desktopPack = Join-Path $nuget "microsoft.windowsdesktop.app.runtime.win-x64/$runtime"
    if (!(Test-Path -LiteralPath "$desktopPack/LICENSE") -or !(Test-Path -LiteralPath "$corePack/LICENSE.TXT")) {
        dotnet restore $clientProject --artifacts-path "$temporary/packs" -p:SelfContained=true -p:RuntimeFrameworkVersion=$runtime
        if ($LASTEXITCODE) { throw 'Cannot restore runtime licenses.' }
    }
    [File]::Copy("$corePack/LICENSE.TXT","$layout/licenses/dotnet.txt")
    [File]::Copy("$desktopPack/LICENSE","$layout/licenses/desktop.txt")
    [File]::Copy("$corePack/THIRD-PARTY-NOTICES.TXT","$layout/licenses/dotnet-third-party.txt")
}

function Publish-Bridge {
    if ($frpVersion -ne '0.68.1' -or (Get-ReleaseHash $frpc) -ne '3C1E9A6F9EABBE41D3A515819E3E4B5FD8CA340A84971C017479E9E25B75845D') { throw 'Bridge requires the original frpc 0.68.1.' }
    $folder = Join-Path $temporary 'FRPDeskLink-1.7.5-win-x64'
    dotnet publish $clientProject --artifacts-path "$temporary/bridge" -c Release -r win-x64 -p:Version=1.7.5 -p:RuntimeFrameworkVersion=$runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans -o $folder
    if ($LASTEXITCODE) { throw 'Bridge build failed.' }
    Copy-Item -LiteralPath "$layout/licenses" -Destination $folder -Recurse
    Copy-Item -LiteralPath "$layout/LICENSE" -Destination $folder
    $archive = Join-Path $delivery 'FRPDeskLink-v1.7.5-win-x64.zip'
    [ZipFile]::CreateFromDirectory($folder,$archive,[CompressionLevel]::Optimal,$true)
    if ($SignRelease) { & $signer -Action Sign -Archive $archive -Executable "$folder/FRPDeskLink.exe" }
}

try {
    [void][Directory]::CreateDirectory($delivery)
    [void][Directory]::CreateDirectory("$layout/licenses")
    [void][Directory]::CreateDirectory("$layout/tools")
    $previous = $null
    if (Test-Path -LiteralPath "$dist/latest.json") {
        $previous = Read-ReleaseCatalog "$dist/latest.json"
        if ($SignRelease -and [version]$previous.version -ge [version]$version) { throw 'A signed version is immutable. Increase the app version.' }
        if ([version]$previous.runtime.version -gt [version]$runtime -or [version]$previous.frpc.version -gt [version]$frpVersion) {
            throw 'Component downgrade denied.'
        }
    }
    $localBuild = (!$SignRelease).ToString().ToLowerInvariant()
    dotnet publish $clientProject --artifacts-path "$temporary/app" -c Release -r win-x64 --self-contained false -p:SplitPublish=true -p:LocalBuild=$localBuild -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans -o "$temporary/client"
    if ($LASTEXITCODE) { throw 'Client build failed.' }
    dotnet publish "$project/maintenance/Maintenance.csproj" --artifacts-path "$temporary/aot" -c Release -r win-x64 -p:RuntimeFrameworkVersion=$runtime -o "$temporary/tools"
    if ($LASTEXITCODE) { throw 'Maintenance build failed.' }
    [File]::Copy("$temporary/client/FRPDeskLink.exe","$layout/FRPDeskLink.exe")
    [File]::Copy("$temporary/tools/Maintenance.exe","$layout/tools/Maintenance.exe")
    foreach ($binary in @("$layout/FRPDeskLink.exe","$layout/tools/Maintenance.exe")) {
        $bytes = [File]::ReadAllBytes($binary)
        foreach ($encoding in @([Text.Encoding]::Latin1, [Text.Encoding]::Unicode)) {
            $text = $encoding.GetString($bytes)
            foreach ($localPath in @($project,$env:USERPROFILE)) {
                if ($localPath -and $text.Contains($localPath,[StringComparison]::OrdinalIgnoreCase)) {
                    throw "Local build path found in $([Path]::GetFileName($binary))"
                }
            }
        }
    }
    [File]::Copy("$project/LICENSE","$layout/LICENSE")
    [File]::Copy($frpc,"$layout/frpc.exe")
    [File]::Copy("$project/licenses/frp-LICENSE.txt","$layout/licenses/frp.txt")

    $runtimePath = "runtime/dotnet-desktop-$runtime-win-x64.zip"
    $frpPath = "frp/frpc-$frpVersion-win-x64.zip"
    $runtimeFile = Join-Path $dist $runtimePath
    if ($previous -and $previous.runtime.version -eq $runtime -and (Test-Path -LiteralPath $runtimeFile)) {
        if ((Get-ReleaseHash $runtimeFile) -ne $previous.runtime.sha256) { throw 'Existing runtime is damaged.' }
        [ZipFile]::ExtractToDirectory($runtimeFile,$layout)
    } else { Initialize-DesktopRuntime }
    $runtimeFiles = @('licenses/desktop.txt','licenses/dotnet.txt','licenses/dotnet-third-party.txt') + @(
        Get-ChildItem -LiteralPath "$layout/dotnet" -File -Recurse -Force |
            ForEach-Object { [Path]::GetRelativePath($layout,$_.FullName).Replace('\','/') } | Sort-Object)
    $frpFiles = @('frpc.exe','licenses/frp.txt')
    $clientFiles = @('FRPDeskLink.exe','tools/Maintenance.exe','LICENSE')
    $files = [ordered]@{}
    foreach ($name in ($clientFiles + $runtimeFiles + $frpFiles)) { $files.Add($name,(Get-ReleaseHash "$layout/$name")) }
    $runtimePart = New-ReleaseArchive $runtimePath $runtime $runtimeFiles
    $frpcPart = New-ReleaseArchive $frpPath $frpVersion $frpFiles
    foreach ($component in @('runtime','frpc')) {
        $part = if ($component -eq 'runtime') { $runtimePart } else { $frpcPart }
        if ($previous -and $previous.$component.version -eq $part.version -and $previous.$component.sha256 -ne $part.sha256) {
            throw "Cannot replace the existing $component version."
        }
    }
    Write-ReleaseManifest "$layout/release.json" ([ordered]@{type='installed';platform='win-x64';version=$version;
        runtime=$runtimePart;frpc=$frpcPart;files=$files})
    $clientFiles += 'release.json'
    $clientPath = "client/FRPDeskLink-v$version-win-x64.zip"
    $fullPath = "full/FRPDeskLink-v$version-full-win-x64.zip"
    $clientPart = New-ReleaseArchive $clientPath $version $clientFiles
    $fullPart = New-ReleaseArchive $fullPath $version ($clientFiles + $runtimeFiles + $frpFiles)
    Write-ReleaseManifest "$delivery/latest.json" ([ordered]@{type='catalog';platform='win-x64';version=$version;
        client=$clientPart;runtime=$runtimePart;frpc=$frpcPart;full=$fullPart;installHash=(Get-ReleaseHash "$layout/release.json")})
    if ($Bridge) { Publish-Bridge }
    $published = @(Get-ChildItem -LiteralPath $delivery -File -Recurse -Filter '*.zip')
    foreach ($item in $published) {
        $destination = Join-Path $dist ([Path]::GetRelativePath($delivery,$item.FullName))
        if ($SignRelease -and [File]::Exists($destination)) { throw "Release already exists: $destination" }
        if ($item.Length -ge 100MB) { throw "ZIP exceeds repository size limit: $($item.Name)" }
    }
    foreach ($item in ($published + (Get-Item -LiteralPath "$delivery/latest.json"))) {
        $destination = Join-Path $dist ([Path]::GetRelativePath($delivery,$item.FullName))
        [void][Directory]::CreateDirectory([Path]::GetDirectoryName($destination))
        [File]::Move($item.FullName,$destination,$true)
        Write-Output $destination
    }
} finally {
    if (Test-Path -LiteralPath $temporary) {
        $resolved = (Resolve-Path -LiteralPath $temporary).Path
        $parent = [Path]::GetFullPath((Join-Path $project '.work'))
        if ([Path]::GetDirectoryName($resolved) -eq $parent -and [Path]::GetFileName($resolved) -match '^release-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
