[CmdletBinding()]
param(
    [string]$GameRoot=$env:AP_LITE_GAME,
    [string]$LoaderRoot=$env:AP_LITE_LOADER,
    [string]$LoaderZip=$env:AP_LITE_LOADER_ZIP,
    [string]$LoaderUrl=$env:AP_LITE_LOADER_URL,
    [string]$ExtraCache=$env:AP_LITE_CACHE,
    [string]$RuntimeRoot=$env:AP_LITE_HOME,
    [switch]$NoHelpers,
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
function Test-IncludeHelperMods([string]$PackageRoot,[bool]$NoHelpersSwitch,[string]$EnvFlag){
    if($NoHelpersSwitch){return $false}
    if($EnvFlag -and $EnvFlag.Trim() -match '^(0|false|no|off)$'){return $false}
    $cfg=Join-Path $PackageRoot 'HelperMods.txt'
    if(Test-Path -LiteralPath $cfg -PathType Leaf){
        $val=([IO.File]::ReadAllText($cfg)).Trim()
        if($val -match '^(0|false|no|off)$'){return $false}
    }
    return $true
}
function Assert-SafeUpstreamEntry([object]$Entry){
    $source=[string]$Entry.source
    $target=[string]$Entry.target
    $sha=[string]$Entry.sha256
    if(!$source -or $source.StartsWith('/') -or $source.StartsWith('\') -or $source.Contains('..') -or $source.Contains(':')){
        throw "上游压缩包条目路径无效：$source"
    }
    if(!$target -or [IO.Path]::IsPathRooted($target) -or $target.Contains('..') -or !$target.StartsWith('Client\',[StringComparison]::OrdinalIgnoreCase)){
        throw "上游目标路径无效：$target"
    }
    if($sha -notmatch '^[0-9A-Fa-f]{64}$'){throw "上游文件校验值格式无效：$target"}
}
function Resolve-UpstreamArchive([object]$Manifest,[string]$PackageRoot,[string]$ExplicitZip,[string]$CustomUrl,[bool]$AllowInteractive=$false){
    $archiveName=[string]$Manifest.name
    $expectedHash=[string]$Manifest.sha256
    if(!$archiveName -or $archiveName.IndexOfAny([char[]]@('\','/',':')) -ge 0 -or $archiveName.Contains('..')){
        throw '上游压缩包名称无效。'
    }
    if($expectedHash -notmatch '^[0-9A-Fa-f]{64}$'){throw '上游压缩包校验值格式无效。'}
    if($ExplicitZip){
        $candidate=$ExplicitZip.Trim().Trim('"').Trim("'")
        if(Test-Path -LiteralPath $candidate -PathType Container){$candidate=Join-Path $candidate $archiveName}
        if(!(Test-Path -LiteralPath $candidate -PathType Leaf)){throw "找不到指定的上游加载器压缩包：$ExplicitZip"}
        $actual=(Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
        if($actual -ne $expectedHash){
            throw "指定的上游加载器压缩包校验失败：$candidate（期望 $expectedHash，实际 $actual）。"
        }
        Write-Host "已核验指定上游加载器：$candidate"
        return [pscustomobject]@{Path=(Get-Item -LiteralPath $candidate).FullName;IsTemporary=$false}
    }
    $localZip=Join-Path $PackageRoot $archiveName
    if(Test-Path -LiteralPath $localZip -PathType Leaf){
        $actual=(Get-FileHash -LiteralPath $localZip -Algorithm SHA256).Hash
        if($actual -ne $expectedHash){
            throw "解压目录中的 $archiveName 校验失败（期望 $expectedHash，实际 $actual）。请重新从上游下载或删掉损坏文件后重试。"
        }
        Write-Host "已核验本机上游加载器：$localZip"
        return [pscustomobject]@{Path=(Get-Item -LiteralPath $localZip).FullName;IsTemporary=$false}
    }
    $urls=@()
    if($CustomUrl){
        $urls+=@($CustomUrl.Trim())
    }else{
        $urls+=@([string]$Manifest.url)
        if($Manifest.PSObject.Properties['mirrors'] -and $Manifest.mirrors){
            foreach($m in @($Manifest.mirrors)){
                if($m){$urls+=@(([string]$m).Trim())}
            }
        }
    }
    foreach($u in $urls){
        $uri=$null
        if(![Uri]::TryCreate($u,[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -cne 'https'){
            throw "上游下载地址必须使用 HTTPS：$u"
        }
    }
    Write-Host "正在获取上游 CesiumLoader $($Manifest.version)（约 2.8 MB），仅首次准备需要联网..."
    $errors=@()
    $prevProgress=$ProgressPreference
    try {
        [Net.ServicePointManager]::SecurityProtocol=[Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $ProgressPreference='SilentlyContinue'
        for($i=0; $i -lt $urls.Count; $i++){
            $downloadUrl=$urls[$i]
            $label=if($CustomUrl){'指定源'}elseif($i -eq 0){'GitHub 官方源'}else{"国内镜像源 $i"}
            $tempZip=Join-Path ([IO.Path]::GetTempPath()) ('aplite-upstream-'+[guid]::NewGuid().ToString('N')+'.zip')
            Write-Host "  尝试 [$($i+1)/$($urls.Count)] $label..."
            try {
                Invoke-WebRequest -Uri $downloadUrl -OutFile $tempZip -UseBasicParsing -TimeoutSec 20
                $actual=(Get-FileHash -LiteralPath $tempZip -Algorithm SHA256).Hash
                if($actual -eq $expectedHash){
                    Write-Host "上游加载器下载并校验通过（来源：$label，SHA-256 匹配）。"
                    return [pscustomobject]@{Path=$tempZip;IsTemporary=$true}
                }
                Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
                $errors+="$label 校验不匹配"
                Write-Host "  $label 文件校验未通过，自动切换下一个源..."
            } catch {
                if(Test-Path -LiteralPath $tempZip){Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue}
                $errors+="$label ($($_.Exception.Message))"
                if($i + 1 -lt $urls.Count){Write-Host "  $label 连接失败，自动切换备用镜像..."}
            }
        }
    } finally {
        $ProgressPreference=$prevProgress
    }
    if($AllowInteractive -and ![Console]::IsInputRedirected){
        Write-Host ""
        Write-Host "自动下载上游加载器未成功。你可以用浏览器打开下方任一地址下载 $archiveName（约 2.8 MB）：" -ForegroundColor Yellow
        foreach($u in $urls){ Write-Host "  $u" }
        Write-Host "下载后，可将文件直接拖进此窗口按回车，或复制到 `"$localZip`" 后重新双击启动。"
        while($true){
            $typed=Read-Host "请拖入 $archiveName 并按回车（直接回车取消退出）"
            if([string]::IsNullOrWhiteSpace($typed)){break}
            $candidate=$typed.Trim().Trim('"').Trim("'")
            if(Test-Path -LiteralPath $candidate -PathType Container){$candidate=Join-Path $candidate $archiveName}
            if(!(Test-Path -LiteralPath $candidate -PathType Leaf)){
                Write-Host "找不到文件：$candidate，请重新拖入。" -ForegroundColor Red
                continue
            }
            $actual=(Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
            if($actual -ne $expectedHash){
                Write-Host "文件 SHA-256 校验不匹配（期望 $expectedHash），请确认是原版 $archiveName。" -ForegroundColor Red
                continue
            }
            Write-Host "已核验手动提供的上游加载器：$candidate"
            return [pscustomobject]@{Path=(Get-Item -LiteralPath $candidate).FullName;IsTemporary=$false}
        }
    }
    throw "无法自动下载上游加载器 $archiveName（$($errors -join '；')）。请手动从 $($Manifest.url) 或备用镜像下载后放到 `"$localZip`"，再重新启动。"
}
function Install-UpstreamFiles([string]$ArchivePath,[object]$Manifest,[string]$TargetRuntimeRoot,[bool]$IncludeHelpers=$true){
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $clientRoot=[IO.Path]::GetFullPath((Join-Path $TargetRuntimeRoot 'Client')).TrimEnd('\') + '\'
    $zip=[IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $index=@{}
        foreach($entry in $zip.Entries){
            if($entry.Name){$index[$entry.FullName.Replace('\','/').ToLowerInvariant()]=$entry}
        }
        foreach($spec in $Manifest.files){
            Assert-SafeUpstreamEntry $spec
            $isOptional=($spec.PSObject.Properties['optional'] -and [bool]$spec.optional)
            if($isOptional -and !$IncludeHelpers){continue}
            $key=([string]$spec.source).Replace('\','/').ToLowerInvariant()
            if(!$index.ContainsKey($key)){throw "上游压缩包缺少必需文件：$($spec.source)"}
            $dest=[IO.Path]::GetFullPath((Join-Path $TargetRuntimeRoot ([string]$spec.target)))
            if(!$dest.StartsWith($clientRoot,[StringComparison]::OrdinalIgnoreCase)){
                throw "上游文件目标越界：$($spec.target)"
            }
            $dir=[IO.Path]::GetDirectoryName($dest)
            if($dir){[void][IO.Directory]::CreateDirectory($dir)}
            $inStream=$index[$key].Open()
            try {
                $outStream=[IO.File]::Open($dest,[IO.FileMode]::Create,[IO.FileAccess]::Write,[IO.FileShare]::None)
                try { $inStream.CopyTo($outStream) } finally { $outStream.Dispose() }
            } finally { $inStream.Dispose() }
            $actual=(Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash
            if($actual -ne [string]$spec.sha256){
                throw "提取的上游文件校验失败：$($spec.target)"
            }
        }
    } finally {
        $zip.Dispose()
    }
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
$upstreamManifest=$null
$loader=$null
if($prebuilt){
    foreach($f in 'Host\AstralParty.OfflineServer.exe','Host\AstralParty.LocalCatalog.exe','Host\BugRegressionTests.exe','Mod\OfflineMod.dll','Mod\OfflineMod.json','Loader\Upstream.json'){
        Require-File "$PSScriptRoot\Payload\$f"
    }
    $upstreamManifest=Get-Content -LiteralPath "$PSScriptRoot\Payload\Loader\Upstream.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $sdkVersion=[string]$upstreamManifest.version
    if(!$sdkVersion -or ([version]$sdkVersion -lt [version]'4.7.0')){throw "上游加载器清单版本不受支持：$sdkVersion"}
    if(!$upstreamManifest.files -or @($upstreamManifest.files).Count -eq 0){throw '上游加载器清单为空。'}
    foreach($spec in $upstreamManifest.files){Assert-SafeUpstreamEntry $spec}
}else{
    if(!$LoaderRoot){$LoaderRoot=$game}
    $configText=Get-Content -LiteralPath "$LoaderRoot\AstralParty_ModLoader\doorstop_config.json" -Encoding UTF8 -Raw
    if($configText -notmatch '"sdkVersion"\s*:\s*"([\d.]+)"'){throw '无法识别本机 CesiumLoader。'}
    $sdkVersion=$Matches[1]
    $loader="$LoaderRoot\AstralParty_ModLoader"
    foreach($file in 'version.dll','CesiumLoader.dll','AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll'){
        Require-File "$LoaderRoot\$file"
    }
    # The SDK keeps an older AssemblyVersion for binary compatibility.
    $sdkFile = [Diagnostics.FileVersionInfo]::GetVersionInfo("$loader\sdk\CesiumLoader.SDK.dll")
    $sdkActual = [Version]::new($sdkFile.FileMajorPart,$sdkFile.FileMinorPart,$sdkFile.FileBuildPart,$sdkFile.FilePrivatePart)
    if(([version]$sdkVersion -lt [version]'4.7.0') -or ($sdkActual -lt [version]'4.7.0')){
        throw "需要 CesiumLoader 和 SDK 4.7.0 或更高版本。配置版本 $sdkVersion，SDK 文件版本 $sdkActual。"
    }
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
    if($base -and $build.StartsWith($base.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw '运行目录必须位于游戏、用户缓存和源码目录之外。'}
}
if(Test-Path -LiteralPath $build){throw "运行目录已存在且未完成安装。请保留并改名后重试，或解压到新目录。 $build"}
$upstreamArchive=$null
$includeHelpers=$true
if($prebuilt){
    $includeHelpers=Test-IncludeHelperMods $PSScriptRoot ([bool]$NoHelpers) ([string]$env:AP_LITE_HELPER_MODS)
    $upstreamArchive=Resolve-UpstreamArchive $upstreamManifest $PSScriptRoot $LoaderZip $LoaderUrl (!$Check)
}
try {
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
# Extract only the signed upstream file whitelist, never other mods or configs from Steam.
if($prebuilt){
    Install-UpstreamFiles $upstreamArchive.Path $upstreamManifest $build $includeHelpers
    if(!$includeHelpers){Write-Host '已按配置跳过 6 项辅助模组，仅安装核心加载器与 OfflineMod。'}
    $sdkFile=[Diagnostics.FileVersionInfo]::GetVersionInfo("$build\Client\AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll")
    $sdkActual=[Version]::new($sdkFile.FileMajorPart,$sdkFile.FileMinorPart,$sdkFile.FileBuildPart,$sdkFile.FilePrivatePart)
    if($sdkActual -lt [version]'4.7.0'){throw "上游 SDK 文件版本过低：$sdkActual"}
}
if($Check){
    if($prebuilt){
        Write-Host '资源与上游组件校验完成，正在运行回归测试，请稍候。'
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
foreach($folder in @("$data\StreamingAssets\aa","$ml\sdk","$ml\mods\OfflineMod","$ml\configs","$ml\logs","$userDir\Temp","$userDir\BnSdk\110001933\Log")){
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
if(!$prebuilt){
    foreach($file in 'version.dll','CesiumLoader.dll','CesiumLoader-LICENSE.txt','CesiumLoader-NOTICE.txt'){
        if(Test-Path -LiteralPath "$LoaderRoot\$file"){Copy-Item -LiteralPath "$LoaderRoot\$file" -Destination $client}
    }
    foreach($file in 'sdk\CesiumLoader.SDK.dll','CesiumLoader-LICENSE.txt','CesiumLoader-NOTICE.txt'){
        if(Test-Path -LiteralPath "$loader\$file"){Copy-Item -LiteralPath "$loader\$file" -Destination "$ml\$file"}
    }
}
# 只使用独立的配置和当前项目的模组，不继承其他模组或登录数据。
$config=[ordered]@{
    enabled=$true; updateCheckEnabled=$false
    sdkVersion=$sdkVersion; profile=$id; profileWindowTitle=$false
    consoleEnabled=$false;debugShell=$false;speedControlEnabled=$false
}
$utf8=New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText("$ml\doorstop_config.json",($config | ConvertTo-Json),$utf8)
Copy-Item -LiteralPath "$modSource\OfflineMod.dll","$modSource\OfflineMod.json" -Destination "$ml\mods\OfflineMod"
[IO.File]::WriteAllText("$build\profile.id",$id,$utf8)
Write-Host "本地游戏文件已准备好。"
} finally {
    if($upstreamArchive -and $upstreamArchive.IsTemporary -and (Test-Path -LiteralPath $upstreamArchive.Path)){
        Remove-Item -LiteralPath $upstreamArchive.Path -Force -ErrorAction SilentlyContinue
    }
}

