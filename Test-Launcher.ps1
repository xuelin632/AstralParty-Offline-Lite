param([string]$source=$PSScriptRoot)
$ErrorActionPreference='Stop'
$errors=$null
foreach ($script in Get-ChildItem -LiteralPath $source -Filter '*.ps1'){
    $tree=[Management.Automation.Language.Parser]::ParseFile($script.FullName,[ref]$null,[ref]$errors)
    if($errors){ throw "$script $errors" }
    if($script.Name -notin 'Start.ps1','Setup.ps1'){continue}
    $funcs=$tree.FindAll({param($ast) $ast -is [Management.Automation.Language.FunctionDefinitionAst]},$true)
    foreach ($func in $funcs) {
        if($func.Name -in "Get-ActiveFirewallMask","Assert-ActiveFirewallProfiles","Test-IncludeHelperMods","Assert-SafeUpstreamEntry","Resolve-UpstreamArchive","Install-UpstreamFiles"){
            . ([scriptblock]::Create($func.Extent.Text))
        }
    }
}
$cases=0
foreach($mask in 1..7){
 foreach($disabled in 0..7) {
    $data=@(foreach ($bit in 1,2,4){
      [pscustomobject]@{Name=@{1='Domain';2='Private';4='Public'}[$bit];Enabled= !($bit -band $disabled);AllowLocalFirewallRules='True'}
    })
    $ok=$true
    try { Assert-ActiveFirewallProfiles $mask $data } catch { $ok=$false; if(!$_.Exception.Message.Contains('(')){throw} }
    if ($ok -ne (!($mask -band $disabled))) {throw "disabled case $mask / $disabled"}
    $cases++
    if ($mask -eq 6 -and $disabled -eq 1) {Write-Host "Domain off, Private + Public active: $ok"}
    foreach($row in $data){$row.AllowLocalFirewallRules=$row.Enabled.ToString(); $row.Enabled=$true}
    $ok=$true
    try { Assert-ActiveFirewallProfiles $mask $data } catch { $ok=$false }
    if ($ok -ne (!($mask -band $disabled))) {throw "rule case $mask / $disabled"}
    $cases++
 }
}
foreach($m in 0,8,-1,2147483647){
 if ((Get-ActiveFirewallMask ([pscustomobject]@{CurrentProfileTypes=$m})) -ne 7){throw "unknown $m"}
 $cases++
}
$ok=$false
try {Assert-ActiveFirewallProfiles 6 @([pscustomobject]@{Name='Private';Enabled='True';AllowLocalFirewallRules='True'})} catch {$ok=$true}
if(!$ok){throw 'missing profile accepted'}
$cases++

