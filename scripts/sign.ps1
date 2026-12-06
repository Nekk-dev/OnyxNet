<#
.SYNOPSIS
  Signs ONYXNET binaries with a code-signing certificate. Does nothing unless a certificate is supplied.

.DESCRIPTION
  ONYXNET is NOT signed by default: a code-signing certificate has to be bought from a certificate authority and belongs to
  its owner. Without a signature Windows SmartScreen shows "Windows protected your PC" on first start.

  Provide the certificate through the environment (never commit it):
    ONYXNET_SIGN_PFX_BASE64    the .pfx file, base64 encoded
    ONYXNET_SIGN_PFX_PASSWORD  its password
  Optional: ONYXNET_SIGN_TIMESTAMP (default http://timestamp.digicert.com)

.EXAMPLE
  pwsh scripts/sign.ps1 -Path publish-standalone\OnyxNet.exe, installer-output\OnyxNet-Setup-1.0.0.exe
#>
param([Parameter(Mandatory = $true)][string[]]$Path)

if ([string]::IsNullOrWhiteSpace($env:ONYXNET_SIGN_PFX_BASE64)) {
    Write-Host "No signing certificate supplied (ONYXNET_SIGN_PFX_BASE64 is empty). Leaving files unsigned."
    exit 0
}

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { Write-Error "signtool.exe was not found. Install the Windows SDK."; exit 1 }

$pfx = Join-Path ([IO.Path]::GetTempPath()) ("onyxnet-sign-" + [guid]::NewGuid().ToString("N") + ".pfx")
try {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:ONYXNET_SIGN_PFX_BASE64))
    $ts = if ($env:ONYXNET_SIGN_TIMESTAMP) { $env:ONYXNET_SIGN_TIMESTAMP } else { "http://timestamp.digicert.com" }
    foreach ($p in $Path) {
        & $signtool.FullName sign /fd SHA256 /f $pfx /p $env:ONYXNET_SIGN_PFX_PASSWORD /tr $ts /td SHA256 /d "ONYXNET" $p
        if ($LASTEXITCODE -ne 0) { Write-Error "Signing failed for $p"; exit 1 }
        & $signtool.FullName verify /pa $p
        if ($LASTEXITCODE -ne 0) { Write-Error "Signature check failed for $p"; exit 1 }
        Write-Host "Signed: $p"
    }
}
finally { if (Test-Path $pfx) { Remove-Item $pfx -Force } }
