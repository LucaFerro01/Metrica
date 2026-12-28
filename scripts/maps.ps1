<#
.SYNOPSIS
    Installa o aggiorna lo sfondo della mappa (Windows PowerShell 5.1 o superiore).

.DESCRIPTION
    Scarica nella cartella della mappa (quella che il gateway serve sotto /api/maps, DEC-007 e DEC-008):
      1. font e icone da protomaps/basemaps-assets, a un commit fissato;
      2. l'estratto PMTiles del riquadro indicato, con "pmtiles extract", dalla build giornaliera di Protomaps.
    L'estratto si scrive in un file temporaneo nella stessa cartella e poi si rinomina in basemap.pmtiles.
    Lo script non installa nulla (serve "pmtiles" nel PATH) e non cancella altro nella cartella: sovrascrive
    solo i file che installa. Su Linux, macOS o Git Bash usa scripts/maps.sh (stesse opzioni e stessi messaggi).

.PARAMETER Bbox
    Riquadro "minLon,minLat,maxLon,maxLat" in gradi decimali. Obbligatorio. Scegli un'area ampia (una regione):
    non un riquadro stretto attorno a casa.

.PARAMETER Directory
    Cartella di destinazione. Predefinita: %LOCALAPPDATA%\Metrica\maps (quella del gateway in Development).

.PARAMETER MaxZoom
    Zoom massimo dell'estratto, da 0 a 15. Predefinito: 14.

.PARAMETER BuildDate
    Data (AAAAMMGG) della build di Protomaps. Predefinita: ieri (UTC).

.PARAMETER DryRun
    Stampa i comandi senza eseguirli: non serve pmtiles, niente rete, nessun file creato.

.PARAMETER Help
    Mostra l'aiuto.
