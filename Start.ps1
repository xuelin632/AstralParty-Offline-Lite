$ErrorActionPreference='Stop'
$root=if($env:AP_LITE_HOME){[IO.Path]::GetFullPath($env:AP_LITE_HOME)}else{"$PSScriptRoot.local"}
if((Test-Path -LiteralPath "$PSScriptRoot\Payload") -or !(Test-Path -LiteralPath "$PSScriptRoot\src\OfflineMod\OfflineController.cs")){
    & "$PSScriptRoot\ReleaseCheck.ps1" -RuntimeRoot $root
}
if(!(Test-Path -LiteralPath "$root\profile.id")){throw '请先运行 Setup.cmd，并检查 AP_LITE_HOME。'}
$id=[IO.File]::ReadAllText("$root\profile.id").Trim()
if($id -notmatch '^aplite[0-9a-f]{12}$'){throw '无效的独立用户目录。'}
$profileDir="$env:USERPROFILE\AppData\LocalLow\feimo\AstralParty_CN_profiles\$id"
$game="$root\Client\AstralParty_CN.exe"
$server="$root\Server\AstralParty.OfflineServer.exe"
$hostDll='AstralParty.OfflineServer.dll'
if(Test-Path -LiteralPath "$PSScriptRoot\Payload\Host\$hostDll"){
    if((Get-FileHash -LiteralPath "$PSScriptRoot\Payload\Host\$hostDll").Hash -ne (Get-FileHash -LiteralPath "$root\Server\$hostDll").Hash){
        throw '运行目录中的服务端与本包版本不一致。请解压到新目录，并确保 AP_LITE_HOME 未指向旧目录。'
    }
}
$catalog="$root\LocalCatalog\AstralParty.LocalCatalog.exe"
if(Test-Path -LiteralPath "$root\Server\AstralParty.LocalCatalog.exe"){$catalog="$root\Server\AstralParty.LocalCatalog.exe"}
$ranges=@('0.0.0.1-126.255.255.255','127.0.0.2-255.255.255.254','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')

