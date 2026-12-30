[CmdletBinding()]
param([switch]$Check,[switch]$NoHelpers,[string]$GameRoot=$env:AP_LITE_GAME,[string]$ExtraCache=$env:AP_LITE_CACHE,[string]$LoaderZip=$env:AP_LITE_LOADER_ZIP,[string]$LoaderUrl=$env:AP_LITE_LOADER_URL)
$ErrorActionPreference='Stop'
$stage='检查发行包'
function Test-LiteFirewallRulesReady([string]$runtimeRoot,[string]$profileId){
    $game="$runtimeRoot\Client\AstralParty_CN.exe"
    $server="$runtimeRoot\Server\AstralParty.OfflineServer.exe"
    $catalog="$runtimeRoot\LocalCatalog\AstralParty.LocalCatalog.exe"
    if(Test-Path -LiteralPath "$runtimeRoot\Server\AstralParty.LocalCatalog.exe"){$catalog="$runtimeRoot\Server\AstralParty.LocalCatalog.exe"}
    $ranges=@('0.0.0.1-126.255.255.255','127.0.0.2-255.255.255.254','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
    foreach($file in @($game,$server,$catalog)){
        $name='AstralParty-Lite-'+$profileId+'-'+[IO.Path]::GetFileNameWithoutExtension($file)
        $r=Get-NetFirewallRule -PolicyStore ActiveStore -Name $name -ErrorAction SilentlyContinue
        if(!$r){return $false}
        $filter=$r | Get-NetFirewallApplicationFilter
        $addr=$r | Get-NetFirewallAddressFilter
        if($r.Action -ne 'Block' -or $r.Enabled -ne 'True' -or $r.Direction -ne 'Outbound' -or $r.Profile -ne 'Any' -or $filter.Program -ne $file -or (Compare-Object $ranges $addr.RemoteAddress)){return $false}
    }
    return $true
}
try {
    Write-Host '正在检查发行包，请稍候。'
    if(!(Test-Path -LiteralPath "$PSScriptRoot\Payload\Host\Prepare.exe")){
        throw '这里是源码目录。请从 GitHub Releases 下载名称以 win-x64.zip 结尾的免编译包，解压后启动。'
    }
    & "$PSScriptRoot\ReleaseCheck.ps1"
    $root=if($env:AP_LITE_HOME){[IO.Path]::GetFullPath($env:AP_LITE_HOME)}else{"$PSScriptRoot.local"}
    if($Check -or !(Test-Path -LiteralPath "$root\profile.id")){
        $stage='准备本地游戏文件'
        & "$PSScriptRoot\Setup.ps1" -GameRoot $GameRoot -ExtraCache $ExtraCache -LoaderZip $LoaderZip -LoaderUrl $LoaderUrl -NoHelpers:$NoHelpers -Check:$Check
        if($Check){return}
    }
    $stage='检查本地用户配置'
    $id=[IO.File]::ReadAllText("$root\profile.id").Trim()
    if($id -notmatch '^aplite[0-9a-f]{12}$'){throw '配置文件损坏。'}
    $needFirewall=!(Test-Path -LiteralPath "$root\firewall.ready") -or !(Test-LiteFirewallRulesReady $root $id)
    if($needFirewall){
        $stage='设置防火墙规则'
        Write-Host '将申请管理员权限，仅为轻量版三个程序添加本机防火墙出站限制。'
        $argsForFirewall='-NoProfile -ExecutionPolicy RemoteSigned -File "'+$PSScriptRoot+'\Firewall.ps1" -RuntimeRoot "'+$root+'"'
        $task=Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList $argsForFirewall -Verb RunAs -WindowStyle Hidden -Wait -PassThru
        if($task.ExitCode -ne 0){throw '防火墙规则未配置成功，已停止启动。可在管理员 PowerShell 中运行 Firewall.ps1 查看原因。'}
        [IO.File]::WriteAllText("$root\firewall.ready",$id)
    }
    $stage='启动本地服务和客户端'
    $global:LASTEXITCODE=0
    & "$PSScriptRoot\Start.ps1"
    if($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE){exit 1}
} catch {
    $msg="[$stage] $($_.Exception.Message)"
    Write-Host ""
    Write-Host $msg -ForegroundColor Red
    [Console]::Error.WriteLine($msg)
    exit 1
}
