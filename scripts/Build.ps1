param([switch]$FrameworkDependent, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot 'src\FriendLan\FriendLan.csproj'
$destination = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $projectRoot 'app' }
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
dotnet restore $project -r win-x64 --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet publish $project -c Release -r win-x64 --self-contained $selfContained --no-restore -o $destination -p:PublishTrimmed=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $destination -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'VALIDATION.md') -Destination $destination -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'CHANGELOG.md') -Destination $destination -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs') -Destination $destination -Recurse -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD_PARTY_NOTICES.md') -Destination $destination -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses') -Destination $destination -Recurse -Force
$helpers = Join-Path $destination 'scripts'
New-Item -ItemType Directory -Path $helpers -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Allow-Game.ps1'), (Join-Path $PSScriptRoot 'Cleanup.ps1') -Destination $helpers -Force
Write-Host "Ready: $destination\FriendLan.exe"
