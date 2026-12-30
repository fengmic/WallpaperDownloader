[CmdletBinding()]
param([switch]$NoRestore)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifactsRoot = Join-Path $repositoryRoot 'artifacts'
$projectPath = Join-Path $repositoryRoot 'src\WallpaperDownloader.App\WallpaperDownloader.App.csproj'
$name = 'WallpaperDownloader-win-x64'
New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
if ((Get-Item -LiteralPath $artifactsRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'Refusing to publish through a linked artifacts directory.'
}

# Keep the working release intact until both the build and the ZIP are verified.
$stage = Join-Path $artifactsRoot ("build-" + [guid]::NewGuid().ToString('N'))
$publishDirectory = Join-Path $stage $name
$archive = Join-Path $stage "$name.zip"
$extra = @()
if ($NoRestore) { $extra += '--no-restore' }

dotnet publish $projectPath `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output $publishDirectory `
    -p:PublishTrimmed=false `
    -p:PublishSingleFile=false @extra
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

Get-ChildItem -LiteralPath $publishDirectory -Filter '*.pdb' -File |
    Remove-Item -Force

$toolHash = (Get-FileHash -LiteralPath (Join-Path $publishDirectory 'tools/RePKG.exe') -Algorithm SHA256).Hash
if ($toolHash -ne 'B5E0D603BAD5BE7C6605C31B96DDFB8BC2391658F777872A56F283AB2038ACF1') {
    throw 'Unexpected RePKG binary.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($publishDirectory, $archive)
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entries = $zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') }
    foreach ($file in @('WallpaperDownloader.exe', 'WallpaperDownloader.dll', 'SteamKit2.dll', 'LICENSE',
                         'README.md', 'README.en.md', 'THIRD-PARTY-NOTICES.md', 'tools/RePKG.exe', 'licenses/SteamKit2-LICENSE.txt')) {
        if ($file -notin $entries) { throw "Missing archive entry $file" }
    }
} finally {
    $zip.Dispose()
}
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
Set-Content -LiteralPath "$archive.sha256" -Value "$hash  $name.zip" -Encoding ascii

$previous = Join-Path $artifactsRoot ("previous-" + [guid]::NewGuid().ToString('N'))
$backedUp = @()
$installed = @()
try {
    foreach ($entry in @($name, "$name.zip", "$name.zip.sha256")) {
        $target = Join-Path $artifactsRoot $entry
        if (Test-Path -LiteralPath $target) {
            if ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to replace linked output $target"
            }
            New-Item -ItemType Directory -Path $previous -Force | Out-Null
            Move-Item -LiteralPath $target -Destination (Join-Path $previous $entry)
            $backedUp += $entry
        }
        Move-Item -LiteralPath (Join-Path $stage $entry) -Destination $target
        $installed += $entry
    }
} catch {
    foreach ($entry in $installed) {
        Move-Item -LiteralPath (Join-Path $artifactsRoot $entry) -Destination (Join-Path $stage $entry)
    }
    foreach ($entry in $backedUp) {
        Move-Item -LiteralPath (Join-Path $previous $entry) -Destination (Join-Path $artifactsRoot $entry)
    }
    throw
}
[IO.Directory]::Delete($stage)
if ($backedUp.Count) { Write-Host "Previous release preserved in $previous" }
Write-Host "Published $(Join-Path $artifactsRoot $name)"
Write-Host "SHA256    $hash"
