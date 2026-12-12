param([switch]$SignRelease)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$project = $PSScriptRoot
$dist = Join-Path $project 'dist'
if ($SignRelease) {
    & (Join-Path $project 'tools\ReleaseKey.ps1') -Action Check
} else {
    # Local builds must never replace a signed release.
    $dist = Join-Path $dist 'local'
}
$version = ([xml](Get-Content -LiteralPath (Join-Path $project 'src\FRPDeskLink.csproj') -Raw -Encoding UTF8)).Project.PropertyGroup.Version
$packageName = "FRPDeskLink-$version-win-x64"
$package = Join-Path $dist $packageName
$temporary = Join-Path $project ('.work\release-' + [guid]::NewGuid().ToString('N'))
$runtimeVersion = '8.0.34'
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$manifest = @('FRPDeskLink.exe','frpc.exe','LICENSE',
    '许可证\frp.txt','许可证\dotnet.txt','许可证\desktop.txt','许可证\dotnet-third-party.txt')
try {
    [void](New-Item -ItemType Directory -Force -Path $temporary)
    $output = Join-Path $temporary $packageName
    dotnet publish (Join-Path $project 'src\FRPDeskLink.csproj') --artifacts-path (Join-Path $temporary 'artifacts') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans -o $output
    if ($LASTEXITCODE -ne 0) { throw '客户端发布失败。' }
    [void](New-Item -ItemType Directory -Force -Path (Join-Path $output '许可证'))
    Copy-Item -LiteralPath (Join-Path $project 'LICENSE') -Destination $output
    Copy-Item -LiteralPath (Join-Path $project 'licenses\frp-LICENSE.txt') -Destination (Join-Path $output '许可证\frp.txt')
    Copy-Item -LiteralPath (Join-Path $nuget "microsoft.netcore.app.runtime.win-x64\$runtimeVersion\LICENSE.TXT") -Destination (Join-Path $output '许可证\dotnet.txt')
    Copy-Item -LiteralPath (Join-Path $nuget "microsoft.windowsdesktop.app.runtime.win-x64\$runtimeVersion\LICENSE") -Destination (Join-Path $output '许可证\desktop.txt')
    Copy-Item -LiteralPath (Join-Path $nuget "microsoft.netcore.app.runtime.win-x64\$runtimeVersion\THIRD-PARTY-NOTICES.TXT") -Destination (Join-Path $output '许可证\dotnet-third-party.txt')
    $actual = @(Get-ChildItem -LiteralPath $output -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($output.Length + 1) })
    if (Compare-Object @($manifest | Sort-Object) @($actual | Sort-Object)) { throw '发布清单与构建输出不一致。' }
    if ((Get-FileHash -LiteralPath (Join-Path $output 'frpc.exe')).Hash -ne (Get-FileHash -LiteralPath (Join-Path $project 'frp\frpc.exe')).Hash) { throw '随包 frpc 校验失败。' }
    $zip = Join-Path $temporary "$packageName.zip"
    Compress-Archive -LiteralPath $output -DestinationPath $zip -CompressionLevel Optimal
    if ($SignRelease) {
        & (Join-Path $project 'tools\ReleaseKey.ps1') -Action Sign -Archive $zip -Executable (Join-Path $output 'FRPDeskLink.exe')
    }
    [void](New-Item -ItemType Directory -Force -Path $package,(Join-Path $package '许可证'))
    foreach($item in $manifest) { Copy-Item -LiteralPath (Join-Path $output $item) -Destination (Join-Path $package $item) -Force }
    # Publish the finished ZIP atomically. Readers may still hold the previous
    # build open, so never truncate its bytes in place.
    $destination = Join-Path $dist "$packageName.zip"
    for ($attempt = 0; ; $attempt++) {
        try {
            if ([IO.File]::Exists($destination)) {
                [IO.File]::Replace($zip,$destination,(Join-Path $temporary 'previous.zip'))
            } else { [IO.File]::Move($zip,$destination) }
            break
        } catch [IO.IOException] {
            if ($attempt -ge 5 -or ![IO.File]::Exists($zip)) { throw }
            Start-Sleep -Milliseconds (150 * ($attempt + 1))
        }
    }
    Write-Output $destination
} finally {
    if(Test-Path -LiteralPath $temporary){
        $resolved=(Resolve-Path -LiteralPath $temporary).Path
        $safeParent=[IO.Path]::GetFullPath((Join-Path $project '.work'))
        if([IO.Path]::GetDirectoryName($resolved) -eq $safeParent -and [IO.Path]::GetFileName($resolved) -match '^release-[0-9a-f]{32}$'){
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}

