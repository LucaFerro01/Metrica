<#
.SYNOPSIS
  Sottoscrizione webhook di Strava (push_subscriptions): crea, vedi, elimina (Windows PowerShell 5.1).

.DESCRIPTION
  Stessa interfaccia e stessi messaggi di scripts/strava-webhook.sh (REQ-010, REQ-027).

  Valori, in ordine di precedenza: variabile d'ambiente, poi user-secrets (letti dal file secrets.json del
  profilo, senza avviare dotnet). I segreti NON si passano mai come parametri e NON si stampano: nei messaggi
  compaiono mascherati (***), anche nel percorso dell'indirizzo di callback.

    Strava__ClientId, Strava__ClientSecret                     user-secrets di Metrica.Identity (o di Metrica.Ingestion)
    Strava__Webhook__VerifyToken, Strava__Webhook__PathSecret  user-secrets di Metrica.Ingestion
    METRICA_WEBHOOK_PUBLIC_URL                                 alternativa a -PublicUrl
    Strava__Webhook__SubscriptionId                            alternativa a -Id (delete)
    STRAVA_API_BASE_URL                                        alternativa a -ApiBaseUrl

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\strava-webhook.ps1 create -PublicUrl https://esempio.tunnel.invalid
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\strava-webhook.ps1 list
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\strava-webhook.ps1 delete [-Id 123]
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('create', 'list', 'delete')]
    [string]$Command,
    # Indirizzo pubblico del tunnel (https), che punta al gateway (porta 5080). Solo per create.
    [string]$PublicUrl,
    # Indirizzo dell'API di Strava (predefinito https://www.strava.com/api/v3): serve per provare lo script contro un finto.
    [string]$ApiBaseUrl,
    # Id della sottoscrizione da eliminare (senza: l'unica esistente).
    [string]$Id,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
$IngestionSecretsId = 'metrica-ingestion-7d3e9a41-5c2b-4f86-b1a0-2e8f6c94d357'
$IdentitySecretsId = 'metrica-identity-4b1f2c7e-6a0d-4d53-9a8e-3f5b1c2d7e90'
$DefaultApi = 'https://www.strava.com/api/v3'

function Stop-Script([string]$Message) {
    [Console]::Error.WriteLine("[errore] $Message")
    exit 1
}
function Write-Info([string]$Message) { Write-Host "[strava-webhook] $Message" }

if ($Help) { Get-Help $PSCommandPath -Full; exit 0 }
if (-not $Command) { Get-Help $PSCommandPath; exit 1 }

try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }

# --- user-secrets ----------------------------------------------------------------------------
function Get-SecretFromFile([string]$SecretsId, [string]$Key) {
    $base = $env:APPDATA
    if ([string]::IsNullOrEmpty($base)) { $base = Join-Path $HOME '.microsoft' }
    else { $base = Join-Path $base 'Microsoft' }
    $file = Join-Path (Join-Path (Join-Path $base 'UserSecrets') $SecretsId) 'secrets.json'
    if (-not (Test-Path -LiteralPath $file)) { return '' }
    try { $json = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json } catch { return '' }
    $prop = $json.PSObject.Properties[$Key]
    if ($null -eq $prop -or $null -eq $prop.Value) { return '' }
    return [string]$prop.Value
}

function Resolve-Value([string]$Variable, [string]$Key, [string[]]$SecretsIds) {
    $v = [Environment]::GetEnvironmentVariable($Variable)
    if (-not [string]::IsNullOrEmpty($v)) { return $v }
    foreach ($sid in $SecretsIds) {
        $v = Get-SecretFromFile $sid $Key
        if (-not [string]::IsNullOrEmpty($v)) { return $v }
    }
    return ''
}

if (-not $PublicUrl) { $PublicUrl = [Environment]::GetEnvironmentVariable('METRICA_WEBHOOK_PUBLIC_URL') }
if (-not $ApiBaseUrl) { $ApiBaseUrl = [Environment]::GetEnvironmentVariable('STRAVA_API_BASE_URL') }
if (-not $ApiBaseUrl) { $ApiBaseUrl = $DefaultApi }
if (-not $Id) { $Id = [Environment]::GetEnvironmentVariable('Strava__Webhook__SubscriptionId') }

$missing = New-Object System.Collections.Generic.List[string]
$ClientId = Resolve-Value 'Strava__ClientId' 'Strava:ClientId' @($IdentitySecretsId, $IngestionSecretsId)
$ClientSecret = Resolve-Value 'Strava__ClientSecret' 'Strava:ClientSecret' @($IdentitySecretsId, $IngestionSecretsId)
if (-not $ClientId) { $missing.Add('Strava:ClientId (variabile Strava__ClientId, o user-secrets di Metrica.Identity)') }
if (-not $ClientSecret) { $missing.Add('Strava:ClientSecret (variabile Strava__ClientSecret, o user-secrets di Metrica.Identity)') }

