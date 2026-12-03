# Signs executables and installers with Authenticode (signtool from the Windows SDK).
#
# The signing method is chosen by environment variables (set them from repository secrets):
#   Azure Artifact Signing (formerly Trusted Signing), recommended:
#     SIGNING_ENDPOINT          e.g. https://weu.codesigning.azure.net (the region of the account)
#     SIGNING_ACCOUNT           Artifact Signing account name
#     SIGNING_PROFILE           certificate profile name
#     AZURE_TENANT_ID, AZURE_CLIENT_ID, AZURE_CLIENT_SECRET
#                               app registration with the "Artifact Signing Certificate Profile Signer" role
#   Certificate file:
#     SIGNING_PFX_BASE64        the .pfx file in Base64
#     SIGNING_PFX_PASSWORD      its password
# Without either, the files stay unsigned and a warning is printed, unless SIGNING_REQUIRED is "true".
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Path,
    [string]$Description = 'LanMirror',
    [string]$DescriptionUrl = 'https://github.com/alexsys87/LanMirror',
    [string]$ArtifactSigningClientVersion = '1.0.151'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$files = @($Path | ForEach-Object { (Resolve-Path -LiteralPath $_).Path })
$useArtifactSigning = [bool]($env:SIGNING_ENDPOINT -and $env:SIGNING_ACCOUNT -and $env:SIGNING_PROFILE)
$usePfx = [bool]$env:SIGNING_PFX_BASE64
if (-not $useArtifactSigning -and -not $usePfx) {
    if ($env:SIGNING_REQUIRED -eq 'true') { throw 'SIGNING_REQUIRED is true, but no signing method is configured.' }
    Write-Warning "Code signing is not configured; left unsigned: $($files -join ', ')"
    return
}

function Find-SignTool {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem -LiteralPath $kits -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq 'x64' } |
        Sort-Object { $v = $null; if ([version]::TryParse($_.Directory.Parent.Name, [ref]$v)) { $v } else { [version]'0.0' } } -Descending |
        Select-Object -First 1
    if (-not $tool) { throw "signtool.exe (x64) was not found under $kits." }
    return $tool.FullName
}

$signTool = Find-SignTool
$work = Join-Path ([IO.Path]::GetTempPath()) "lanmirror-signing-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    if ($useArtifactSigning) {
        $package = Join-Path $work 'client.zip'
        $id = 'microsoft.artifactsigning.client'
        Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$ArtifactSigningClientVersion/$id.$ArtifactSigningClientVersion.nupkg" -OutFile $package
        Expand-Archive -LiteralPath $package -DestinationPath (Join-Path $work 'client')
        $dlib = Join-Path $work 'client/bin/x64/Azure.CodeSigning.Dlib.dll'
        if (-not (Test-Path -LiteralPath $dlib)) { throw 'The Artifact Signing client package has no x64 dlib.' }
        $metadata = Join-Path $work 'metadata.json'
        @{
            Endpoint = $env:SIGNING_ENDPOINT
            CodeSigningAccountName = $env:SIGNING_ACCOUNT
            CertificateProfileName = $env:SIGNING_PROFILE
            # Only the service principal from AZURE_* variables; never a browser or a cached login.
            ExcludeCredentials = @('ManagedIdentityCredential', 'WorkloadIdentityCredential', 'SharedTokenCacheCredential',
                'VisualStudioCredential', 'VisualStudioCodeCredential', 'AzureCliCredential', 'AzurePowerShellCredential',
                'AzureDeveloperCliCredential', 'InteractiveBrowserCredential')
        } | ConvertTo-Json | Set-Content -LiteralPath $metadata -Encoding utf8
        $signArgs = @('/fd', 'SHA256', '/tr', 'http://timestamp.acs.microsoft.com', '/td', 'SHA256', '/dlib', $dlib, '/dmdf', $metadata)
        $expectedThumbprint = $null
        Write-Host "Signing with Azure Artifact Signing ($env:SIGNING_ACCOUNT / $env:SIGNING_PROFILE)."
    } else {
        $pfx = Join-Path $work 'certificate.pfx'
        [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGNING_PFX_BASE64))
        $password = if ($env:SIGNING_PFX_PASSWORD) { $env:SIGNING_PFX_PASSWORD } else { '' }
        $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx, $password)
        $expectedThumbprint = $certificate.Thumbprint
        $certificate.Dispose()
        $signArgs = @('/fd', 'SHA256', '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256', '/f', $pfx)
        if ($password) { $signArgs += @('/p', $password) }
        Write-Host "Signing with the certificate file ($expectedThumbprint)."
    }

    foreach ($file in $files) {
        # The timestamp server is occasionally unavailable: retry a few times.
        $signed = $false
        for ($attempt = 1; $attempt -le 3 -and -not $signed; $attempt++) {
            & $signTool sign @signArgs /d $Description /du $DescriptionUrl $file
            if ($LASTEXITCODE -eq 0) { $signed = $true; break }
            Write-Warning "signtool failed with exit code $LASTEXITCODE (attempt $attempt of 3)."
            Start-Sleep -Seconds (10 * $attempt)
        }
        if (-not $signed) { throw "Could not sign $file." }

        $signature = Get-AuthenticodeSignature -LiteralPath $file
        if (-not $signature.SignerCertificate) { throw "$file has no signature after signing." }
        if (-not $signature.TimeStamperCertificate) { throw "$file is signed without a timestamp." }
        if ($expectedThumbprint) {
            # A certificate file may be self-signed (tests): the chain need not be trusted, the signer must match.
            if ($signature.SignerCertificate.Thumbprint -ne $expectedThumbprint) { throw "$file is signed by an unexpected certificate." }
        } elseif ($signature.Status -ne 'Valid') {
            throw "The signature of $file is not valid: $($signature.Status) $($signature.StatusMessage)"
        }
        Write-Host "Signed $file — $($signature.SignerCertificate.Subject) ($($signature.Status))"
    }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
