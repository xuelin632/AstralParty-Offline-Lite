#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Remove,[string]$RuntimeRoot=$env:AP_LITE_HOME)
$ErrorActionPreference='Stop'
$root=if($RuntimeRoot){[IO.Path]::GetFullPath($RuntimeRoot)}else{"$PSScriptRoot.local"}
if(!(Test-Path -LiteralPath "$root\profile.id")){throw '请先运行 Setup.cmd，并检查 AP_LITE_HOME。'}
$id=[IO.File]::ReadAllText("$root\profile.id").Trim()
if($id -notmatch '^aplite[0-9a-f]{12}$'){throw '无效的独立用户目录。'}
$profileDir="$env:USERPROFILE\AppData\LocalLow\feimo\AstralParty_CN_profiles\$id"
$game="$root\Client\AstralParty_CN.exe"
$server="$root\Server\AstralParty.OfflineServer.exe"
$catalog="$root\LocalCatalog\AstralParty.LocalCatalog.exe"
if(Test-Path -LiteralPath "$root\Server\AstralParty.LocalCatalog.exe"){$catalog="$root\Server\AstralParty.LocalCatalog.exe"}
$ranges=@('0.0.0.1-126.255.255.255','127.0.0.2-255.255.255.254','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')

foreach($file in @($game,$server,$catalog)){
    $name='AstralParty-Lite-'+$id+'-'+[IO.Path]::GetFileNameWithoutExtension($file)
    $rule=Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
    if($rule -and ($rule | Get-NetFirewallApplicationFilter).Program -ne $file){throw "规则目标不匹配 $name"}
    if($Remove){
        if($rule){Remove-NetFirewallRule -Name $name}
    }elseif(!$rule){
        if(!(Test-Path -LiteralPath $file -PathType Leaf)){throw "未找到 $file"}
        $null=New-NetFirewallRule -Name $name -DisplayName $name -Profile Any -Program $file -Action Block -Direction Outbound -RemoteAddress $ranges -Enabled True
        Write-Host "已限制 $file"
    }
}

