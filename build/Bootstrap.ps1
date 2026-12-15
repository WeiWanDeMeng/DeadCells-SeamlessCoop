# Build machine only. The portable package does not download build tools.
$ErrorActionPreference = 'Stop'
chcp 65001 | Out-Null
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
New-Item -ItemType Directory -Path '.work' -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Install-VerifiedArchive([string]$Uri, [string]$Name, [string]$Folder, [string]$Stamp, [string]$Algorithm, [string]$Digest) {
    $archive = Join-Path $PWD ".work/$Name.zip"
    $destination = Join-Path $PWD ".work/$Folder"
    if (!(Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest -Uri $Uri -OutFile "$archive.download" -UseBasicParsing
        if ((Get-FileHash -LiteralPath "$archive.download" -Algorithm $Algorithm).Hash -ne $Digest) { throw "Digest mismatch for $Name" }
        Move-Item -LiteralPath "$archive.download" -Destination $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm $Algorithm).Hash -ne $Digest) { throw "Digest mismatch for $archive" }
    if (Test-Path -LiteralPath "$destination/$Stamp") { return }
    if (Test-Path -LiteralPath $destination) { throw "Unexpected existing directory $destination" }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $destination)
    if (!(Test-Path -LiteralPath "$destination/$Stamp")) { throw "Missing $Stamp" }
}

Install-VerifiedArchive 'https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-win-x64.zip' 'sdk11' 'dotnet' 'sdk/11.0.101/dotnet.dll' SHA512 '990af75124d50732a6a9455cef83ed6bdccb47e46a0aec558cddebcc7767efb7e2d84e1464dbf14f9343d00fbbee24ab43d3a82be0752e0736103a6be73d788f'
Install-VerifiedArchive 'https://github.com/dead-cells-core-modding/core/releases/download/v35.16.4/win-x64.zip' 'dccm' 'dccm' 'core/mdk/build/build.props' SHA256 'A0ACDB0FF1A29436FBC029AC94B6BF2BC46C973AA0BA6D9FAF5C572D3F772ACD'
Write-Output 'Build tools ready.'

