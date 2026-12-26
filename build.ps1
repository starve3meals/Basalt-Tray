# 在 Windows x64 自带的 .NET Framework 上构建，不下载依赖。
[CmdletBinding()]
param([switch]$Test,[switch]$CheckOnly,[switch]$Package)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$bin = Join-Path $PSScriptRoot 'bin'
$obj = Join-Path $PSScriptRoot 'obj'
$dist = Join-Path $PSScriptRoot 'dist'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Missing Windows .NET Framework x64 compiler.' }
$refs = @('/r:System.Management.dll','/r:System.Web.Extensions.dll','/r:System.Core.dll',
          '/r:System.Numerics.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll',
          '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:Microsoft.CSharp.dll',
          "/r:$framework\WPF\PresentationCore.dll","/r:$framework\WPF\PresentationFramework.dll",
          "/r:$framework\WPF\WindowsBase.dll",'/r:System.Xaml.dll')
$common = @('/nologo','/utf8output','/codepage:65001','/platform:x64','/optimize+','/warn:4','/warnaserror+',
            "/resource:$src\Flyout.xaml,BasaltTray.Flyout","/win32manifest:$src\app.manifest")
$files = @(Get-ChildItem -LiteralPath $src -File -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$exe = Join-Path $bin 'BasaltTray.exe'
if (!$CheckOnly) {
    [void][IO.Directory]::CreateDirectory($bin)
    $icon = @()
    if (Test-Path -LiteralPath 'D:\Basalt\Basalt.ico') { $icon = @('/win32icon:D:\Basalt\Basalt.ico') }
    & $compiler @common @refs @icon '/target:winexe' "/out:$exe" @files
    if ($LASTEXITCODE) { throw 'Basalt Tray build failed.' }
    Copy-Item -LiteralPath "$src\BasaltTray.exe.config" -Destination "$exe.config"
    Write-Output "Built $exe"
}
if ($Test -or $CheckOnly) {
    [void][IO.Directory]::CreateDirectory($obj)
    $spec = Join-Path $obj 'TrayTests.exe'
    $tests = @(Get-ChildItem -LiteralPath "$PSScriptRoot\tests" -File -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
    & $compiler @common @refs '/target:exe' '/main:BasaltTray.Tests' "/out:$spec" @files @tests
    if ($LASTEXITCODE) { throw 'Test build failed.' }
    Copy-Item -LiteralPath "$src\BasaltTray.exe.config" -Destination "$spec.config"
    & $spec
    if ($LASTEXITCODE) { throw 'Tests failed.' }
}
if ($Package) {
    if ($CheckOnly -or !(Test-Path -LiteralPath $exe)) { throw 'Cannot package without building BasaltTray.exe.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $asmVer = [Reflection.AssemblyName]::GetAssemblyName($exe).Version
    $ver = '{0}.{1}.{2}' -f $asmVer.Major, $asmVer.Minor, [Math]::Max(0, $asmVer.Build)
    $tag = "v$ver"
    $assetName = "BasaltTray-$tag-windows-x64.zip"
    $stageRoot = Join-Path $obj "pkg-$tag"
    if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
    [void][IO.Directory]::CreateDirectory($stageRoot)
    [void][IO.Directory]::CreateDirectory((Join-Path $stageRoot 'opencode'))
    [void][IO.Directory]::CreateDirectory($dist)

    Copy-Item -LiteralPath $exe -Destination (Join-Path $stageRoot 'BasaltTray.exe')
    Copy-Item -LiteralPath "$exe.config" -Destination (Join-Path $stageRoot 'BasaltTray.exe.config')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'opencode\basalt-tray.js') -Destination (Join-Path $stageRoot 'opencode\basalt-tray.js')
    foreach ($doc in @('README.md','README.en.md','LICENSE')) {
        $docPath = Join-Path $PSScriptRoot $doc
        if (Test-Path -LiteralPath $docPath) { Copy-Item -LiteralPath $docPath -Destination (Join-Path $stageRoot $doc) }
    }

    $zipPath = Join-Path $dist $assetName
    [IO.Compression.ZipFile]::CreateFromDirectory($stageRoot, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $zipSize = (Get-Item -LiteralPath $zipPath).Length
    $zipSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()

    $manifestObj = [ordered]@{
        schema  = 1
        product = 'BasaltTray'
        version = $ver
        tag     = $tag
        asset   = [ordered]@{
            name   = $assetName
            size   = $zipSize
            sha256 = $zipSha
        }
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $manifestPath = Join-Path $dist 'tray-release.json'
    [IO.File]::WriteAllText($manifestPath, ($manifestObj | ConvertTo-Json -Depth 4), $utf8NoBom)
    $sumsPath = Join-Path $dist 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($sumsPath, "$zipSha  $assetName`n", $utf8NoBom)
    Remove-Item -LiteralPath $stageRoot -Recurse -Force
    Write-Output "Packaged $zipPath ($zipSize bytes, sha256=$zipSha)"
}