# Upstream manifest safety & offline extraction tests
$goodHash='A' * 64
Assert-SafeUpstreamEntry ([pscustomobject]@{source='version.dll';target='Client\version.dll';sha256=$goodHash})
$cases++
foreach($bad in @(
    @{source='../evil.dll';target='Client\version.dll';sha256=$goodHash},
    @{source='/abs.dll';target='Client\version.dll';sha256=$goodHash},
    @{source='version.dll';target='Server\version.dll';sha256=$goodHash},
    @{source='version.dll';target='Client\..\escape.dll';sha256=$goodHash},
    @{source='version.dll';target='C:\Windows\evil.dll';sha256=$goodHash},
    @{source='version.dll';target='Client\version.dll';sha256='not-a-sha256'}
)){
    $rejected=$false
    try { Assert-SafeUpstreamEntry ([pscustomobject]$bad) } catch { $rejected=$true }
    if(!$rejected){throw "unsafe upstream entry accepted: $($bad.source) -> $($bad.target)"}
    $cases++
}
$tmpRoot=Join-Path ([IO.Path]::GetTempPath()) ('aplite-launcher-test-' + [guid]::NewGuid().ToString('N'))
try {
    [void][IO.Directory]::CreateDirectory("$tmpRoot\pkg")
    [void][IO.Directory]::CreateDirectory("$tmpRoot\stage\AstralParty_ModLoader\mods\DemoMod")
    [void][IO.Directory]::CreateDirectory("$tmpRoot\runtime")
    [IO.File]::WriteAllText("$tmpRoot\stage\sample.dll",'sample-loader-bytes',[Text.Encoding]::ASCII)
    [IO.File]::WriteAllText("$tmpRoot\stage\extra.dll",'unlisted-extra-file',[Text.Encoding]::ASCII)
    [IO.File]::WriteAllText("$tmpRoot\stage\AstralParty_ModLoader\mods\DemoMod\DemoMod.json",'{"id":"DemoMod"}',[Text.Encoding]::ASCII)
    $sampleHash=(Get-FileHash -LiteralPath "$tmpRoot\stage\sample.dll" -Algorithm SHA256).Hash
    $modHash=(Get-FileHash -LiteralPath "$tmpRoot\stage\AstralParty_ModLoader\mods\DemoMod\DemoMod.json" -Algorithm SHA256).Hash
    $miniZip="$tmpRoot\pkg\cesium-loader-4.7.0.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory("$tmpRoot\stage",$miniZip)
    $zipHash=(Get-FileHash -LiteralPath $miniZip -Algorithm SHA256).Hash
    $manifest=[pscustomobject]@{
        name='cesium-loader-4.7.0.zip'
        version='4.7.0'
        url='https://example.invalid/cesium-loader-4.7.0.zip'
        mirrors=@('https://mirror.example.invalid/cesium-loader-4.7.0.zip')
        sha256=$zipHash
        files=@(
            [pscustomobject]@{source='sample.dll';target='Client\sample.dll';sha256=$sampleHash;optional=$false},
            [pscustomobject]@{source='AstralParty_ModLoader/mods/DemoMod/DemoMod.json';target='Client\AstralParty_ModLoader\mods\DemoMod\DemoMod.json';sha256=$modHash;optional=$true}
        )
    }
    $res=Resolve-UpstreamArchive $manifest "$tmpRoot\pkg" '' '' $false
    if($res.Path -ne $miniZip -or $res.IsTemporary){throw 'local cached archive not resolved'}
    $cases++
    $resDir=Resolve-UpstreamArchive $manifest "$tmpRoot\empty" "$tmpRoot\pkg" '' $false
    if($resDir.Path -ne $miniZip -or $resDir.IsTemporary){throw 'explicit directory loader zip not resolved'}
    $cases++
    Install-UpstreamFiles $res.Path $manifest "$tmpRoot\runtime" $true
    if(!(Test-Path -LiteralPath "$tmpRoot\runtime\Client\sample.dll") -or
       !(Test-Path -LiteralPath "$tmpRoot\runtime\Client\AstralParty_ModLoader\mods\DemoMod\DemoMod.json") -or
       (Test-Path -LiteralPath "$tmpRoot\runtime\Client\extra.dll")){
        throw 'upstream whitelist extraction mismatch'
    }
    $cases++
    [void][IO.Directory]::CreateDirectory("$tmpRoot\runtime_nohelpers")
    Install-UpstreamFiles $res.Path $manifest "$tmpRoot\runtime_nohelpers" $false
    if(!(Test-Path -LiteralPath "$tmpRoot\runtime_nohelpers\Client\sample.dll") -or
       (Test-Path -LiteralPath "$tmpRoot\runtime_nohelpers\Client\AstralParty_ModLoader\mods\DemoMod\DemoMod.json")){
        throw 'optional helper mods were not skipped'
    }
    $cases++
    [IO.File]::WriteAllText("$tmpRoot\pkg\HelperMods.txt","0`n",[Text.Encoding]::ASCII)
    if((Test-IncludeHelperMods "$tmpRoot\pkg" $false '') -ne $false){throw 'HelperMods.txt=0 ignored'}
    $cases++
    [IO.File]::WriteAllText("$tmpRoot\pkg\HelperMods.txt","1`n",[Text.Encoding]::ASCII)
    if((Test-IncludeHelperMods "$tmpRoot\pkg" $false '') -ne $true){throw 'HelperMods.txt=1 ignored'}
    $cases++
    if((Test-IncludeHelperMods "$tmpRoot\pkg" $true '') -ne $false){throw '-NoHelpers switch ignored'}
    $cases++
    if((Test-IncludeHelperMods "$tmpRoot\pkg" $false '0') -ne $false){throw 'AP_LITE_HELPER_MODS=0 ignored'}
    $cases++
    $badManifest=[pscustomobject]@{name='cesium-loader-4.7.0.zip';version='4.7.0';url='http://example.invalid/a.zip';mirrors=@();sha256=$zipHash;files=$manifest.files}
    $rejected=$false
    try { $null=Resolve-UpstreamArchive $badManifest "$tmpRoot\empty" '' '' $false } catch { $rejected=$true }
    if(!$rejected){throw 'non-https url accepted'}
    $cases++
    $badMirrorManifest=[pscustomobject]@{name='cesium-loader-4.7.0.zip';version='4.7.0';url='https://example.invalid/a.zip';mirrors=@('http://mirror.invalid/a.zip');sha256=$zipHash;files=$manifest.files}
    $rejected=$false
    try { $null=Resolve-UpstreamArchive $badMirrorManifest "$tmpRoot\empty" '' '' $false } catch { $rejected=$true }
    if(!$rejected){throw 'non-https mirror accepted'}
    $cases++
    $wrongHashManifest=[pscustomobject]@{name='cesium-loader-4.7.0.zip';version='4.7.0';url='https://example.invalid/a.zip';mirrors=@();sha256=$goodHash;files=$manifest.files}
    $rejected=$false
    try { $null=Resolve-UpstreamArchive $wrongHashManifest "$tmpRoot\pkg" '' '' $false } catch { $rejected=$true }
    if(!$rejected){throw 'mismatched local zip hash accepted'}
    $cases++
} finally {
    if(Test-Path -LiteralPath $tmpRoot){Remove-Item -LiteralPath $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue}
}
Write-Host "PASS $cases"
