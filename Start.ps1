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
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
}
function Confirm-Isolation {
    $profiles=@(Get-NetFirewallProfile -PolicyStore ActiveStore)
    if ($profiles.Count -ne 3 -or ($profiles | Where-Object {$_.Enabled -ne 'True' -or $_.AllowLocalFirewallRules -eq 'False'})) { throw '防火墙未启用或本地规则不可用。' }
    foreach ($file in @($game,$server,$catalog)) {
        $name='AstralParty-Lite-'+$id+'-'+[IO.Path]::GetFileNameWithoutExtension($file)
        $r=Get-NetFirewallRule -PolicyStore ActiveStore -Name $name -ErrorAction SilentlyContinue
        if(!$r){throw '请先按 README 说明配置轻量版的防火墙规则。'}
        $filter=$r | Get-NetFirewallApplicationFilter
        $addr=$r | Get-NetFirewallAddressFilter
        if($r.Action -ne 'Block' -or $r.Enabled -ne 'True' -or $r.Direction -ne 'Outbound' -or $r.Profile -ne 'Any' -or $filter.Program -ne $file -or (Compare-Object $ranges $addr.RemoteAddress)){throw "请检查防火墙规则 $name"}
    }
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
    if(Get-Process -Name AstralParty_CN,AstralParty.OfflineServer,AstralParty.LocalCatalog -ErrorAction SilentlyContinue){throw '请先关闭正在运行的游戏和服务端。'}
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
    $client=Start-Process -FilePath $game -WorkingDirectory "$root\Client" -ArgumentList ('-logFile "'+$root+'\Client\Player.log"') -PassThru
    $client.WaitForExit()
    if($client.ExitCode -ne 0){throw "游戏退出代码 $($client.ExitCode)"}
} catch {
    Write-Status ("ERROR " + $_.Exception.Message)
    exit 1
} finally {
    foreach ($child in $children){if(!$child.HasExited){$child.Kill(); $null=$child.WaitForExit(4000)}}
    foreach($stream in $locks){$stream.Dispose()}
}

