# Run in an elevated PowerShell after connecting FriendLan.
param([Parameter(Mandatory)][string]$GameExe)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run PowerShell as administrator.' }
$resolvedGame = (Resolve-Path -LiteralPath $GameExe).Path
if (!(Test-Path -LiteralPath $resolvedGame -PathType Leaf) -or [IO.Path]::GetExtension($resolvedGame) -ne '.exe') { throw 'Specify the game .exe file.' }
$adapter = Get-NetAdapter -Name FriendLan -ErrorAction Stop
$ip = Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 | Where-Object { $_.IPAddress -match '^10\.203\.\d+\.\d+$' } | Select-Object -First 1
if (!$ip) { throw 'Start a FriendLan network first.' }
$subnet = ($ip.IPAddress -replace '\.\d+$', '.0') + '/24'
foreach ($protocol in @('TCP', 'UDP')) {
    $name = 'FriendLan-Game-' + [guid]::NewGuid().ToString('N')
    New-NetFirewallRule -Name $name -DisplayName $name -Group 'FriendLan Games' -Direction Inbound -Action Allow -Profile Any -Program $resolvedGame -InterfaceAlias FriendLan -RemoteAddress $subnet -Protocol $protocol | Out-Null
}
Write-Host 'Game rules created for this FriendLan subnet. Cleanup.ps1 removes them.'