$VerifyToken = ''; $PathSecret = ''
if ($Command -eq 'create') {
    $VerifyToken = Resolve-Value 'Strava__Webhook__VerifyToken' 'Strava:Webhook:VerifyToken' @($IngestionSecretsId)
    $PathSecret = Resolve-Value 'Strava__Webhook__PathSecret' 'Strava:Webhook:PathSecret' @($IngestionSecretsId)
    if (-not $VerifyToken) { $missing.Add('Strava:Webhook:VerifyToken (variabile Strava__Webhook__VerifyToken, o user-secrets di Metrica.Ingestion)') }
    if (-not $PathSecret) { $missing.Add('Strava:Webhook:PathSecret (variabile Strava__Webhook__PathSecret, o user-secrets di Metrica.Ingestion)') }
    if (-not $PublicUrl) { $missing.Add('indirizzo pubblico del tunnel (-PublicUrl, o variabile METRICA_WEBHOOK_PUBLIC_URL)') }
}

if ($missing.Count -gt 0) {
    [Console]::Error.WriteLine('[errore] Mancano questi valori (nessun segreto viene mai stampato):')
    foreach ($m in $missing) { [Console]::Error.WriteLine("  - $m") }
    [Console]::Error.WriteLine("Vedi docs/getting-started.md, sezione 'Webhook di Strava'.")
    exit 1
}

if ($Command -eq 'create') {
    if ($PathSecret.Length -lt 32) { Stop-Script "Strava:Webhook:PathSecret e' troppo corto (servono almeno 32 caratteri; il valore non viene mostrato)." }
    if ($PathSecret -notmatch '^[A-Za-z0-9._~-]+$') { Stop-Script 'Strava:Webhook:PathSecret contiene caratteri non ammessi (solo A-Z a-z 0-9 - _ . ~; il valore non viene mostrato).' }
    if ($PublicUrl -notmatch '^https://') { Stop-Script "L'indirizzo pubblico deve iniziare con https:// (Strava non accetta altro)." }
    if ($PublicUrl -match '[?#]') { Stop-Script "L'indirizzo pubblico non deve contenere query o frammento." }
}
$ApiBaseUrl = $ApiBaseUrl.TrimEnd('/')
if ($ApiBaseUrl -notmatch '^https?://') { Stop-Script "L'indirizzo dell'API di Strava non e' valido: $ApiBaseUrl" }

# --- maschera ---------------------------------------------------------------------------------
function Hide-Secrets([string]$Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    foreach ($v in @($ClientSecret, $VerifyToken, $PathSecret)) {
        if (-not [string]::IsNullOrEmpty($v)) { $Text = $Text.Replace($v, '***') }
    }
    # Qualunque percorso /webhooks/strava/<segreto> viene mascherato comunque.
    return [regex]::Replace($Text, '(/webhooks/strava/)[^/"?\s\\]+', '$1***')
}

function ConvertTo-Form([System.Collections.IDictionary]$Fields) {
    return (($Fields.Keys | ForEach-Object { [uri]::EscapeDataString($_) + '=' + [uri]::EscapeDataString([string]$Fields[$_]) }) -join '&')
}

# Chiama l'API: restituisce @{ Code; Body }. I segreti viaggiano nel corpo (POST) o nella query (GET/DELETE, come
# richiede Strava), mai nei messaggi stampati.
function Invoke-Strava([string]$Method, [string]$Path, [hashtable]$Extra) {
    $fields = [ordered]@{ client_id = $ClientId; client_secret = $ClientSecret }
    if ($Extra) { foreach ($k in $Extra.Keys) { $fields[$k] = $Extra[$k] } }
    $form = ConvertTo-Form $fields
    $uri = "$ApiBaseUrl$Path"
    $params = @{ Method = $Method; UseBasicParsing = $true; TimeoutSec = 30 }
    if ($Method -eq 'POST') {
        $params.Uri = $uri
        $params.Body = $form
        $params.ContentType = 'application/x-www-form-urlencoded'
    } else {
        $params.Uri = "$uri`?$form"
    }
    try {
        $r = Invoke-WebRequest @params
        return @{ Code = [int]$r.StatusCode; Body = [string]$r.Content }
    } catch [System.Net.WebException] {
        $resp = $_.Exception.Response
        if ($null -eq $resp) {
            Stop-Script ("Impossibile raggiungere l'API di Strava all'indirizzo $ApiBaseUrl. " + (Hide-Secrets $_.Exception.Message))
        }
        $text = ''
        try { $text = (New-Object System.IO.StreamReader($resp.GetResponseStream())).ReadToEnd() } catch { }
        return @{ Code = [int]$resp.StatusCode; Body = $text }
    }
}

