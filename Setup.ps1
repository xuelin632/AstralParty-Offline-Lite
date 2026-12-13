[CmdletBinding()]
param(
    [string]$GameRoot=$env:AP_LITE_GAME,
    [string]$LoaderRoot=$env:AP_LITE_LOADER,
    [string]$ExtraCache=$env:AP_LITE_CACHE,
    [string]$RuntimeRoot=$env:AP_LITE_HOME,
    [switch]$Check
)
$ErrorActionPreference='Stop'
function Resolve-Game([string]$Given) {
    $locations=@()
    if($Given) { $locations+=@($Given,(Join-Path $Given '8vJXn6CN')) }
    else {
        $base=(Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        $libraries=@($base)
        if($base -and (Test-Path -LiteralPath "$base\steamapps\libraryfolders.vdf")){
            foreach($line in Get-Content -LiteralPath "$base\steamapps\libraryfolders.vdf" -Encoding UTF8){
                if($line -match '"path"\s+"([^"]+)"'){$libraries+=$Matches[1].Replace('\\','\')}
            }
        }
        foreach($d in Get-PSDrive -PSProvider FileSystem){$libraries+=@("$($d.Root)SteamLibrary","$($d.Root)Steam")}
        foreach($lib in $libraries){if($lib){$locations+="$lib\steamapps\common\Astral Party\8vJXn6CN"}}
    }
    foreach($candidate in $locations){
        if(Test-Path -LiteralPath "$candidate\AstralParty_CN.exe" -PathType Leaf){return (Get-Item -LiteralPath $candidate).FullName}
    }
    throw '未找到 Steam 国服。请先运行国服并完成资源更新。若已安装，可在本目录的 cmd 中运行 Play.cmd -GameRoot "包含 AstralParty_CN.exe 的文件夹路径"。'
}
function Require-File([string]$Path){
    if(!(Test-Path -LiteralPath $Path -PathType Leaf)){throw "本机缺少 $Path"}
}
function Build-Local([string]$Project,[string]$Dest,[string[]]$Props=@()){
    & dotnet build "$build\src\$Project" -c Release -o "$build\$Dest" --nologo -v:q @Props
    if($LASTEXITCODE -ne 0){throw "构建失败 $Project"}
}
$game=Resolve-Game $GameRoot
Write-Host "已找到国服 $game"
$low="$env:USERPROFILE\AppData\LocalLow\feimo"
$online="$low\AstralParty_CN"
$version='catalog_3.3.0'
$aa='AstralParty_CN_Data\StreamingAssets\aa'
$prebuilt=Test-Path -LiteralPath "$PSScriptRoot\Payload\Host\Prepare.exe" -PathType Leaf
if($prebuilt){
    $LoaderRoot="$PSScriptRoot\Payload\Loader"
    $sdkVersion='4.2.0'
    foreach($f in 'Host\AstralParty.OfflineServer.exe','Host\AstralParty.LocalCatalog.exe','Host\BugRegressionTests.exe','Mod\OfflineMod.dll','Mod\OfflineMod.json','Loader\CesiumLoader.dll'){
        Require-File "$PSScriptRoot\Payload\$f"
    }
}else{
    if(!$LoaderRoot){$LoaderRoot=$game}
    $configText=Get-Content -LiteralPath "$LoaderRoot\AstralParty_ModLoader\doorstop_config.json" -Encoding UTF8 -Raw
    if($configText -notmatch '"sdkVersion"\s*:\s*"([\d.]+)"'){throw '无法识别本机 CesiumLoader。'}
    $sdkVersion=$Matches[1]
}
$loader="$LoaderRoot\AstralParty_ModLoader"
foreach($file in 'version.dll','AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll','AstralParty_ModLoader\bootstrap\CesiumLoader.Bootstrap.dll'){
    Require-File "$LoaderRoot\$file"
}
foreach($file in 'AstralParty_CN.exe','UnityPlayer.dll','baselib.dll','GameAssembly.dll',"$aa\settings.json","$aa\catalog.bundle","AstralParty_CN_Data\app.info"){
    Require-File "$game\$file"
}
foreach($ext in 'json','hash'){
    if(!(Test-Path -LiteralPath "$online\com.unity.addressables\$version.$ext" -PathType Leaf)){
        throw "当前 Windows 用户缺少 $version.$ext。请先打开 Steam 国服完成资源更新，再退出重试。该版本需要 3.3.0 资源。"
    }
}
if($ExtraCache){$ExtraCache=(Get-Item -LiteralPath $ExtraCache).FullName}else{$ExtraCache='-'}
if(!$prebuilt -and (!(Get-Command dotnet -ErrorAction SilentlyContinue) -or !(& dotnet --list-sdks | Where-Object {$_ -match '^10\.'}))){throw '需要 .NET 10 SDK x64。'}
if(!$RuntimeRoot){$RuntimeRoot="$PSScriptRoot.local"}
$build=[IO.Path]::GetFullPath($RuntimeRoot)
$id='aplite'+[guid]::NewGuid().ToString('N').Substring(0,12)
$userDir="$low\AstralParty_CN_profiles\$id"
if($Check){
    $build="$build.check-$id"
    $userDir="$build\ProfileTest"
    $mode='check'
    Write-Host '当前为预检模式，只检查游戏文件，不会启动游戏。'
}else{
    $mode='install'
    if([IO.Path]::GetPathRoot($game) -ne [IO.Path]::GetPathRoot($build)){
        throw '请将本项目放在国服所在 NTFS 盘，或设置 AP_LITE_HOME 指向该盘的独立新目录。'
    }
    if(Get-Process -Name AstralParty_CN,AstralParty.OfflineServer,AstralParty.LocalCatalog -ErrorAction SilentlyContinue){throw '请先关闭游戏和本地服务端。'}
    if(Test-Path -LiteralPath $userDir){throw '本地用户目录已经存在。'}
}
foreach($base in @($game,$online,$loader,$PSScriptRoot)){
    if($build.StartsWith($base.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw '运行目录必须位于游戏、用户缓存和源码目录之外。'}
}
if(Test-Path -LiteralPath $build){throw "运行目录已存在且未完成安装。请保留并改名后重试，或解压到新目录。 $build"}
Write-Host "本地运行目录 $build"
if($prebuilt){
    $prep="$PSScriptRoot\Payload\Host\Prepare.exe"
    # Only create a runtime after confirming that no required bundle is missing.
    & $prep $game $online $build $userDir $ExtraCache $mode
    if($LASTEXITCODE -ne 0){throw '资源准备失败。请检查国服热更新缓存，缺包时可设置 AP_LITE_CACHE 指向同版本备份的 AssetBundles 目录。'}
    $null=[IO.Directory]::CreateDirectory("$build\Server")
    Copy-Item -LiteralPath "$build\LocalCatalog\Snapshot" -Destination "$build\Server" -Recurse
    Get-ChildItem -LiteralPath "$PSScriptRoot\Payload\Host" -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination "$build\Server"
    }
    Get-ChildItem -LiteralPath "$build\src\Protocol" -File -Filter '*.dll' | Where-Object {
        $_.Name -notin 'mscorlib.dll','System.dll','System.Core.dll','Google.Protobuf.Runtime.dll'
    } | ForEach-Object {Copy-Item -LiteralPath $_.FullName -Destination "$build\Server"}
    $modSource="$PSScriptRoot\Payload\Mod"
}else{
    $null=New-Item -ItemType Directory -Path "$build\src"
    Get-ChildItem -LiteralPath "$PSScriptRoot\src" -File -Recurse | Where-Object {
        $_.FullName -notmatch '\\(bin|obj)\\' -and ($_.Extension -in '.cs','.csproj' -or $_.Name -eq 'OfflineMod.json')
    } | ForEach-Object {
        $to=Join-Path $build $_.FullName.Substring($PSScriptRoot.Length+1)
        $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
        Copy-Item -LiteralPath $_.FullName -Destination $to
    }
    Build-Local 'Prepare' 'Tools'
    & dotnet "$build\Tools\Prepare.dll" $game $online $build $userDir $ExtraCache $mode
    if($LASTEXITCODE -ne 0){throw '资源预检失败。检查国服热更新或使用 -ExtraCache 指定本机备份。'}
    Copy-Item -LiteralPath "$loader\sdk\CesiumLoader.SDK.dll" -Destination "$build\src\Protocol"
    Build-Local 'OfflineServer' 'Server'
    Build-Local 'LanBridge' 'Server'
    Build-Local 'LocalCatalog' 'LocalCatalog'
    Build-Local 'OfflineMod' 'ModBuild'
    $modSource="$build\ModBuild"
    Copy-Item -LiteralPath "$build\src\OfflineMod\OfflineMod.json" -Destination $modSource
}
# The client looks up Steam's app ID in its working directory and reads the
# initial catalog endpoint from StreamingAssets before OfflineMod can run.
# Generate both only under the new local build, including during -Check.
$client="$build\Client"
$data="$client\AstralParty_CN_Data"
$null=[IO.Directory]::CreateDirectory("$data\StreamingAssets")
$steamIdPath="$client\steam_appid.txt"
$bootstrapPath="$data\StreamingAssets\UELgkXDewH6YvC9R.json"
$bootstrap=[ordered]@{
    webServerIpPort='127.0.0.1:18842'; cdnUrl='http://127.0.0.1:18842'
    logServerIpPort='127.0.0.1:8801'; noticeIp='127.0.0.1'
}
[IO.File]::WriteAllText($steamIdPath,'2622000',[Text.Encoding]::ASCII)
[IO.File]::WriteAllText($bootstrapPath,($bootstrap | ConvertTo-Json -Compress),[Text.Encoding]::ASCII)
# Copy only the release's signed list, never other mods or configs from Steam.
if($prebuilt){
    foreach($helper in (Get-Content -LiteralPath "$modSource\Helpers.txt" -Encoding ASCII)){
        if($helper -cnotmatch '^[A-Za-z0-9]+Mod$' -or $helper -eq 'OfflineMod'){throw '辅助模组清单无效。'}
        $target="$client\AstralParty_ModLoader\mods\$helper"
        [void][IO.Directory]::CreateDirectory($target)
        Copy-Item -LiteralPath "$modSource\$helper\$helper.dll","$modSource\$helper\$helper.json" -Destination $target
    }
}
if($Check){
    if($prebuilt){
        Write-Host '资源提取完成，正在运行回归测试，请稍候。'
        & "$build\Server\BugRegressionTests.exe" $build *> "$build\tests.log"
    }else{
        Build-Local 'BugRegressionTests' 'Tests'
        & dotnet "$build\Tests\BugRegressionTests.dll" $build *> "$build\tests.log"
    }
    $code=$LASTEXITCODE
    Get-Content -LiteralPath "$build\tests.log" | Select-String -Pattern 'FAIL|regression scenarios|Exception' | Select-Object -First 12
    if($code -ne 0){throw "验证失败，详见 $build\tests.log"}
    Write-Host '预检完成。未启动客户端，未建立硬链接，未修改防火墙。'
    return
}
$ml="$client\AstralParty_ModLoader"
foreach($folder in @("$data\StreamingAssets\aa","$ml\bootstrap","$ml\sdk","$ml\mods\OfflineMod","$ml\configs","$ml\logs","$userDir\Temp","$userDir\BnSdk\110001933\Log")){
    $null=[IO.Directory]::CreateDirectory($folder)
}
foreach($file in 'AstralParty_CN.exe','UnityPlayer.dll','GameAssembly.dll','baselib.dll'){
    Copy-Item -LiteralPath "$game\$file" -Destination $client
}
foreach($file in 'app.info','boot.config','data.unity3d','RuntimeInitializeOnLoads.json','ScriptingAssemblies.json','il2cpp_data','Plugins','Resources'){
    Copy-Item -LiteralPath "$game\AstralParty_CN_Data\$file" -Destination $data -Recurse
}
foreach($file in 'settings.json','catalog.bundle'){Copy-Item -LiteralPath "$game\$aa\$file" -Destination "$client\$aa"}
if(Test-Path -LiteralPath "$game\AstralParty_CN_Data\StreamingAssets\Audio"){Copy-Item -LiteralPath "$game\AstralParty_CN_Data\StreamingAssets\Audio" -Destination "$data\StreamingAssets" -Recurse}
foreach($file in 'version.dll','CesiumLoader.dll','CesiumLoader-LICENSE.txt','CesiumLoader-NOTICE.txt'){
    if(Test-Path -LiteralPath "$LoaderRoot\$file"){Copy-Item -LiteralPath "$LoaderRoot\$file" -Destination $client}
}
foreach($file in 'sdk\CesiumLoader.SDK.dll','bootstrap\CesiumLoader.Bootstrap.dll','cesium-loader.json','CesiumLoader-LICENSE.txt','CesiumLoader-NOTICE.txt'){
    if(Test-Path -LiteralPath "$loader\$file"){Copy-Item -LiteralPath "$loader\$file" -Destination "$ml\$file"}
}
# 只使用独立的配置和当前项目的模组，不继承其他模组或登录数据。
$config=[ordered]@{
    enabled=$true; useManagedBootstrap=$false; bootstrapAssembly='CesiumLoader.Bootstrap.dll'
    bootstrapType='CesiumLoader.Bootstrap.Bootstrap';bootstrapMethod='Main'
    sdkVersion=$sdkVersion; profile=$id; profileWindowTitle=$false
    consoleEnabled=$false;debugShell=$false;speedControlEnabled=$false
}
$utf8=New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText("$ml\doorstop_config.json",($config | ConvertTo-Json),$utf8)
Copy-Item -LiteralPath "$modSource\OfflineMod.dll","$modSource\OfflineMod.json" -Destination "$ml\mods\OfflineMod"
[IO.File]::WriteAllText("$build\profile.id",$id,$utf8)
Write-Host "本地游戏文件已准备好。"

