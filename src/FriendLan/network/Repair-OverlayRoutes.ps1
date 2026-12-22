param([Parameter(Mandatory)][string]$LocalIp)
$ErrorActionPreference = 'Stop'
try {
    # This helper only removes the two captured, on-link NetMgmt routes for the CURRENT adapter.
    # It never changes a default route, DNS, adapter metric, persistent route or VPN connection.
    $parsed = [Net.IPAddress]::None
    if ($LocalIp -notmatch '^10\.203\.\d{1,3}\.[1-9]\d{0,2}$' -or ![Net.IPAddress]::TryParse($LocalIp,[ref]$parsed) -or $parsed.GetAddressBytes()[3] -gt 254) { throw 'Invalid FriendLan IPv4 address' }
    $friend = Get-NetAdapter -Name FriendLan
    $assigned = @(Get-NetIPAddress -InterfaceIndex $friend.ifIndex -AddressFamily IPv4 | Where-Object { $_.IPAddress -eq $LocalIp -and $_.PrefixLength -eq 24 })
    if ($assigned.Count -ne 1) { throw 'Address is not assigned to FriendLan /24' }
    $vpn = Get-NetAdapter -Name AmneziaVPN -ErrorAction SilentlyContinue
    if (!$vpn -or $vpn.Status -ne 'Up') { Write-Output 0; exit 0 }
    if ($friend.ifIndex -eq $vpn.ifIndex) { throw 'Conflicting interface identity' }
    $prefix = ($LocalIp -replace '\.\d+$', '.0') + '/24'
    $removed = 0; $stable = 0; $deadline = (Get-Date).AddSeconds(10)
    do {
        $routes = @(Get-NetRoute -InterfaceIndex $vpn.ifIndex -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {
            $_.DestinationPrefix -in @($prefix,($LocalIp+'/32')) -and $_.NextHop -eq '0.0.0.0' -and [int]$_.Protocol -eq 3
        })
        if ($routes.Count -gt 2) { throw 'Unexpected duplicate route count' }
        foreach ($route in $routes) { $route | Remove-NetRoute -Confirm:$false; $removed++ }
        $selected = @(Find-NetRoute -RemoteIPAddress $LocalIp | Where-Object { $_.DestinationPrefix -eq ($LocalIp+'/32') })
        if ($selected.Count -eq 1 -and $selected[0].InterfaceIndex -eq $friend.ifIndex) { $stable++ } else { $stable=0 }
        if ($stable -ge 3) { break }
        Start-Sleep -Milliseconds 400
    } while ((Get-Date) -lt $deadline -and $removed -lt 64)
    if ($stable -lt 3) {
        $details = $selected | Select-Object InterfaceIndex,InterfaceAlias,DestinationPrefix | ConvertTo-Json -Compress
        throw ('FriendLan route not stable. Expected index='+$friend.ifIndex+'; selected='+$details+'; removed='+$removed+'; local='+$LocalIp)
    }
    Write-Output $removed
} catch { Write-Error $_.Exception.Message; exit 1 }
