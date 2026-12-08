<#
.SYNOPSIS
    Signs files with the code signing certificate from SIGNING_CERT_PFX (Base64 of a PFX file) and SIGNING_CERT_PASSWORD:
    SHA-256 and a timestamp, so that the signature stays valid after the certificate expires.
#>
param([Parameter(Mandatory)][string[]]$Files)
$ErrorActionPreference = 'Stop'

$pfx = Join-Path $env:RUNNER_TEMP 'signing.pfx'
[IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGNING_CERT_PFX))
try {
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $signtool) { throw 'signtool.exe not found (Windows SDK).' }
    foreach ($file in $Files) {
        & $signtool.FullName sign /f $pfx /p $env:SIGNING_CERT_PASSWORD /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /d backdafuckup $file
        if ($LASTEXITCODE -ne 0) { throw "Signing $file failed ($LASTEXITCODE)." }
    }
}
finally {
    Remove-Item $pfx -Force
}
