[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LocalIPv6,
    [Parameter(Mandatory)][string]$AllowedIPv6,
    [ValidateRange(1,65535)][int]$Port = 48620,
    [ValidateRange(1,300)][int]$TimeoutSeconds = 90
)
$ErrorActionPreference = 'Stop'
$local = [Net.IPAddress]::Parse($LocalIPv6)
$allowed = [Net.IPAddress]::Parse($AllowedIPv6)
foreach ($ip in @($local, $allowed)) {
    if ($ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetworkV6 -or $ip.IsIPv4MappedToIPv6 -or
        $ip.Equals([Net.IPAddress]::IPv6Any) -or $ip.IsIPv6Multicast -or $ip.IsIPv6LinkLocal) {
        throw 'Use two concrete global IPv6 addresses, or ::1 for a local test.'
    }
}
$listener = [Net.Sockets.TcpListener]::new($local, $Port)
$listener.Server.DualMode = $false
try {
    $listener.Start(4)
    Write-Host "Listening on [$LocalIPv6]:$Port. TCP probe only; Windows Firewall is unchanged."
    $end = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $end) {
        if (!$listener.Pending()) { Start-Sleep -Milliseconds 100; continue }
        $client = $listener.AcceptTcpClient()
        try {
            if ($client.Client.RemoteEndPoint.Address.Equals($allowed)) {
                Write-Host 'Expected IPv6 source connected. TCP path confirmed.'
                return
            }
        } finally { $client.Dispose() }
    }
    throw 'Timed out waiting for the allowed IPv6 source.'
} finally { $listener.Stop() }
