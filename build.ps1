param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$vaultProject = Join-Path $PSScriptRoot 'DesktopLayoutVault.csproj'
[xml]$projectXml = Get-Content -LiteralPath $vaultProject -Raw
$vaultVersion = ($projectXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($vaultVersion)) { throw '无法从 DesktopLayoutVault.csproj 读取版本号。' }
$vaultVersion = $vaultVersion.Trim()
$vaultRelease = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $PSScriptRoot 'release\DesktopLayoutVault-win-x64' }
if (Test-Path -LiteralPath $vaultRelease) { Remove-Item -LiteralPath $vaultRelease -Recurse -Force }
dotnet publish $vaultProject -c Release -r win-x64 --self-contained true `
    '-p:PublishSingleFile=true' `
    '-p:IncludeNativeLibrariesForSelfExtract=true' `
    '-p:EnableCompressionInSingleFile=true' `
    '-p:DebugType=none' `
    '-p:DebugSymbols=false' `
    '-p:IncludeSourceRevisionInInformationalVersion=false' `
    '-p:Deterministic=true' `
    '-p:ContinuousIntegrationBuild=true' `
    "-p:PathMap=$PSScriptRoot=/src/" `
    -o $vaultRelease
if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $vaultRelease '使用说明.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination (Join-Path $vaultRelease 'install.ps1')
$licensePath = Join-Path $PSScriptRoot 'LICENSE'
$zipEntries = @(
    (Join-Path $vaultRelease 'DesktopLayoutVault.exe'),
    (Join-Path $vaultRelease '使用说明.md'),
    (Join-Path $vaultRelease 'install.ps1')
)
if (Test-Path -LiteralPath $licensePath) {
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $vaultRelease 'LICENSE')
    $zipEntries += (Join-Path $vaultRelease 'LICENSE')
}
Get-ChildItem -LiteralPath $vaultRelease -Filter '*.pdb' | Remove-Item
$vaultZipDir = Join-Path $PSScriptRoot 'release'
New-Item -ItemType Directory -Path $vaultZipDir -Force | Out-Null
$vaultZip = Join-Path $vaultZipDir ("DesktopLayoutVault-$vaultVersion-win-x64.zip")
Compress-Archive -LiteralPath $zipEntries -DestinationPath $vaultZip -Force
Write-Output $vaultZip
