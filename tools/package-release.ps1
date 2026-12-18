param([string]$Repository = '', [switch]$Publish)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = [string]$props.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected MAJOR.MINOR.PATCH version' }
$output = Join-Path $root "artifacts/publish/win-x64-$version"
$releaseDirectory = Join-Path $root "artifacts/releases/$version"
$archive = Join-Path $releaseDirectory 'nox-windows-x64.zip'
if (Test-Path $archive) { throw "Release archive already exists: $archive" }
& dotnet publish (Join-Path $root 'src/Nox.Desktop') -c Release -r win-x64 --self-contained true -o $output
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
New-Item -ItemType Directory -Force $releaseDirectory | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($output, $archive)
$hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$archive.sha256" -Encoding ASCII -Value "$hash  nox-windows-x64.zip"
Write-Output "EXE: $output/NoxVpn.exe"
Write-Output "ZIP: $archive"
Write-Output "SHA-256: $hash"
if ($Publish) {
    if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw 'Use -Repository owner/repo' }
    & gh release create "windows-v$version" $archive "$archive.sha256" --repo $Repository --title "NOX Windows $version" --generate-notes
    if ($LASTEXITCODE -ne 0) { throw 'GitHub release failed' }
}
