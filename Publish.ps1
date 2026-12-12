# Maintainers only. Build in a new directory, never in the game installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProtocolDir,
    [Parameter(Mandatory)][string]$LoaderZip,
    [Parameter(Mandatory)][string]$NoticesDir,
    [Parameter(Mandatory)][string]$Workspace
)
$ErrorActionPreference='Stop'
$Workspace=[IO.Path]::GetFullPath($Workspace)
if(Test-Path -LiteralPath $Workspace){throw "Choose an unused build directory."}
if((Get-FileHash -LiteralPath $LoaderZip).Hash -ne 'A40E86752D0CE62DAAE219A0698DDC36D3DB6F182974A83F1F0C1E18C0D67B6B'){throw 'Expected the upstream cesium-loader-4.2.0.zip'}
$package=Join-Path $Workspace 'AstralParty-Offline-Lite'
$dist="$package\Payload"
$build="$Workspace\build"
$loader="$Workspace\upstream"
foreach($dir in 'Host','Loader','Mod','Loader\AstralParty_ModLoader\sdk','Loader\AstralParty_ModLoader\bootstrap','Notices'){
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
foreach($project in 'OfflineServer','LocalCatalog','Prepare','BugRegressionTests'){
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
foreach($item in @('Server\AstralParty.OfflineServer','Prepare\Prepare','BugRegressionTests\BugRegressionTests')){
    foreach($ext in '.dll','.exe','.deps.json','.runtimeconfig.json'){
        Copy-Item -LiteralPath "$build\$item$ext" -Destination "$dist\Host"
    }
}
foreach($item in 'Server\Google.Protobuf.dll','Server\Google.Protobuf.Runtime.dll','Prepare\AssetsTools.NET.dll'){
    Copy-Item -LiteralPath "$build\$item" -Destination "$dist\Host"
}
Copy-Item -LiteralPath "$build\Mod\OfflineMod.dll","$PSScriptRoot\src\OfflineMod\OfflineMod.json" -Destination "$dist\Mod"
foreach($item in 'version.dll','CesiumLoader.dll','CesiumLoader-LICENSE.txt','CesiumLoader-NOTICE.txt','AstralParty_ModLoader\sdk\CesiumLoader.SDK.dll','AstralParty_ModLoader\bootstrap\CesiumLoader.Bootstrap.dll'){
    Copy-Item -LiteralPath "$loader\$item" -Destination "$dist\Loader\$item"
}
foreach($name in 'AssetsTools.NET','CesiumLoader.SDK','Google.Protobuf','MinHook','fmt','nlohmann_json','spdlog'){
    Copy-Item -LiteralPath "$NoticesDir\$name.txt" -Destination "$dist\Notices"
}
$pkgs=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{"$env:USERPROFILE\.nuget\packages"}
$runtime=(Get-Content "$build\LocalCatalog\AstralParty.LocalCatalog.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
foreach($framework in $runtime.includedFrameworks){
    foreach($name in 'LICENSE.txt','THIRD-PARTY-NOTICES.TXT'){
        Copy-Item -LiteralPath "$pkgs\$($framework.name).Runtime.win-x64\$($framework.version)\$name" -Destination "$dist\Notices\$($framework.name)-$name"
    }
}
foreach($name in 'Play.cmd','Play.ps1','Setup.ps1','Start.ps1','Firewall.ps1','README.md','Appearance.txt'){
    Copy-Item -LiteralPath "$PSScriptRoot\$name" -Destination $package
}
# A local preference must never change the public default.
[IO.File]::WriteAllText("$package\Appearance.txt","0`n")
# Refuse to ship local protocol libraries, caches, game executables, symbols or saves.
$private=Get-ChildItem "$build\src\Protocol" -Filter '*.dll' -File | ForEach-Object {(Get-FileHash $_.FullName).Hash}
foreach($f in Get-ChildItem -LiteralPath $package -Recurse -File){
    if($f.Name -match '^(AstralParty_CN|AstralParty\.Runtime|Unity|GameAssembly|player_save|catalog_|__data|__info)' -or $f.Extension -in '.bin','.bundle','.log','.pdb','.es3'){throw $f.Name}
    if($f.Extension -eq '.dll' -and $f.Name -ne 'CesiumLoader.SDK.dll' -and $private -contains (Get-FileHash $f.FullName).Hash){throw $f.Name}
}
Write-Host "Staged for testing: $package"