$children=@()
$locks=New-Object 'System.Collections.Generic.List[System.IO.FileStream]'
$log="$root\ServerData\launch.log"
function Write-Status([string]$msg) {
    $line="[$(Get-Date -Format HH:mm:ss)] $msg"
    Write-Host $line
    $logDir=[IO.Path]::GetDirectoryName($log)
    if ($logDir -and !(Test-Path -LiteralPath $logDir)) { $null=New-Item -ItemType Directory -Path $logDir -Force }
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}
# INetFwPolicy2.CurrentProfileTypes is a bitmask. A VPN and a physical
# adapter may be on different profiles at the same time.
function Get-ActiveFirewallMask($policy){
    try { $mask=[int]$policy.CurrentProfileTypes } catch { return 7 }
    if ($mask -lt 1 -or $mask -gt 7) { return 7 }
    return $mask
}
function Assert-ActiveFirewallProfiles([int]$mask, [object[]]$profiles){
    $names=@{1='Domain';2='Private';4='Public'}
    $labels=@{1='域网络';2='专用网络';4='公用网络'}
    foreach($bit in 1,2,4){
        if(!($mask -band $bit)){continue}
        $match=@($profiles | Where-Object { $_.Name -eq $names[$bit] })
        $label="$($labels[$bit]) ($($names[$bit]))"
        if($match.Count -ne 1){throw "无法确认 $label 的防火墙状态。请检查 Windows 防火墙服务。"}
        if([string]$match[0].Enabled -ne 'True'){throw "$label 的防火墙未开启。请在 Windows 安全中心的「防火墙和网络保护」中开启此网络（连小蓝盾时常激活公用网络）。"}
        if([string]$match[0].AllowLocalFirewallRules -notin 'True','NotConfigured'){
            throw "$label 不允许或无法确认本地防火墙规则。请联系设备管理员确认网络策略。"
        }
    }
}
function Confirm-Firewall([int]$mask){
    Assert-ActiveFirewallProfiles $mask @(Get-NetFirewallProfile -PolicyStore ActiveStore)
    foreach ($file in @($game,$server,$catalog)) {
        $name='AstralParty-Lite-'+$id+'-'+[IO.Path]::GetFileNameWithoutExtension($file)
        $r=Get-NetFirewallRule -PolicyStore ActiveStore -Name $name -ErrorAction SilentlyContinue
        if(!$r){throw "缺少轻量版防火墙规则 $name。请重新运行 Play.cmd 或以管理员身份运行 Firewall.ps1 配置。"}
        $filter=$r | Get-NetFirewallApplicationFilter
        $addr=$r | Get-NetFirewallAddressFilter
        if($r.Action -ne 'Block' -or $r.Enabled -ne 'True' -or $r.Direction -ne 'Outbound' -or $r.Profile -ne 'Any' -or $filter.Program -ne $file -or (Compare-Object $ranges $addr.RemoteAddress)){throw "请检查防火墙规则 $name（目标应为 $file）。"}
    }
}
function Stop-DirManagedServices([string]$baseRoot) {
    $normRoot=[IO.Path]::GetFullPath($baseRoot).TrimEnd('\') + '\'
    foreach ($proc in @(Get-Process -Name AstralParty.OfflineServer,AstralParty.LocalCatalog,AstralParty.LanBridge -ErrorAction SilentlyContinue)) {
        $procPath=$null
        try { $procPath=$proc.MainModule.FileName } catch { $procPath=$null }
        if ($procPath -and $procPath.StartsWith($normRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            try {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                $null=$proc.WaitForExit(3000)
            } catch {}
        }
    }
}
function Confirm-Isolation {
    $info=[IO.File]::ReadAllText("$root\Client\AstralParty_CN_Data\app.info").Trim() -replace '\r',''
    if($info -cne ('feimo'+[char]10+'AstralParty_CN')){throw '游戏版本不匹配。'}
    $appId="$root\Client\steam_appid.txt"
    $bootstrapPath="$root\Client\AstralParty_CN_Data\StreamingAssets\UELgkXDewH6YvC9R.json"
    if(!(Test-Path -LiteralPath $appId -PathType Leaf) -or [IO.File]::ReadAllText($appId).Trim() -ne '2622000' -or
       !(Test-Path -LiteralPath $bootstrapPath -PathType Leaf)){
        throw '轻量版启动配置缺失或版本不匹配。请在新目录解压并运行 Play.cmd 重新准备本地文件。'
    }
    $bootstrap=Get-Content -LiteralPath $bootstrapPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if($bootstrap.webServerIpPort -ne '127.0.0.1:18842' -or $bootstrap.cdnUrl -ne 'http://127.0.0.1:18842' -or
       $bootstrap.logServerIpPort -ne '127.0.0.1:8801' -or $bootstrap.noticeIp -ne '127.0.0.1'){
        throw '资源配置未指向本机，已停止启动。请在新目录重新安装轻量版。'
    }
    $loader=Get-Content -LiteralPath "$root\Client\AstralParty_ModLoader\doorstop_config.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    if(!$loader.enabled -or $loader.profile -cne $id){throw '独立用户目录未启用。'}
    foreach($path in @($profileDir,"$profileDir\BnSdk","$profileDir\Temp","$profileDir\com.unity.addressables")){
        if((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "用户目录不能是链接 $path"}
    }
    if(Get-ChildItem -LiteralPath "$profileDir\BnSdk" -File -Recurse -Filter '*.bin'){throw '检测到账号缓存，已取消启动。'}

    $runningClient=@(Get-Process -Name AstralParty_CN -ErrorAction SilentlyContinue)
    if($runningClient.Count -gt 0){
        $pPath=''
        try { $pPath=$runningClient[0].MainModule.FileName } catch {}
        $hint=if($pPath){" ($pPath)"}else{''}
        throw "检测到游戏正在运行$hint。请先关闭正在运行的离线版或 Steam 官服游戏后再启动。"
    }
    $staleServices=@(Get-Process -Name AstralParty.OfflineServer,AstralParty.LocalCatalog,AstralParty.LanBridge -ErrorAction SilentlyContinue)
    if($staleServices.Count -gt 0){
        $normRoot=[IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
        $stopped=0
        $foreign=@()
        foreach($proc in $staleServices){
            $procPath=$null
            try { $procPath=$proc.MainModule.FileName } catch { $procPath=$null }
            if($procPath -and $procPath.StartsWith($normRoot, [System.StringComparison]::OrdinalIgnoreCase)){
                try {
                    Stop-Process -Id $proc.Id -Force -ErrorAction Stop
                    $null=$proc.WaitForExit(3000)
                    $stopped++
                } catch {
                    $foreign += "$($proc.ProcessName) (PID $($proc.Id))"
                }
            } else {
                $foreign += "$($proc.ProcessName) (PID $($proc.Id))"
            }
        }
        if($stopped -gt 0){ Write-Status "已自动清理上次残留的 $stopped 个本地服务进程。" }
        if($foreign.Count -gt 0){
            throw ("检测到其他目录或高权限残留的本地服务进程：" + ($foreign -join ', ') + "。请先在任务管理器中结束它们后重试。")
        }
    }
}
function Wait-LocalPort($proc,[int]$port){
    for ($i=0;$i -lt 40;$i++){
        if ($proc.HasExited){throw "本地服务提前退出 $port"}
        $listener=Get-NetTCPConnection -State Listen -LocalPort $port -LocalAddress '127.0.0.1' -OwningProcess $proc.Id -ErrorAction SilentlyContinue
        if ($listener){return}
        Start-Sleep -Milliseconds 250
    }
    throw "本地服务未就绪 $port"
}
try {
    $policy=try { New-Object -ComObject HNetCfg.FwPolicy2 } catch { $null }
    $mask=Get-ActiveFirewallMask $policy
    Confirm-Firewall $mask
    Confirm-Isolation
    $env:CESIUM_PROFILE=$id
    Write-Status '检查本地资源并锁定共享文件，请勿在游戏运行中关闭此窗口。'
    foreach($file in [IO.File]::ReadLines("$root\shared-files.txt")){
        $locks.Add([IO.File]::Open($file,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read))
    }
    if($locks.Count -eq 0){throw '共享资源缺失。'}
    $env:HTTP_PROXY=$null; $env:HTTPS_PROXY=$null; $env:ALL_PROXY=$null; $env:NO_PROXY='127.0.0.1,localhost,::1'
    $res=Start-Process -FilePath $catalog -WorkingDirectory ([IO.Path]::GetDirectoryName($catalog)) -WindowStyle Hidden -PassThru
    $children+=$res
    Wait-LocalPort $res 18842
    $lanArg=if($env:AP_LAN_GAME -eq '1'){' --lan'}else{''}
    $srv=Start-Process -FilePath $server -WorkingDirectory $root -ArgumentList ('127.0.0.1 8800 "' + $PSScriptRoot + '\Appearance.txt"'+$lanArg) -WindowStyle Hidden -PassThru
    $children+=$srv
    Wait-LocalPort $srv 8800
    Write-Status '本地服务已就绪。'
    # Profiles can change while preparing the game, e.g. when a VPN connects.
    $mask=Get-ActiveFirewallMask $policy
    Confirm-Firewall $mask
    $client=Start-Process -FilePath $game -WorkingDirectory "$root\Client" -ArgumentList ('-logFile "'+$root+'\Client\Player.log"') -PassThru
    while (!$client.WaitForExit(1000)){
        $current=Get-ActiveFirewallMask $policy
        if($current -eq $mask){continue}
        try { Confirm-Firewall $current }
        catch {
            # Only terminate the client we started when network isolation is lost.
            if(!$client.HasExited){ $client.Kill(); $null=$client.WaitForExit(4000) }
            throw "网络切换后无法确认隔离，已停止本次游戏。$($_.Exception.Message)"
        }
        $mask=$current
    }
    if($client.ExitCode -ne 0){throw "游戏退出代码 $($client.ExitCode)"}
} catch {
    Write-Status ("ERROR " + $_.Exception.Message)
    throw
} finally {
    foreach ($child in $children){if(!$child.HasExited){$child.Kill(); $null=$child.WaitForExit(4000)}}
    Stop-DirManagedServices $root
    foreach($stream in $locks){$stream.Dispose()}
}
