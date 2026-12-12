[CmdletBinding()]
param(
    [string]$GameRoot=$env:AP_LITE_GAME,
    [string]$ToolsRoot=$env:AP_LITE_TOOLS,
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
    throw '未找到国服。请用 -GameRoot 指定包含 AstralParty_CN.exe 的目录。'
}
function Require-File([string]$Path){
    if(!(Test-Path -LiteralPath $Path -PathType Leaf)){throw "本机缺少 $Path"}
}
function Build-Local([string]$Project,[string]$Dest,[string[]]$Props=@()){
    & dotnet build "$build\src\$Project" -c Release -o "$build\$Dest" --nologo -v:q @Props
    if($LASTEXITCODE -ne 0){throw "构建失败 $Project"}
}
$game=Resolve-Game $GameRoot
$low="$env:USERPROFILE\AppData\LocalLow\feimo"
$online="$low\AstralParty_CN"
$version='catalog_3.3.0'
$aa='AstralParty_CN_Data\StreamingAssets\aa'
if(!$ToolsRoot){$ToolsRoot="$PSScriptRoot\.tools"}
if(!$LoaderRoot){$LoaderRoot=$game}
foreach($file in 'AssetsTools.NET.dll','AddressablesTools.dll'){Require-File "$ToolsRoot\$file"}
$ToolsRoot=(Get-Item -LiteralPath $ToolsRoot).FullName
$loader="$LoaderRoot\AstralParty_ModLoader"
foreach($file in 'version.dll','AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll','AstralParty_ModLoader\bootstrap\CesiumLoader.Bootstrap.dll','AstralParty_ModLoader\doorstop_config.json'){
    Require-File "$LoaderRoot\$file"
}
$original=Get-Content -LiteralPath "$loader\doorstop_config.json" -Encoding UTF8 -Raw | ConvertFrom-Json
if(!$original.sdkVersion){throw '无法识别本机 CesiumLoader。'}
foreach($file in 'AstralParty_CN.exe','UnityPlayer.dll','baselib.dll','GameAssembly.dll',"$aa\settings.json","$aa\catalog.bundle","AstralParty_CN_Data\app.info"){
    Require-File "$game\$file"
}
foreach($ext in 'json','hash'){Require-File "$online\com.unity.addressables\$version.$ext"}
if($ExtraCache){$ExtraCache=(Get-Item -LiteralPath $ExtraCache).FullName}else{$ExtraCache='-'}
if(!(Get-Command dotnet -ErrorAction SilentlyContinue) -or !(& dotnet --list-sdks | Where-Object {$_ -match '^10\.'})){throw '需要 .NET 10 SDK x64。'}
if(!$RuntimeRoot){$RuntimeRoot="$PSScriptRoot.local"}
$build=[IO.Path]::GetFullPath($RuntimeRoot)
$id='aplite'+[guid]::NewGuid().ToString('N').Substring(0,12)
$userDir="$low\AstralParty_CN_profiles\$id"
if($Check){
    $build="$build.check-$id"
    $userDir="$build\ProfileTest"
    $mode='check'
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
if(Test-Path -LiteralPath $build){throw "目标目录已存在，未覆盖。已装好请运行 Start.cmd。若需重建请选择新的 AP_LITE_HOME。 $build"}
$null=New-Item -ItemType Directory -Path "$build\src"
Write-Host "构建位置 $build"
Get-ChildItem -LiteralPath "$PSScriptRoot\src" -File -Recurse | Where-Object {
    $_.FullName -notmatch '\\(bin|obj)\\' -and ($_.Extension -in '.cs','.csproj' -or $_.Name -eq 'OfflineMod.json')
} | ForEach-Object {
    $to=Join-Path $build $_.FullName.Substring($PSScriptRoot.Length+1)
    $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
    Copy-Item -LiteralPath $_.FullName -Destination $to
}
Build-Local 'Prepare' 'Tools' @("-p:ToolsRoot=$ToolsRoot")
& dotnet "$build\Tools\Prepare.dll" $game $online $build $userDir $ExtraCache $mode
if($LASTEXITCODE -ne 0){throw '资源预检失败。请确认安装和热更新缓存一致，或用 -ExtraCache 指向本机备份中的 AssetBundles 目录。'}
Copy-Item -LiteralPath "$loader\sdk\CesiumLoader.SDK.dll" -Destination "$build\src\Protocol"
Build-Local 'OfflineServer' 'Server'
Build-Local 'LocalCatalog' 'LocalCatalog'
Build-Local 'OfflineMod' 'ModBuild'
if($Check){
    Build-Local 'BugRegressionTests' 'Tests'
    & dotnet "$build\Tests\BugRegressionTests.dll" $build *> "$build\tests.log"
    $code=$LASTEXITCODE
    Get-Content -LiteralPath "$build\tests.log" | Select-String -Pattern 'FAIL|regression scenarios|Exception' | Select-Object -First 12
    if($code -ne 0){throw "验证失败，详见 $build\tests.log"}
    Write-Host '预检完成。未启动客户端，未建立硬链接，未修改防火墙。'
    return
}
$client="$build\Client"
$data="$client\AstralParty_CN_Data"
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
    sdkVersion=[string]$original.sdkVersion; profile=$id; profileWindowTitle=$false
    consoleEnabled=$false;debugShell=$false;speedControlEnabled=$false
}
$utf8=New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText("$ml\doorstop_config.json",($config | ConvertTo-Json),$utf8)
Copy-Item -LiteralPath "$build\ModBuild\OfflineMod.dll","$build\src\OfflineMod\OfflineMod.json" -Destination "$ml\mods\OfflineMod"
[IO.File]::WriteAllText("$build\profile.id",$id,$utf8)
Write-Host "本地构建完成。请按 README 配置本副本的出站限制，再运行 Start.cmd。"

