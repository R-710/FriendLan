param([string]$AppDirectory, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$AppDirectory) { $AppDirectory = Join-Path $projectRoot 'app' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $projectRoot 'artifacts' }
$appRoot = [IO.Path]::GetFullPath($AppDirectory).TrimEnd('\')
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
if ($outputRoot.StartsWith($appRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Artifacts must be outside app' }
[IO.Directory]::CreateDirectory($outputRoot) | Out-Null
if ((Test-Path -LiteralPath (Join-Path $appRoot 'client-settings.json')) -or (Test-Path -LiteralPath (Join-Path $appRoot 'logs'))) { throw 'Personal files must not be packaged' }
$version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $appRoot 'FriendLan.dll')).Version
$manifestPath = Join-Path $appRoot 'update-manifest.json'
$files = @(Get-ChildItem -LiteralPath $appRoot -Recurse -File | Where-Object { $_.FullName -ne $manifestPath } | Sort-Object FullName | ForEach-Object {
    $relative = $_.FullName.Substring($appRoot.Length + 1).Replace('\','/')
    if ($_.Extension -ieq '.log' -or $_.Name.EndsWith('.log.previous', [StringComparison]::OrdinalIgnoreCase) -or $relative -eq 'update-status.json' -or $relative -like 'client-settings.json*') { throw 'Personal file in package' }
    @{ Path=$relative; Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(); Length=$_.Length }
})
@{ Version=$version.ToString(); Files=$files } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath = Join-Path $outputRoot 'FriendLan-Windows-x64.zip'
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $appRoot -Recurse -File) {
        $relative = $file.FullName.Substring($appRoot.Length + 1).Replace('\','/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, ('app/' + $relative), [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $zip.Dispose() }
"$((Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant())  FriendLan-Windows-x64.zip" | Set-Content -LiteralPath (Join-Path $outputRoot 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Packaged FriendLan $version : $zipPath"
