# Removes only rules bearing FriendLan's exact generated naming scheme.
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run PowerShell as administrator.' }
$running = Get-Process -Name FriendLan -ErrorAction SilentlyContinue
if ($running) { throw 'Close FriendLan before cleaning up firewall rules.' }
$rules = Get-NetFirewallRule | Where-Object { $_.Name -match '^FriendLan-(Transport|Ping|Game)-[0-9a-f]{32}$' -or $_.DisplayName -match '^FriendLan-(Transport|Ping)-[0-9a-f]{32}$' }
foreach ($rule in $rules) { $rule | Remove-NetFirewallRule }
Write-Host ('Removed FriendLan rules: ' + @($rules).Count)