function Stop-Http([string]$Action, $Result) {
    [Console]::Error.WriteLine("[errore] ${Action}: Strava ha risposto HTTP $($Result.Code).")
    $b = Hide-Secrets $Result.Body
    if ($b) { if ($b.Length -gt 600) { $b = $b.Substring(0, 600) }; [Console]::Error.WriteLine("Risposta (segreti mascherati): $b") }
    switch ($Result.Code) {
        400 { [Console]::Error.WriteLine("Suggerimento: Strava verifica l'indirizzo con una GET prima di creare. Il tunnel deve puntare al gateway (porta 5080), ingestion deve essere avviato con Strava:Webhook:{PathSecret,VerifyToken} e 'create' non deve essere gia' stata eseguita (una sola sottoscrizione per app).") }
        { $_ -in 401, 403 } { [Console]::Error.WriteLine('Suggerimento: controlla Strava:ClientId e Strava:ClientSecret (i valori non vengono mostrati). Con 403 e errore Application/Status/Inactive l'app risulta inattiva: l'accesso alle API di Strava puo' essere riservato agli abbonati (verifica la pagina strava.com/settings/api).') }
        429 { [Console]::Error.WriteLine('Suggerimento: limite di richieste di Strava raggiunto, riprova piu'' tardi.') }
    }
    exit 1
}

function Get-FirstId([string]$Body) {
    $m = [regex]::Match($Body, '"id"\s*:\s*(\d+)')
    if ($m.Success) { return $m.Groups[1].Value } else { return '' }
}

switch ($Command) {
    'create' {
        $callback = "$($PublicUrl.TrimEnd('/'))/webhooks/strava/$PathSecret"
        Write-Info "Creo la sottoscrizione verso $($PublicUrl.TrimEnd('/'))/webhooks/strava/*** (API: $ApiBaseUrl)."
        $r = Invoke-Strava 'POST' '/push_subscriptions' @{ callback_url = $callback; verify_token = $VerifyToken }
        if ($r.Code -notin 200, 201) { Stop-Http 'Creazione non riuscita' $r }
        $newId = Get-FirstId $r.Body
        if (-not $newId) { Stop-Script "Strava ha risposto $($r.Code) ma senza un id di sottoscrizione riconoscibile." }
        Write-Info "Sottoscrizione creata: id $newId."
        Write-Info "Imposta Strava:Webhook:SubscriptionId = $newId (user-secrets di Metrica.Ingestion o variabile Strava__Webhook__SubscriptionId) e riavvia ingestion: senza l'id vero gli eventi vengono rifiutati (400)."
    }
    'list' {
        $r = Invoke-Strava 'GET' '/push_subscriptions' $null
        if ($r.Code -ne 200) { Stop-Http 'Elenco non riuscito' $r }
        $compact = ($r.Body -replace '\s', '')
        if ($compact -eq '' -or $compact -eq '[]') { Write-Info 'Nessuna sottoscrizione.' }
        else {
            Write-Info 'Sottoscrizioni (segreti mascherati):'
            Write-Host (Hide-Secrets $r.Body.Trim())
        }
    }
    'delete' {
        if (-not $Id) {
            $r = Invoke-Strava 'GET' '/push_subscriptions' $null
            if ($r.Code -ne 200) { Stop-Http 'Elenco non riuscito' $r }
            $count = [regex]::Matches($r.Body, '"id"').Count
            if ($count -eq 0) { Write-Info 'Nessuna sottoscrizione da eliminare.'; exit 0 }
            if ($count -gt 1) { Stop-Script "Ci sono $count sottoscrizioni: indica quale eliminare con -Id." }
            $Id = Get-FirstId $r.Body
        }
        if ($Id -notmatch '^\d+$') { Stop-Script "L'id della sottoscrizione deve essere un intero positivo." }
        $r = Invoke-Strava 'DELETE' "/push_subscriptions/$Id" $null
        if ($r.Code -eq 404) { Stop-Script "La sottoscrizione $Id non esiste (gia' eliminata?)." }
        if ($r.Code -notin 200, 204) { Stop-Http 'Eliminazione non riuscita' $r }
        Write-Info "Sottoscrizione $Id eliminata. Togli o aggiorna Strava:Webhook:SubscriptionId: il webhook di ingestion non ricevera' piu' eventi."
    }
}