#>
[CmdletBinding()]
param(
    [string[]]$Bbox,
    [string]$Directory = '',
    [string]$MaxZoom = '14',
    [string]$BuildDate = '',
    [switch]$DryRun,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$AssetsCommit = '028c18f713baecad011301ff7a69acc39bcc2ae7'
$AssetsUrl    = "https://github.com/protomaps/basemaps-assets/archive/$AssetsCommit.tar.gz"
$BuildsUrl    = 'https://build.protomaps.com'
# I font chiesti dallo stile del web (@protomaps/basemaps).
$Fonts        = @('Noto Sans Regular', 'Noto Sans Medium', 'Noto Sans Italic', 'Noto Sans Devanagari Regular v1')
# Nel commit fissato, in questa cartella sono file veri solo gli intervalli elencati: gli altri sono collegamenti simbolici a
# Noto Sans Regular, che il tar di Windows non sa creare. Si estraggono per nome e il resto si copia da Noto Sans Regular.
$LinkedFont   = 'Noto Sans Devanagari Regular v1'
$LinkedOwn    = @('62720-62975.pbf', '62976-63231.pbf', '63232-63487.pbf', '63488-63743.pbf')
$LinkTarget   = 'Noto Sans Regular'
$Sprites      = @('light.json', 'light.png', 'light@2x.json', 'light@2x.png', 'dark.json', 'dark.png', 'dark@2x.json', 'dark@2x.png')
$Attempts     = 5
$RetrySeconds = 2

function Write-Info($msg) { Write-Host "[maps] $msg" }
function Stop-Script($msg) { throw $msg }

function Show-Help {
    @'
Uso: scripts\maps.ps1 -Bbox "minLon,minLat,maxLon,maxLat" [opzioni]

Installa o aggiorna lo sfondo della mappa: font, icone ed estratto PMTiles del riquadro indicato.
Scegli un'area ampia (una regione): non un riquadro stretto attorno a casa.

Opzioni:
  -Bbox <riquadro>      minLon,minLat,maxLon,maxLat in gradi decimali (obbligatorio)
  -Directory <cartella> destinazione (predefinita: quella del gateway in Development)
  -MaxZoom <0-15>       zoom massimo dell'estratto (predefinito 14)
  -BuildDate <AAAAMMGG> build di Protomaps (predefinita: ieri, UTC)
  -DryRun               stampa i comandi senza eseguirli (niente rete, nessun file)
  -Help                 mostra questo aiuto

Serve "pmtiles" nel PATH (non viene installato). Guida: docs\getting-started.md
'@ | Write-Host
}

function Get-Bbox {
    if ($null -eq $Bbox) { Stop-Script 'Manca il riquadro: -Bbox "minLon,minLat,maxLon,maxLat".' }
    $raw = $Bbox -join ','
    $bad = "Riquadro non valido ('$raw'): servono quattro numeri minLon,minLat,maxLon,maxLat con minLon<maxLon, minLat<maxLat, longitudini tra -180 e 180, latitudini tra -90 e 90."
    $parts = @($raw.Split(',') | ForEach-Object { $_.Trim() })
    if ($parts.Count -ne 4) { Stop-Script $bad }
    $n = @()
    foreach ($p in $parts) {
        if ($p -notmatch '^-?[0-9]{1,3}(\.[0-9]+)?\z') { Stop-Script $bad }
        $n += [double]::Parse($p, [System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ([math]::Abs($n[0]) -gt 180 -or [math]::Abs($n[2]) -gt 180 -or [math]::Abs($n[1]) -gt 90 -or [math]::Abs($n[3]) -gt 90 -or
        $n[0] -ge $n[2] -or $n[1] -ge $n[3]) { Stop-Script $bad }
    return ($parts -join ',')
}

function Get-MapsDirectory {
    $dir = $Directory
    if (-not $dir) {
        $data = [Environment]::GetFolderPath('LocalApplicationData')
        if (-not $data) { Stop-Script 'Cartella dei dati locali non trovata: indica -Directory.' }
        $dir = Join-Path $data 'Metrica\maps'
    }
    # Il gateway vuole un percorso assoluto; relativo vuol dire rispetto alla cartella corrente di PowerShell.
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($dir).TrimEnd('\', '/')
}

function Resolve-Tool([string]$Name, [string]$Hint) {
    $cmd = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $cmd) { Stop-Script "'$Name' non trovato nel PATH. $Hint" }
    return $cmd.Source
}

function Invoke-Tool([string]$Path, [string[]]$Arguments, [string]$Failure) {
    # I programmi scrivono l'avanzamento su stderr: non deve diventare un errore di PowerShell. Conta il codice di uscita.
    $ErrorActionPreference = 'Continue'
    & $Path @Arguments
    if ($LASTEXITCODE -ne 0) { Stop-Script "$Failure (codice $LASTEXITCODE)." }
}

function Install-Assets([string]$Dir, [string]$Curl, [string]$Tar) {
    $work = Join-Path ([System.IO.Path]::GetTempPath()) ("metrica-maps-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    try {
        Write-Info "Scarico font e icone (basemaps-assets $($AssetsCommit.Substring(0, 12)))..."
        Invoke-Tool $Curl @('-fL', '--proto', '=https', '--proto-redir', '=https', '--retry', '3', '-o', (Join-Path $work 'basemaps-assets.tar.gz'), $AssetsUrl) 'Download di font e icone non riuscito'
        # Dalla cartella di lavoro e con nomi relativi: vale per qualunque "tar" (quello di GNU legge "C:" come un host).
        Push-Location -LiteralPath $work
        try {
            Invoke-Tool $Tar @('-xzf', 'basemaps-assets.tar.gz', '--exclude', "*/fonts/$LinkedFont/*") 'Estrazione di font e icone non riuscita'
            $members = @($LinkedOwn | ForEach-Object { "basemaps-assets-$AssetsCommit/fonts/$LinkedFont/$_" })
            Invoke-Tool $Tar (@('-xzf', 'basemaps-assets.tar.gz') + $members) 'Estrazione di font e icone non riuscita'
        }
        finally { Pop-Location }

        $src = Join-Path $work "basemaps-assets-$AssetsCommit"
        # Prima si controlla che ci sia tutto, poi si copia.
        $needed = @($Fonts | Where-Object { $_ -ne $LinkedFont } | ForEach-Object { "fonts\$_\0-255.pbf" }) +
            @($LinkedOwn | ForEach-Object { "fonts\$LinkedFont\$_" }) + @($Sprites | ForEach-Object { "sprites\v4\$_" })
        foreach ($f in $needed) {
            if (-not (Test-Path -LiteralPath (Join-Path $src $f) -PathType Leaf)) { Stop-Script "Nell'archivio di font e icone manca '$f'." }
        }
        try {
            foreach ($font in $Fonts) {
                $to = Join-Path $Dir "fonts\$font"
                New-Item -ItemType Directory -Force -Path $to | Out-Null
                # Per la cartella dei collegamenti: prima tutto Noto Sans Regular, poi sopra i suoi file veri.
                $sources = @($font)
                if ($font -eq $LinkedFont) { $sources = @($LinkTarget, $font) }
                foreach ($source in $sources) {
                    Get-ChildItem -LiteralPath (Join-Path $src "fonts\$source") -Filter '*.pbf' |
                        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $to -Force }
                }
            }
            $license = Join-Path $src 'fonts\OFL.txt'
            if (Test-Path -LiteralPath $license) { Copy-Item -LiteralPath $license -Destination (Join-Path $Dir 'fonts') -Force }
            $to = Join-Path $Dir 'sprites\v4'
            New-Item -ItemType Directory -Force -Path $to | Out-Null
            foreach ($s in $Sprites) { Copy-Item -LiteralPath (Join-Path $src "sprites\v4\$s") -Destination $to -Force }
        } catch {
            Stop-Script "Copia di font e icone in $Dir non riuscita: $($_.Exception.Message)"
        }
    } finally {
        # Solo la cartella temporanea creata qui sopra.
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Install-Extract([string]$Dir, [string]$Pmtiles, [string]$Url, [string]$Box, [int]$Zoom) {
    # Nome che inizia con "." (il gateway non lo serve) e nella stessa cartella (la rinomina non copia).
    $partial = Join-Path $Dir ".basemap-$PID.partial.pmtiles"
    $target = Join-Path $Dir 'basemap.pmtiles'
    $extracted = $false
    try {
        Write-Info 'Estraggo il riquadro (può richiedere molto tempo)...'
        Invoke-Tool $Pmtiles @('extract', $Url, $partial, "--bbox=$Box", "--maxzoom=$Zoom") "pmtiles extract non riuscito (la build potrebbe non esistere: prova -BuildDate con una data di maps.protomaps.com/builds)"
        if (-not (Test-Path -LiteralPath $partial -PathType Leaf) -or (Get-Item -LiteralPath $partial -Force).Length -eq 0) {
            Stop-Script 'pmtiles extract non ha prodotto il file.'
        }
        $extracted = $true
    } finally {
        if (-not $extracted) { Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue }
    }

    for ($i = 1; $i -le $Attempts; $i++) {
        try {
            if (Test-Path -LiteralPath $target) { [System.IO.File]::Replace($partial, $target, [NullString]::Value) }
            else { [System.IO.File]::Move($partial, $target) }
            return
        } catch {
            if ($i -lt $Attempts) {
                Write-Info "Non riesco a sostituire basemap.pmtiles (tentativo $i di $Attempts): riprovo..."
                Start-Sleep -Seconds $RetrySeconds
            }
        }
    }
    Stop-Script ("Non riesco a sostituire $target dopo $Attempts tentativi: forse è in uso (il gateway lo sta leggendo) o non è scrivibile. " +
        "Chiudi le mappe aperte o ferma il gateway e rinomina a mano $partial in basemap.pmtiles.")
}

try {
    if ($Help) { Show-Help; exit 0 }

    $box = Get-Bbox
    if ($MaxZoom -notmatch '^([0-9]|1[0-5])\z') { Stop-Script "Zoom massimo non valido ('$MaxZoom'): un intero da 0 a 15." }
    $zoom = [int]$MaxZoom
    if (-not $BuildDate) { $BuildDate = [DateTime]::UtcNow.AddDays(-1).ToString('yyyyMMdd', [System.Globalization.CultureInfo]::InvariantCulture) }
    $parsed = [DateTime]::MinValue
    if (-not [DateTime]::TryParseExact($BuildDate, 'yyyyMMdd', [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$parsed)) {
        Stop-Script "Data della build non valida ('$BuildDate'): formato AAAAMMGG."
    }
    $dir = Get-MapsDirectory
    $url = "$BuildsUrl/$BuildDate.pmtiles"

    if ($DryRun) {
        $shown = $dir.Replace('\', '/')
        Write-Info 'Dry run: nessun comando eseguito, niente rete, nessun file creato.'
        Write-Info "Cartella: $shown"
        Write-Info "Comandi (<tmp> = cartella temporanea):"
        Write-Host "  curl -fL --proto =https --proto-redir =https --retry 3 -o `"<tmp>/basemaps-assets.tar.gz`" `"$AssetsUrl`""
        Write-Host "  cd `"<tmp>`" && tar -xzf basemaps-assets.tar.gz --exclude `"*/fonts/$LinkedFont/*`""
        $members = @($LinkedOwn | ForEach-Object { "`"basemaps-assets-$AssetsCommit/fonts/$LinkedFont/$_`"" }) -join ' '
        Write-Host "  cd `"<tmp>`" && tar -xzf basemaps-assets.tar.gz $members"
        foreach ($font in $Fonts) {
            if ($font -eq $LinkedFont) { Write-Host "  copia `"<tmp>/basemaps-assets-$AssetsCommit/fonts/$LinkTarget/*.pbf`" in `"$shown/fonts/$font/`"" }
            Write-Host "  copia `"<tmp>/basemaps-assets-$AssetsCommit/fonts/$font/*.pbf`" in `"$shown/fonts/$font/`""
        }
        Write-Host "  copia `"<tmp>/basemaps-assets-$AssetsCommit/fonts/OFL.txt`" in `"$shown/fonts/`""
        Write-Host "  copia `"<tmp>/basemaps-assets-$AssetsCommit/sprites/v4/{light,dark}[@2x].{json,png}`" in `"$shown/sprites/v4/`""
        Write-Host "  pmtiles extract `"$url`" `"$shown/.basemap-<pid>.partial.pmtiles`" `"--bbox=$box`" --maxzoom=$zoom"
        Write-Host "  rinomina `"$shown/.basemap-<pid>.partial.pmtiles`" in `"$shown/basemap.pmtiles`""
        exit 0
    }

    # Tutti i programmi si controllano prima di scaricare o creare qualcosa.
    $pmtiles = Resolve-Tool 'pmtiles' 'Installalo da https://github.com/protomaps/go-pmtiles/releases (vedi docs/getting-started.md), riapri il terminale e riprova.'
    $curl = Resolve-Tool 'curl' 'Serve curl (incluso in Windows 10 e successivi).'
    $tar = Resolve-Tool 'tar' 'Serve tar (incluso in Windows 10 e successivi).'

    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Install-Assets $dir $curl $tar
    Install-Extract $dir $pmtiles $url $box $zoom

    Write-Info "Fatto: sfondo installato in $dir (build $BuildDate, zoom massimo $zoom)."
    Write-Info 'Se la cartella non è quella predefinita, avvia il gateway con Gateway__Maps__Directory impostata a quel percorso.'
    Write-Info 'Dati della mappa: © OpenStreetMap contributors (ODbL), Protomaps.'
    exit 0
}
catch {
    Write-Host "[errore] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
