#requires -Version 7.4
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference='Stop'
$file=Get-Item -LiteralPath $Exe
$keyPath=Join-Path $env:LOCALAPPDATA 'IKsCraftSyncLauncher\credentials\update-key.bin'
$key=[Security.Cryptography.ECDsa]::Create()
try {
    $n=0
    $key.ImportPkcs8PrivateKey([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyPath),$null,0),[ref]$n)
    $public=[Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo())
    if(![IO.File]::ReadAllText("$PSScriptRoot\Services\ReleaseCheck.cs").Contains($public)){throw 'Signing key mismatch'}
    $hash=(Get-FileHash -LiteralPath $file.FullName).Hash
    $message=[Text.Encoding]::UTF8.GetBytes("CraftSync/$($file.VersionInfo.ProductVersion)/$hash")
    $signature=$key.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256)
    if(!$key.VerifyData($message,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256)){throw 'Verification failed'}
    [IO.File]::WriteAllText($file.FullName+'.sig',[Convert]::ToBase64String($signature))
} finally { $key.Dispose() }
