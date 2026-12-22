param([Parameter(Mandatory=$true)][string]$PlanFile, [switch]$NoRestart)
$ErrorActionPreference = 'Stop'
$plan = Get-Content -LiteralPath $PlanFile -Raw -Encoding UTF8 | ConvertFrom-Json
$workRoot = [IO.Path]::GetFullPath($plan.WorkDirectory).TrimEnd('\')
$installRoot = [IO.Path]::GetFullPath($plan.InstallDirectory).TrimEnd('\')
$stageRoot = [IO.Path]::GetFullPath($plan.StageDirectory).TrimEnd('\')
if ($installRoot.Length -lt 5 -or $installRoot -eq [IO.Path]::GetPathRoot($installRoot).TrimEnd('\') -or !$stageRoot.StartsWith($workRoot + '\', [StringComparison]::OrdinalIgnoreCase) -or $installRoot.StartsWith($workRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid update directories' }
$logPath = Join-Path $workRoot 'installer.log'
function Write-Log([string]$Message) { Add-Content -LiteralPath $logPath -Value "[$([DateTimeOffset]::UtcNow.ToString('O'))] $Message" -Encoding UTF8 }
function Safe-Path([string]$Root, [string]$Relative) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or $Relative.Contains('\') -or $Relative.Contains(':') -or $Relative.StartsWith('/') -or $Relative.Length -gt 220) { throw 'Invalid managed path' }
    foreach ($part in $Relative.Split('/')) { if ($part -in @('','.','..') -or $part.EndsWith('.') -or $part.EndsWith(' ') -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) { throw 'Invalid path component' } }
    if ($Relative -ieq 'client-settings.json' -or $Relative -ieq 'update-status.json' -or $Relative -ilike 'logs/*') { throw 'Update cannot replace personal files' }
    $targetPath = [IO.Path]::GetFullPath([IO.Path]::Combine($Root, $Relative.Replace('/','\')))
    if (!$targetPath.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Path outside update root' }
    $ancestor = $targetPath
    while ($ancestor -and $ancestor.Length -ge $Root.Length) {
        if (Test-Path -LiteralPath $ancestor) { if ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse points are not supported for installation' } }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
    return $targetPath
}
function Put-File([string]$Source, [string]$Target) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Target)) | Out-Null
    [IO.File]::Copy($Source, $Target, $true)
}
function Normalize-Version([string]$Text) {
    $value = [version]$Text
    return [version]::new($value.Major, $value.Minor, [Math]::Max(0,$value.Build), [Math]::Max(0,$value.Revision))
}
function File-Hash([string]$File) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($File)
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','') }
    finally { $stream.Dispose(); $algorithm.Dispose() }
}
function Status([bool]$Success, [string]$Message) {
    @{ Success=$Success; Version=$plan.Version; Message=$Message; Log=$logPath; Time=[DateTimeOffset]::UtcNow.ToString('O') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installRoot 'update-status.json') -Encoding UTF8
}
$applying = $false
$modified = [Collections.Generic.List[string]]::new()
$backupRoot = Join-Path $workRoot 'backup'
try {
    Write-Log "Installing $($plan.Version) into $installRoot"
    $manifestPath = Safe-Path $stageRoot 'update-manifest.json'
    if ((File-Hash $manifestPath) -ine $plan.ManifestSha256) { throw 'Manifest hash mismatch' }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ((Normalize-Version $manifest.Version) -ne (Normalize-Version $plan.Version)) { throw 'Manifest version mismatch' }
    $newPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $manifest.Files) {
        $source = Safe-Path $stageRoot $file.Path
        $null = Safe-Path $installRoot $file.Path
        if (!$newPaths.Add($file.Path) -or (Get-Item -LiteralPath $source).Length -ne $file.Length -or (File-Hash $source) -ine $file.Sha256) { throw "Invalid staged file: $($file.Path)" }
    }
    foreach ($required in @('FriendLan.exe','FriendLan.dll','wintun.dll','update/Install-Update.ps1')) { if (!$newPaths.Contains($required)) { throw "Missing required file: $required" } }
    $assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName((Safe-Path $stageRoot 'FriendLan.dll')).Version
    if ($assemblyVersion -ne (Normalize-Version $plan.Version)) { throw 'Application version mismatch' }
    try { $oldProcess = [Diagnostics.Process]::GetProcessById([int]$plan.ProcessId) } catch [ArgumentException] { $oldProcess = $null }
    if ($oldProcess) {
        if (![string]::Equals($oldProcess.MainModule.FileName, (Safe-Path $installRoot 'FriendLan.exe'), [StringComparison]::OrdinalIgnoreCase)) { throw 'Process does not belong to the installation' }
        if (!$oldProcess.WaitForExit(90000)) { throw 'FriendLan did not exit; no files replaced' }
        $oldProcess.Dispose()
    }
    $allPaths = [Collections.Generic.HashSet[string]]::new($newPaths, [StringComparer]::OrdinalIgnoreCase)
    $oldManifestPath = Safe-Path $installRoot 'update-manifest.json'
    if (Test-Path -LiteralPath $oldManifestPath) {
        $oldManifest = Get-Content -LiteralPath $oldManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($file in $oldManifest.Files) { $null = Safe-Path $installRoot $file.Path; $null = $allPaths.Add($file.Path) }
    }
    $null = $allPaths.Add('update-manifest.json')
    foreach ($relative in $allPaths) {
        $target = Safe-Path $installRoot $relative
        if (Test-Path -LiteralPath $target -PathType Leaf) { Put-File $target (Safe-Path $backupRoot $relative) }
    }
    $applying = $true
    foreach ($file in $manifest.Files) {
        $target = Safe-Path $installRoot $file.Path
        $modified.Add($file.Path)
        Put-File (Safe-Path $stageRoot $file.Path) $target
        if ((File-Hash $target) -ine $file.Sha256) { throw "Installed file hash mismatch: $($file.Path)" }
    }
    foreach ($relative in $allPaths) {
        if ($relative -ne 'update-manifest.json' -and !$newPaths.Contains($relative)) {
            $target = Safe-Path $installRoot $relative
            if (Test-Path -LiteralPath $target -PathType Leaf) { $modified.Add($relative); Remove-Item -LiteralPath $target -Force }
        }
    }
    $modified.Add('update-manifest.json'); Put-File $manifestPath $oldManifestPath
    Status $true "FriendLan $($plan.Version) installed successfully."
    Write-Log 'Update succeeded; personal settings and logs preserved.'
} catch {
    $errorText = $_.Exception.Message
    Write-Log "Update failed: $errorText"
    $rollbackOk = $true
    if ($applying) {
        foreach ($relative in $modified) {
            try {
                $target = Safe-Path $installRoot $relative
                $backup = Safe-Path $backupRoot $relative
                if (Test-Path -LiteralPath $backup -PathType Leaf) { Put-File $backup $target }
                elseif (Test-Path -LiteralPath $target -PathType Leaf) { Remove-Item -LiteralPath $target -Force }
            } catch { $rollbackOk=$false; Write-Log "Rollback error: $($_.Exception.Message)" }
        }
    }
    try { Status $false "Update not installed: $errorText. Previous files restored: $rollbackOk" } catch { Write-Log $_.Exception.Message }
    if (!$rollbackOk) { exit 1 }
}
if (!$NoRestart) {
    try { Start-Process -FilePath (Safe-Path $installRoot 'FriendLan.exe') -WorkingDirectory $installRoot }
    catch { Write-Log "Restart failed: $($_.Exception.Message)"; exit 1 }
}
