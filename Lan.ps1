$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

function Get-UsableLanAdapters {
    $list = @()
    try {
        $list = @(Get-NetIPConfiguration -All -ErrorAction Stop | Where-Object { $_.NetAdapter.Status -eq 'Up' } | ForEach-Object {
            $nic = $_
            foreach ($ip in $nic.IPv4Address) {
                if ($ip.IPAddress -notmatch '^(127\.|169\.254\.|0\.)' -and $ip.PrefixLength -ge 8) {
                    [pscustomobject]@{
                        Name     = $nic.InterfaceAlias
                        IP       = $ip.IPAddress
                        Prefix   = $ip.PrefixLength
                        Priority = ([int]($nic.NetAdapter.InterfaceDescription -notmatch 'Radmin'))
                    }
                }
            }
        })
    } catch {
        # 部分精简版系统或 WMI 异常时，回退使用 .NET 原生网络接口查询
        $list = @(foreach ($nic in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            if ($nic.OperationalStatus -ne [System.Net.NetworkInformation.OperationalStatus]::Up) { continue }
            $props = $nic.GetIPProperties()
            foreach ($ua in $props.UnicastAddresses) {
                if ($ua.Address.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork) { continue }
                $ipStr = $ua.Address.ToString()
                $prefix = [int]$ua.PrefixLength
                if ($ipStr -notmatch '^(127\.|169\.254\.|0\.)' -and $prefix -ge 8) {
                    [pscustomobject]@{
                        Name     = $nic.Name
                        IP       = $ipStr
                        Prefix   = $prefix
                        Priority = ([int](($nic.Description -notmatch 'Radmin') -and ($nic.Name -notmatch 'Radmin')))
                    }
                }
            }
        })
    }
    return @($list | Sort-Object Priority, Name)
}

try {
    $adapters = @(Get-UsableLanAdapters)
    if (!$adapters.Count) { throw '找不到可用的 IPv4 网卡，请先连接小蓝盾(Radmin VPN)或局域网。' }
    Write-Host '星引擎 Party  |  好友联机' -ForegroundColor Cyan
    Write-Host '请所有人使用同一版本，加入同一小蓝盾网络，或接入同一可信局域网。'
    for ($i = 0; $i -lt $adapters.Count; $i++) {
        Write-Host ("  [{0}] {1}  {2}/{3}" -f ($i + 1), $adapters[$i].Name, $adapters[$i].IP, $adapters[$i].Prefix)
    }
    $selection = Read-Host '选择联机网卡，直接回车使用第 1 项'
    if (!$selection) { $selection = 1 }
    if ("$selection" -notmatch '^[1-9][0-9]*$' -or [int]$selection -gt $adapters.Count) { throw '无效的网卡编号。' }
    $selected = $adapters[([int]$selection - 1)]
    $env:AP_LAN_ADDRESS = $selected.IP
    Write-Host ('本机联机地址  ' + $selected.IP) -ForegroundColor Cyan
    $peer = Read-Host '通常直接回车自动搜房。若此前搜不到，请输入房主在此处显示的 IPv4 地址'
    if ($peer) {
        $addr = [ipaddress]::Parse($peer.Trim())
        if ($addr.AddressFamily -ne 'InterNetwork' -or $addr.ToString() -eq $selected.IP) { throw '请填写另一台电脑的 IPv4 地址。' }
        $mine = ([ipaddress]$selected.IP).GetAddressBytes()
        $their = $addr.GetAddressBytes()
        for ($bit = 0; $bit -lt $selected.Prefix; $bit++) {
            $k = $bit -shr 3
            if (($mine[$k] -bxor $their[$k]) -band (128 -shr ($bit % 8))) { throw '房主地址与所选网卡不在同一网段。' }
        }
        $peer = $addr.ToString()
    }
    $env:AP_LAN_PEERS = $peer
    $env:AP_LAN_GAME = '1'
    Write-Host '仅向可信好友开放房间。联机桥使用所选网卡的 UDP/TCP 38842。'
    Write-Host '进入房间大厅后可创建房间、刷新列表或输入六位房间号。'

    $global:LASTEXITCODE = 0
    if (Test-Path -LiteralPath "$PSScriptRoot\StartOffline.ps1") {
        & "$PSScriptRoot\StartOffline.ps1"
    } elseif (Test-Path -LiteralPath "$PSScriptRoot\Payload\Host\Prepare.exe") {
        & "$PSScriptRoot\Play.ps1"
    } else {
        & "$PSScriptRoot\Start.ps1"
    }
    $childCode = $LASTEXITCODE
    if ($null -ne $childCode -and $childCode -ne 0) {
        exit $childCode
    }
} catch {
    $msg = $_.Exception.Message
    Write-Host ""
    Write-Host ("[联机启动失败] " + $msg) -ForegroundColor Red
    [Console]::Error.WriteLine("[Lan] " + $msg)
    exit 1
}
