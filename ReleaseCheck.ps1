[CmdletBinding()]
param([string]$RuntimeRoot)
$ErrorActionPreference='Stop'
# The public verification key is filled in by Publish.ps1 for each packaged build.
$publicKey='@RELEASE_PUBLIC_KEY@'
try {
    $manifest=[IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'Release.json'))
    $signature=[Convert]::FromBase64String([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Release.sig')))
    $rsa=[Security.Cryptography.RSACng]::new()
    try {
        $parameters=New-Object Security.Cryptography.RSAParameters
        $parameters.Modulus=[Convert]::FromBase64String($publicKey)
        $parameters.Exponent=[byte[]](1,0,1)
        $rsa.ImportParameters($parameters)
        if(!$rsa.VerifyData($manifest,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)){
            throw '发布清单签名无效'
        }
    } finally { $rsa.Dispose() }
    $record=[Text.Encoding]::UTF8.GetString($manifest) | ConvertFrom-Json
    foreach($item in $record.files){
        $path=Join-Path $PSScriptRoot $item.path
        if(!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.hash){
            throw "文件缺失或已改动 $($item.path)"
        }
        if($RuntimeRoot -and $item.installed){
            $copy=Join-Path $RuntimeRoot $item.installed
            if(!(Test-Path -LiteralPath $copy -PathType Leaf) -or (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $item.hash){
                throw "本地运行文件与发行版不符 $($item.installed)"
            }
        }
    }
} catch {
    throw "发布包完整性检查失败，已停止启动。$($_.Exception.Message)。请从 GitHub Releases 重新下载，核对 SHA-256 并解压到新目录。"
}
