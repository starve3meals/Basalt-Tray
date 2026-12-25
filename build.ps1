# 在 Windows x64 自带的 .NET Framework 上构建，不下载依赖。
[CmdletBinding()]
param([switch]$Test,[switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$bin = Join-Path $PSScriptRoot 'bin'
$obj = Join-Path $PSScriptRoot 'obj'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Missing Windows .NET Framework x64 compiler.' }
$refs = @('/r:System.Management.dll','/r:System.Web.Extensions.dll','/r:System.Core.dll',
          '/r:System.Numerics.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll',
          '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:Microsoft.CSharp.dll',
          "/r:$framework\WPF\PresentationCore.dll","/r:$framework\WPF\PresentationFramework.dll",
          "/r:$framework\WPF\WindowsBase.dll",'/r:System.Xaml.dll')
$common = @('/nologo','/utf8output','/codepage:65001','/platform:x64','/optimize+','/warn:4','/warnaserror+',
            "/resource:$src\Flyout.xaml,BasaltTray.Flyout","/win32manifest:$src\app.manifest")
$files = @(Get-ChildItem -LiteralPath $src -File -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
if (!$CheckOnly) {
    [void][IO.Directory]::CreateDirectory($bin)
    $exe = Join-Path $bin 'BasaltTray.exe'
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
