$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
dotnet run --project (Join-Path $projectRoot 'tests\FriendLan.Tests') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
