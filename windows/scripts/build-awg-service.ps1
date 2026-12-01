param(
    [Parameter(Mandatory)][ValidateSet('win-x64','win-arm64')][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$DependencyBundleDirectory
)
$ErrorActionPreference = 'Stop'
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$windowsRoot = Split-Path -Parent $PSScriptRoot
$arch = if ($RuntimeIdentifier -eq 'win-arm64') { 'arm64' } else { 'amd64' }
$manifestArch = if ($arch -eq 'arm64') { 'Arm64' } else { 'X64' }
$manifest = Get-Content -Raw (Join-Path $windowsRoot 'dependencies.json') | ConvertFrom-Json
$package = $manifest |
    Where-Object { $_.id -eq 'wintun' -and $_.architecture -eq $manifestArch }
if (!$DependencyBundleDirectory) {
    $DependencyBundleDirectory = Join-Path (Split-Path -Parent $windowsRoot) "dist/.dependencies-$RuntimeIdentifier"
}
$archiveName = [IO.Path]::GetFileName(([uri]$package.url).AbsolutePath)
$archive = Join-Path $DependencyBundleDirectory $archiveName
if (!(Test-Path -LiteralPath $archive)) {
    $archive = Join-Path $output $archiveName
    if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash $archive).Hash -ne $package.sha256) {
        Invoke-WebRequest -UseBasicParsing -Uri $package.url -OutFile $archive
    }
}
if ((Get-FileHash $archive).Hash -ne $package.sha256) { throw 'Wintun SHA-256 mismatch' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($package.archiveEntry), (Join-Path $output 'wintun.dll'), $true)
    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('wintun/LICENSE.txt'), (Join-Path $output 'Wintun-LICENSE.txt'), $true)
} finally { $zip.Dispose() }

Set-Location -LiteralPath (Join-Path $windowsRoot 'awg-service')
$env:GOOS = 'windows'
$env:GOARCH = $arch
$env:CGO_ENABLED = '0'
go build -mod=readonly -trimpath -buildvcs=false -ldflags '-s -w' -o (Join-Path $output 'OpenPath.AwgService.exe') .
if ($LASTEXITCODE) { throw 'AmneziaWG service build failed' }

$modules = go list -mod=readonly -deps -f '{{with .Module}}{{.Dir}}{{end}}' .
if ($LASTEXITCODE) { throw 'Could not collect service licenses' }
$notices = foreach ($dir in ($modules | Where-Object { $_ } | Sort-Object -Unique)) {
    foreach ($license in (Get-ChildItem -LiteralPath $dir -File | Where-Object Name -Match '^(LICENSE|COPYING)(\..*)?$')) {
        $dir.Substring($dir.LastIndexOf([IO.Path]::DirectorySeparatorChar) + 1)
        Get-Content -LiteralPath $license.FullName -Raw
    }
}
$notices + (Get-Content -Raw (Join-Path (go env GOROOT) 'LICENSE')) + (Get-Content -Raw (Join-Path $output 'Wintun-LICENSE.txt')) |
    Set-Content -Encoding UTF8 (Join-Path $output 'OpenPath.AwgService-LICENSE.txt')
