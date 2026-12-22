param([int]$FriendLanProcessId, [string]$Destinations = '')
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
$ProgressPreference = 'SilentlyContinue'

function Section([string]$Title, [scriptblock]$Read) {
    "--- $Title ---"
    try { & $Read | ConvertTo-Json -Depth 5 -Compress }
    catch { "READ ERROR: $($_.Exception.Message)" }
}

Section 'Adapters' {
    Get-NetAdapter -IncludeHidden | Select-Object Name,InterfaceDescription,ifIndex,Status,LinkSpeed
}
Section 'IP addresses' {
    Get-NetIPAddress | Select-Object InterfaceAlias,InterfaceIndex,AddressFamily,IPAddress,PrefixLength,AddressState,SkipAsSource
}
Section 'Interface metrics and MTU' {
    Get-NetIPInterface | Select-Object InterfaceAlias,InterfaceIndex,AddressFamily,ConnectionState,InterfaceMetric,NlMtu,AutomaticMetric
}
Section 'Default and FriendLan routes' {
    Get-NetRoute | Where-Object { $_.DestinationPrefix -in @('0.0.0.0/0','0.0.0.0/1','128.0.0.0/1','::/0') -or $_.DestinationPrefix -like '10.203.*' } |
        Select-Object InterfaceAlias,InterfaceIndex,DestinationPrefix,NextHop,RouteMetric,Protocol,State
}
foreach ($destination in ($Destinations -split ';' | Select-Object -Unique -First 40)) {
    $parsedAddress = $null
    if (![System.Net.IPAddress]::TryParse($destination, [ref]$parsedAddress)) { continue }
    Section "Best route to $destination" {
        Find-NetRoute -RemoteIPAddress $destination | Select-Object InterfaceAlias,InterfaceIndex,IPAddress,DestinationPrefix,NextHop,RouteMetric
    }
}
Section 'Firewall profiles' {
    Get-NetFirewallProfile | Select-Object Name,Enabled,DefaultInboundAction,DefaultOutboundAction,AllowLocalFirewallRules
}
Section 'FriendLan firewall rules' {
    Get-NetFirewallRule -PolicyStore ActiveStore | Where-Object { $_.DisplayName -like 'FriendLan-*' } | ForEach-Object {
        $rule = $_
        $ports = $rule | Get-NetFirewallPortFilter
        $addresses = $rule | Get-NetFirewallAddressFilter
        $application = $rule | Get-NetFirewallApplicationFilter
        [pscustomobject]@{ Name=$rule.DisplayName; Enabled=[string]$rule.Enabled; Direction=[string]$rule.Direction; Action=[string]$rule.Action; Profile=[string]$rule.Profile; Program=$application.Program; Protocol=$ports.Protocol; LocalPort=$ports.LocalPort; RemotePort=$ports.RemotePort; LocalAddress=$addresses.LocalAddress; RemoteAddress=$addresses.RemoteAddress }
    }
}
Section 'FriendLan UDP sockets' {
    Get-NetUDPEndpoint -OwningProcess $FriendLanProcessId -ErrorAction SilentlyContinue | Select-Object LocalAddress,LocalPort,OwningProcess
}
Section 'Network profiles' {
    Get-NetConnectionProfile | Select-Object InterfaceAlias,InterfaceIndex,NetworkCategory,IPv4Connectivity,IPv6Connectivity
}
