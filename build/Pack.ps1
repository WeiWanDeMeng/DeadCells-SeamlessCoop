param([string]$Output = 'dist')
$ErrorActionPreference = 'Stop'
chcp 65001 | Out-Null
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
$repo = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $repo
$env:DOTNET_ROOT = (Resolve-Path '.work/dotnet').Path
$env:DOTNET_CLI_HOME = (Resolve-Path '.work').Path
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
$dccm = (Resolve-Path '.work/dccm').Path
$env:DCCM_MDK_ROOT = Join-Path $dccm 'core/mdk'
$version = (Get-Content -LiteralPath "$dccm/ModCoreVersion.txt" -Encoding UTF8 -Raw).Trim()
if ($version -ne '35.16.4') { throw 'DCCM v35.16.4 required' }
$rt = '11.0.1'
if (!(Test-Path -LiteralPath "$env:DOTNET_ROOT/shared/Microsoft.NETCore.App/$rt/coreclr.dll")) { throw '.NET 11.0.1 win-x64 required' }
dotnet build src -c Release --nologo
if ($LASTEXITCODE) { throw 'Build failed' }
dotnet publish launcher -c Release -o .work/launcher --nologo
if ($LASTEXITCODE) { throw 'Launcher build failed' }

# Always stage a fresh distribution. Logs, user settings, original assets and saves stay out.
$stage = Join-Path $repo ('.work/stage-' + [guid]::NewGuid().ToString('N'))
$pack = Join-Path $stage 'SeamlessCoop'
function Copy-PackageFiles([string]$From, [string]$Into, [string[]]$Include) {
    $target = Join-Path $pack $Into
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    foreach ($pattern in $Include) {
        $files = Get-ChildItem -LiteralPath $From -File -Filter $pattern
        if (!$files) { throw "No $pattern in $From" }
        $files | Copy-Item -Destination $target
    }
}
Copy-PackageFiles '.work/launcher' '.' @('PlayCoop.exe','PlayCoop.dll','PlayCoop.*json','Steamworks.NET.dll')
Copy-PackageFiles $dccm '.' @('ModCoreVersion.txt')
Copy-PackageFiles "$dccm/core/host" 'core/host' @('*.dll','*.json','res.pak')
Copy-PackageFiles "$dccm/core/native/win-x64" 'core/native/win-x64' @('*.dll','*.hdll','nativemembers.json')
Copy-PackageFiles "$dccm/core/native/win-x64/tinycc" 'core/native/win-x64/tinycc' @('*')
Copy-PackageFiles "$dccm/plugins/ModCore.ModLoader.Default" 'plugins/ModCore.ModLoader.Default' @('*.dll')
Copy-PackageFiles 'bridge/bin/Release/net11.0' 'plugins/SeamlessCoop.Achievements' @('SeamlessCoop.Achievements.dll')
Copy-PackageFiles 'build/defaults' 'config' @('SteamAchievements.json')
Copy-PackageFiles 'src/bin/Release/net11.0/output/SeamlessCoop' 'mods/SeamlessCoop' @('SeamlessCoop.dll','res.pak','modinfo.json')
Copy-PackageFiles "$env:DOTNET_ROOT" 'runtime' @('dotnet.exe','LICENSE.txt','ThirdPartyNotices.txt')
Copy-PackageFiles "$env:DOTNET_ROOT/host/fxr/$rt" "runtime/host/fxr/$rt" @('hostfxr.dll')
Copy-PackageFiles "$env:DOTNET_ROOT/shared/Microsoft.NETCore.App/$rt" "runtime/shared/Microsoft.NETCore.App/$rt" @('*.dll','*.json')
Copy-PackageFiles 'licenses' 'licenses' @('*.txt')
Copy-PackageFiles '.' '.' @('LICENSE')
if (Test-Path -LiteralPath 'QuickStart.txt') { Copy-PackageFiles '.' '.' @('QuickStart.txt') }

$out = (New-Item -ItemType Directory -Path $Output -Force).FullName
$modInfo = Get-Content -Encoding UTF8 -Raw -LiteralPath "$pack/mods/SeamlessCoop/modinfo.json" | ConvertFrom-Json
if ([Reflection.AssemblyName]::GetAssemblyName("$pack/PlayCoop.dll").Version.ToString(3) -ne $modInfo.version -or
    $modInfo.dccmversion -ne $version) { throw 'Inconsistent launcher, mod or DCCM versions' }
$achievements = Get-Content -LiteralPath "$pack/config/SteamAchievements.json" -Encoding UTF8 -Raw | ConvertFrom-Json
if ($achievements.enabled -isnot [bool] -or !$achievements.enabled) { throw 'Full package must default to Steam achievements enabled' }
$zip = Join-Path $out "SeamlessCoop-$($modInfo.version)-win-x64.zip"
if (Test-Path -LiteralPath "$pack/core/mdk") { throw 'Unexpected development files' }
$files = Get-ChildItem -LiteralPath $pack -File -Recurse
if ($files | Where-Object { $_.Name -match '(^user_|^deadcells|\.log$|\.pdb$|^hlboot\.dat$)' }) { throw 'Unexpected files' }
[IO.Compression.ZipFile]::CreateFromDirectory($stage, "$stage.zip", [IO.Compression.CompressionLevel]::Optimal, $false)
Copy-Item -LiteralPath "$stage.zip" -Destination $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
Set-Content -LiteralPath "$zip.sha256" -Encoding UTF8 -Value "$hash  $([IO.Path]::GetFileName($zip))"
"Packed $($files.Count) files, $([Math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 2)) MiB. SHA-256 $hash"
"Stage $pack"
