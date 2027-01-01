# Maintainers only. Build in a new directory, never in the game installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProtocolDir,
    [Parameter(Mandatory)][string]$LoaderZip,
    [Parameter(Mandatory)][string]$NoticesDir,
    [Parameter(Mandatory)][string]$Workspace,
    [string]$TestServerData,
    [ValidatePattern('^[0-9a-f]{64}$')][string]$ReleaseId=([guid]::NewGuid().ToString('N')+[guid]::NewGuid().ToString('N'))
)
$ErrorActionPreference='Stop'
$Workspace=[IO.Path]::GetFullPath($Workspace)
if(Test-Path -LiteralPath $Workspace){throw "Choose an unused build directory."}
$upstreamUrl='https://github.com/higashitaniyume/CesiumLoader/releases/download/modloader-4.7.0/cesium-loader-4.7.0.zip'
$upstreamMirrors=@(
    "https://gh-proxy.org/$upstreamUrl",
    "https://ghproxy.net/$upstreamUrl",
    "https://gh-proxy.com/$upstreamUrl"
)
$upstreamHash='AED021A273F7605FC4B0D80C6BD1018DDCC380AB1AD6B413CD92A62BE85E15D5'
if((Get-FileHash -LiteralPath $LoaderZip -Algorithm SHA256).Hash -ne $upstreamHash){throw 'Expected the upstream cesium-loader-4.7.0.zip'}
$package=Join-Path $Workspace 'AstralParty-Offline-Lite'
$dist="$package\Payload"
$build="$Workspace\build"
$loader="$Workspace\upstream"
foreach($dir in 'Host','Loader','Mod','Notices'){
    [void][IO.Directory]::CreateDirectory("$dist\$dir")
}
Expand-Archive -LiteralPath $LoaderZip -DestinationPath $loader
[void][IO.Directory]::CreateDirectory("$build\src")
Copy-Item -LiteralPath $ProtocolDir -Destination "$build\src\Protocol" -Recurse
Copy-Item -LiteralPath "$loader\AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll" -Destination "$build\src\Protocol"
Get-ChildItem -LiteralPath "$PSScriptRoot\src" -Recurse -File | Where-Object {
    $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Extension -in '.cs','.csproj'
} | ForEach-Object {
    $file=Join-Path $build $_.FullName.Substring($PSScriptRoot.Length+1)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    Copy-Item -LiteralPath $_.FullName -Destination $file
}
[IO.File]::WriteAllText("$build\src\OfflineMod\ReleaseIdentity.cs",'[assembly: System.Reflection.AssemblyMetadata("ReleaseId", "' + $ReleaseId + '")]')
foreach($name in 'OfflineServer','LocalCatalog'){
    Copy-Item -LiteralPath "$build\src\OfflineMod\ReleaseIdentity.cs" -Destination "$build\src\$name"
}

