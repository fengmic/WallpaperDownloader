[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifactsRoot = Join-Path $repositoryRoot 'artifacts'
$publishDirectory = Join-Path $artifactsRoot 'WallpaperDownloader-win-x64'
$zipPath = Join-Path $artifactsRoot 'WallpaperDownloader-win-x64.zip'
$projectPath = Join-Path $repositoryRoot 'src\WallpaperDownloader.App\WallpaperDownloader.App.csproj'

New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
$resolvedArtifactsRoot = (Resolve-Path $artifactsRoot).Path
$publishFullPath = [System.IO.Path]::GetFullPath($publishDirectory)
$artifactsPrefix = $resolvedArtifactsRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
if (-not $publishFullPath.StartsWith($artifactsPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Publish directory resolved outside the repository artifacts folder.'
}

if (Test-Path -LiteralPath $publishDirectory) {
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force
}

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

dotnet publish $projectPath `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output $publishDirectory `
    -p:PublishTrimmed=false `
    -p:PublishSingleFile=false

Get-ChildItem -LiteralPath $publishDirectory -Filter '*.pdb' -File |
    Remove-Item -Force

Compress-Archive -Path (Join-Path $publishDirectory '*') -DestinationPath $zipPath -CompressionLevel Optimal
Write-Host "Published: $publishDirectory"
Write-Host "Archive:   $zipPath"
