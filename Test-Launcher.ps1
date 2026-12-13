param([string]$source=$PSScriptRoot)
$ErrorActionPreference='Stop'
$errors=$null
foreach ($script in Get-ChildItem -LiteralPath $source -Filter '*.ps1'){
    $tree=[Management.Automation.Language.Parser]::ParseFile($script.FullName,[ref]$null,[ref]$errors)
    if($errors){ throw "$script $errors" }
    if($script.Name -ne 'Start.ps1'){continue}
    $funcs=$tree.FindAll({param($ast) $ast -is [Management.Automation.Language.FunctionDefinitionAst]},$true)
    foreach ($func in $funcs) {
        if($func.Name -in "Get-ActiveFirewallMask","Assert-ActiveFirewallProfiles"){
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
Write-Host "PASS $cases"
