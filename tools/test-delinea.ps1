<#
.SYNOPSIS
    Checks a vault login and lists the field names of one secret. Never shows a value.

.DESCRIPTION
    Two logins, chosen the way the app chooses:

      - Without -PlatformTokenUrl: the Secret Server login at <ServerUrl>/oauth2/token and the
        read at <ServerUrl>/api/v1/secrets/<id>.
      - With -PlatformTokenUrl: the Delinea Platform login (client credentials, scope
        xpmheadless, the client ID sent exactly as given) at that address, and the read at
        <ServerUrl>/api/v2/secrets/<id>.

    For the secret it prints each field's display name and slug, and whether the field holds
    a value. It never prints a field's value, a token, or a response body. A failure prints
    the HTTP status only.

    -PlanOnly prints the two requests it would send and sends nothing.

.EXAMPLE
    .\tools\test-delinea.ps1 -ServerUrl https://vault.example.test/SecretServer -GrantType client_credentials -SecretId 31

.EXAMPLE
    .\tools\test-delinea.ps1 -ServerUrl https://vault.example.test -PlatformTokenUrl https://platform.example.test/identity/api/oauth2/token/xpmplatform -SecretId 7001
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ServerUrl,
    # PlatformCutover: the Delinea Platform login. After the cutover this is the only login.
    [string]$PlatformTokenUrl,
    [string]$Username,
    [securestring]$Password,
    [string]$GrantType = "password",
    [int]$SecretId = 31,
    [switch]$PlanOnly
)

$ErrorActionPreference = "Stop"

function ConvertTo-PlainText {
    # Flatten a SecureString to plaintext only at the moment of use, then free the
    # unmanaged BSTR. The plaintext is never echoed.
    param([securestring]$Secure)
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
}

function Get-SafeHttpError {
    # Constitution line 42: never surface raw Delinea auth response bodies. Report the
    # HTTP status code and reason phrase only; never the raw error-response body. When
    # there is no HTTP response (DNS/TLS/connection failure) the exception message
    # carries no response body and is safe to show.
    param($ErrorRecord)
    $response = $ErrorRecord.Exception.Response
    if ($response -and $null -ne $response.StatusCode) {
        return "HTTP $([int]$response.StatusCode) $($response.StatusCode)"
    }
    return $ErrorRecord.Exception.Message
}

function Get-SecretFieldLine {
    # One line for one field of the secret: its display name, its slug, and whether it holds
    # a value. Never the value.
    param($Item)
    $name = if ($Item.PSObject.Properties['fieldName'] -and $Item.fieldName) { $Item.fieldName } else { '(none)' }
    $slug = if ($Item.PSObject.Properties['slug'] -and $Item.slug) { $Item.slug } else { '(none)' }
    $filled = if ($Item.PSObject.Properties['itemValue'] -and $Item.itemValue) { 'has a value' } else { 'empty' }
    return "     name: $name | slug: $slug | $filled"
}

$usePlatform = -not [string]::IsNullOrWhiteSpace($PlatformTokenUrl)
if ($usePlatform) {
    $platformUri = $null
    if (-not [uri]::TryCreate($PlatformTokenUrl.Trim(), [System.UriKind]::Absolute, [ref]$platformUri) -or $platformUri.Scheme -ne 'https') {
        throw "PlatformTokenUrl must be an absolute https address."
    }
    $tokenUrl = $PlatformTokenUrl.Trim()
    $secretUrl = "$($ServerUrl.TrimEnd('/'))/api/v2/secrets/$SecretId"
    $loginName = "Delinea Platform (client credentials, scope xpmheadless)"
} else {
    $tokenUrl = "$ServerUrl/oauth2/token"
    $secretUrl = "$ServerUrl/api/v1/secrets/$SecretId"
    $loginName = "Secret Server ($GrantType)"
}

Write-Host "`n--- Delinea REST Test ---" -ForegroundColor Cyan
Write-Host "Login:     $loginName"
Write-Host "Token at:  $tokenUrl"
Write-Host "Secret at: $secretUrl`n"

if ($PlanOnly) {
    Write-Host "[PLAN] POST $tokenUrl`n[PLAN] GET  $secretUrl`n[PLAN] Nothing was sent."
    return
}

if (-not $Username) { $Username = Read-Host "Username" }
if (-not $Password) { $Password = Read-Host "Password" -AsSecureString }

# Step 1: Get token
Write-Host "[1] Authenticating..." -NoNewline
try {
    $plainPassword = ConvertTo-PlainText $Password
    if ($usePlatform) {
        $body = @{
            grant_type    = "client_credentials"
            scope         = "xpmheadless"
            client_id     = $Username
            client_secret = $plainPassword
        }
    } elseif ($GrantType -eq "password") {
        $body = @{
            grant_type = "password"
            username   = $Username
            password   = $plainPassword
        }
    } else {
        $clientId = if ($Username -like "sdk-client-*") { $Username } else { "sdk-client-$Username" }
        $body = @{
            grant_type    = "client_credentials"
            client_id     = $clientId
            client_secret = $plainPassword
        }
    }
    $tokenResponse = Invoke-RestMethod -Uri $tokenUrl -Method POST -Body $body -ContentType "application/x-www-form-urlencoded" -ErrorAction Stop
    Write-Host " OK" -ForegroundColor Green
    Write-Host "   Token expires in $($tokenResponse.expires_in)s"
}
catch {
    Write-Host " FAILED" -ForegroundColor Red
    Write-Host "   $(Get-SafeHttpError $_)" -ForegroundColor Red
    exit 1
}
finally {
    $plainPassword = $null
    $body = $null
}

# Step 2: Fetch secret
Write-Host "[2] Fetching secret $SecretId..." -NoNewline
try {
    $headers = @{ Authorization = "Bearer $($tokenResponse.access_token)" }
    if ($usePlatform) { $headers['Accept'] = 'application/json' }
    $secret = Invoke-RestMethod -Uri $secretUrl -Headers $headers -ErrorAction Stop
    Write-Host " OK" -ForegroundColor Green
    Write-Host ""
    Write-Host "   Fields (names only; values are never shown):"
    foreach ($item in $secret.items) {
        Write-Host (Get-SecretFieldLine $item)
    }
}
catch {
    Write-Host " FAILED" -ForegroundColor Red
    Write-Host "   $(Get-SafeHttpError $_)" -ForegroundColor Red
    exit 1
}
finally {
    $secret = $null
    $tokenResponse = $null
}

Write-Host "`n--- All OK ---" -ForegroundColor Green