foreach($project in 'OfflineServer','LocalCatalog','Prepare','BugRegressionTests','LanBridge'){
    $output=if($project -eq 'OfflineServer'){"$build\Server"}else{"$build\$project"}
    & dotnet publish "$build\src\$project" -c Release -r win-x64 --self-contained true -o $output -p:DebugType=None -p:DebugSymbols=false -v:q
    if($LASTEXITCODE){throw "Build failed: $project"}
}
& dotnet build "$build\src\OfflineMod" -c Release -o "$build\Mod" -p:DebugType=None -p:DebugSymbols=false -v:q
if($LASTEXITCODE){throw 'Mod build failed.'}
# LocalCatalog references only the shared .NET / ASP.NET runtime. Use that as
# the base. Never wildcard-copy Server, Tests, Protocol, or the mod loader.
Get-ChildItem -LiteralPath "$build\LocalCatalog" -File | Where-Object {$_.Extension -in '.json','.dll','.exe'} | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination "$dist\Host"
}
foreach($item in @('Server\AstralParty.OfflineServer','LanBridge\AstralParty.LanBridge','Prepare\Prepare','BugRegressionTests\BugRegressionTests')){
    foreach($ext in '.dll','.exe','.deps.json','.runtimeconfig.json'){
        Copy-Item -LiteralPath "$build\$item$ext" -Destination "$dist\Host"
    }
}
foreach($item in 'Server\Google.Protobuf.dll','Server\Google.Protobuf.Runtime.dll','Prepare\AssetsTools.NET.dll'){
    Copy-Item -LiteralPath "$build\$item" -Destination "$dist\Host"
}
Copy-Item -LiteralPath "$build\Mod\OfflineMod.dll","$PSScriptRoot\src\OfflineMod\OfflineMod.json" -Destination "$dist\Mod"
# Pin the unmodified upstream CesiumLoader 4.7.0 archive and selected helper mods by
# SHA-256 instead of bundling upstream loader/mod binaries inside the release ZIP.
$helpers=@('CombatOddsMod','ForkDirectionMod','MapPeekMod','ShopRelicPeekMod','SpeedHackMod','TurnClockMod')
$upstreamSpecs=@()
$loaderItems=@(
    @{source='version.dll';target='Client\version.dll'},
    @{source='CesiumLoader.dll';target='Client\CesiumLoader.dll'},
    @{source='CesiumLoader-LICENSE.txt';target='Client\CesiumLoader-LICENSE.txt'},
    @{source='CesiumLoader-NOTICE.txt';target='Client\CesiumLoader-NOTICE.txt'},
    @{source='AstralParty_ModLoader/CesiumLoader-LICENSE.txt';target='Client\AstralParty_ModLoader\CesiumLoader-LICENSE.txt'},
    @{source='AstralParty_ModLoader/CesiumLoader-NOTICE.txt';target='Client\AstralParty_ModLoader\CesiumLoader-NOTICE.txt'},
    @{source='AstralParty_ModLoader/sdk/CesiumLoader.SDK.dll';target='Client\AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll'}
)
foreach($item in $loaderItems){
    $srcPath=Join-Path $loader ($item.source.Replace('/','\'))
    if(!(Test-Path -LiteralPath $srcPath -PathType Leaf)){throw "Missing upstream loader file: $($item.source)"}
    $upstreamSpecs+=[ordered]@{
        source=$item.source
        target=$item.target
        sha256=(Get-FileHash -LiteralPath $srcPath -Algorithm SHA256).Hash
        optional=$false
    }
}
foreach($id in $helpers){
    $src="$loader\AstralParty_ModLoader\mods\$id"
    $meta=Get-Content -LiteralPath "$src\$id.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    if($meta.id -cne $id){throw "Unexpected upstream mod: $id"}
    foreach($ext in '.dll','.json'){
        $file="$src\$id$ext"
        if(!(Test-Path -LiteralPath $file -PathType Leaf)){throw "Missing upstream mod file: $id$ext"}
        $upstreamSpecs+=[ordered]@{
            source="AstralParty_ModLoader/mods/$id/$id$ext"
            target="Client\AstralParty_ModLoader\mods\$id\$id$ext"
            sha256=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
            optional=$true
        }
    }
}
$upstreamManifest=[ordered]@{
    name='cesium-loader-4.7.0.zip'
    version='4.7.0'
    url=$upstreamUrl
    mirrors=@($upstreamMirrors)
    sha256=$upstreamHash
    files=@($upstreamSpecs)
}
[IO.File]::WriteAllText("$dist\Loader\Upstream.json",($upstreamManifest | ConvertTo-Json -Depth 4 -Compress),[Text.UTF8Encoding]::new($false))
foreach($name in 'AssetsTools.NET','CesiumLoader.SDK','Google.Protobuf'){
    Copy-Item -LiteralPath "$NoticesDir\$name.txt" -Destination "$dist\Notices"
}
$pkgs=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{"$env:USERPROFILE\.nuget\packages"}
$runtime=(Get-Content "$build\LocalCatalog\AstralParty.LocalCatalog.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
foreach($framework in $runtime.includedFrameworks){
    foreach($name in 'LICENSE.txt','THIRD-PARTY-NOTICES.TXT'){
        Copy-Item -LiteralPath "$pkgs\$($framework.name).Runtime.win-x64\$($framework.version)\$name" -Destination "$dist\Notices\$($framework.name)-$name"
    }
}
foreach($name in 'Play.cmd','Play.ps1','Lan.cmd','Lan.ps1','Setup.ps1','Start.ps1','Firewall.ps1','README.md','LICENSE','Appearance.txt','HelperMods.txt'){
    Copy-Item -LiteralPath "$PSScriptRoot\$name" -Destination $package
}
# A local preference must never change the public default.
[IO.File]::WriteAllText("$package\Appearance.txt","0`n")
[IO.File]::WriteAllText("$package\HelperMods.txt","1`n")
# Refuse to ship local protocol libraries, upstream loader/mod binaries, caches, game executables, symbols or saves.
$private=Get-ChildItem "$build\src\Protocol" -Filter '*.dll' -File | ForEach-Object {(Get-FileHash $_.FullName).Hash}
$forbiddenUpstream=@('version.dll','CesiumLoader.dll','CesiumLoader.SDK.dll') + ($helpers | ForEach-Object { "$_.dll" })
foreach($f in Get-ChildItem -LiteralPath $package -Recurse -File){
    if($f.Name -match '^(AstralParty_CN|AstralParty\.Runtime|Unity|GameAssembly|player_save|catalog_|__data|__info)' -or $f.Extension -in '.bin','.bundle','.log','.pdb','.es3'){throw $f.Name}
    if($f.Name -in $forbiddenUpstream){throw "Forbidden upstream binary in package: $($f.Name)"}
    if($f.Extension -eq '.dll' -and $private -contains (Get-FileHash $f.FullName).Hash){throw $f.Name}
}
& "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "$PSScriptRoot\Test-Launcher.ps1"
if($LASTEXITCODE -ne 0){throw "Launcher tests failed."}
# Exercise the staged server with real loopback peers and the release bridge.
# Test files and local tables stay outside the package.
if(!$TestServerData){$TestServerData=Join-Path (Split-Path (Split-Path $ProtocolDir -Parent) -Parent) 'ServerData'}
if(!(Test-Path -LiteralPath "$TestServerData\configs\Character.bin")){
    throw '请传入 -TestServerData，指向预检生成的 ServerData 目录。'
}
# Require all four appearance scenarios to be registered and passing in the normal suite.
& "$build\BugRegressionTests\BugRegressionTests.exe" $TestServerData --server-data --appearance *> "$build\appearance-tests.log"
if($LASTEXITCODE -ne 0 -or @(Select-String -LiteralPath "$build\appearance-tests.log" -Pattern '^PASS Appearance ').Count -lt 4){
    throw "Appearance checks failed or missing. See $build\appearance-tests.log"
}
Write-Host 'APPEARANCE PASS'
$lanTests="$build\LanTests"
& dotnet publish "$build\src\LanTests" -c Release -r win-x64 --self-contained true -o $lanTests -v:q
if($LASTEXITCODE){throw 'LAN test build failed'}
Copy-Item -Path "$build\LanBridge\AstralParty.LanBridge.*" -Destination $lanTests -Force
& "$lanTests\LanTests.exe" $TestServerData *> "$build\lan-tests.log"
if($LASTEXITCODE -ne 0 -or !(Select-String -LiteralPath "$build\lan-tests.log" -Pattern '^LAN PASS$' -Quiet)){
    throw "联机回归测试失败，已停止打包。请检查 $build\lan-tests.log"
}
Write-Host 'LAN PASS'
& "$lanTests\LanTests.exe" $TestServerData --identity *> "$build\lan-identity.log"
if($LASTEXITCODE -ne 0 -or !(Select-String -LiteralPath "$build\lan-identity.log" -Pattern '^LAN IDENTITY PASS$' -Quiet)){
    throw "联机身份与战斗测试失败，已停止打包。请检查 $build\lan-identity.log"
}
Write-Host 'LAN IDENTITY PASS'
# Sign a file manifest for this build. The independent GitHub ZIP digest remains the
# trusted reference for downloads. No private signing key is written to disk.
$records=foreach($file in Get-ChildItem -LiteralPath $package -File -Recurse | Sort-Object FullName){
    $relative=$file.FullName.Substring($package.Length+1)
    if($relative -in 'Appearance.txt','HelperMods.txt','README.md' -or $relative.StartsWith('Payload\Notices\')){continue}
    $installed=switch($relative){
        'Payload\Mod\OfflineMod.dll' {'Client\AstralParty_ModLoader\mods\OfflineMod\OfflineMod.dll'}
        'Payload\Mod\OfflineMod.json' {'Client\AstralParty_ModLoader\mods\OfflineMod\OfflineMod.json'}
        'Payload\Host\AstralParty.LocalCatalog.dll' {'Server\AstralParty.LocalCatalog.dll'}
        'Payload\Host\AstralParty.LocalCatalog.exe' {'Server\AstralParty.LocalCatalog.exe'}
        'Payload\Host\AstralParty.LanBridge.dll' {'Server\AstralParty.LanBridge.dll'}
        'Payload\Host\AstralParty.LanBridge.exe' {'Server\AstralParty.LanBridge.exe'}
        'Payload\Host\AstralParty.OfflineServer.dll' {'Server\AstralParty.OfflineServer.dll'}
        'Payload\Host\AstralParty.OfflineServer.exe' {'Server\AstralParty.OfflineServer.exe'}
        default {''}
    }
    [ordered]@{path=$relative;hash=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash;installed=$installed}
}
$manifest=[Text.Encoding]::UTF8.GetBytes(([ordered]@{version='1.1.32';build=$ReleaseId;files=@($records)}|ConvertTo-Json -Depth 4 -Compress))
$rsa=[Security.Cryptography.RSACng]::new(3072)
try {
    $sig=$rsa.SignData($manifest,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $key=[Convert]::ToBase64String($rsa.ExportParameters($false).Modulus)
} finally { $rsa.Dispose() }
[IO.File]::WriteAllBytes("$package\Release.json",$manifest)
[IO.File]::WriteAllText("$package\Release.sig",[Convert]::ToBase64String($sig))
$checker=[IO.File]::ReadAllText("$PSScriptRoot\ReleaseCheck.ps1").Replace('@RELEASE_PUBLIC_KEY@',$key)
[IO.File]::WriteAllText("$package\ReleaseCheck.ps1",$checker,[Text.UTF8Encoding]::new($true))
& "$package\ReleaseCheck.ps1"

Write-Host "Staged for testing: $package"
