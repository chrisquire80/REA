# Script per generare il pacchetto portatile NOREA Suite per un altro PC
param(
    [switch]$SelfContained = $false
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$outDir = Join-Path $root "norea_portable"
$zipPath = Join-Path $root "NOREA_Suite_Portable.zip"

Write-Host "=== Generazione Pacchetto Portatile NOREA Suite ===" -ForegroundColor Cyan

if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
New-Item -ItemType Directory -Path $outDir | Out-Null

$projects = @(
    "NotepadREA\NotepadREA.csproj",
    "NoreaLauncher\NoreaLauncher.csproj",
    "NoreaCli\NoreaCli.csproj",
    "WinSCPREA\WinSCPREA.csproj",
    "EverythingREA\EverythingREA.csproj",
    "EverythingREA.DocWorker\EverythingREA.DocWorker.csproj",
    "TriliumREA\TriliumREA.csproj",
    "FilesREA\FilesREA.csproj",
    "SettleREA\SettleREA.csproj",
    "SlackREA\SlackREA.csproj"
)
if ($SelfContained) {
    Write-Host "[1/3] Compilazione Self-Contained (Zero Dipendenze)..." -ForegroundColor Yellow
    foreach ($proj in $projects) {
        dotnet publish (Join-Path $root $proj) -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:DebugType=none -o "$outDir"
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish fallito per $proj (exit $LASTEXITCODE)" }
    }
} else {
    Write-Host "[1/3] Compilazione Portatile ad alte prestazioni..." -ForegroundColor Yellow
    foreach ($proj in $projects) {
        dotnet publish (Join-Path $root $proj) -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o "$outDir"
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish fallito per $proj (exit $LASTEXITCODE)" }
    }
}
if (Test-Path "$outDir\NoreaCli.exe") { Copy-Item "$outDir\NoreaCli.exe" "$outDir\norea.exe" -Force }
Set-Content -Path "$outDir\norea.cmd" -Value "@echo off`r`n`"%~dp0norea.exe`" %*" -Encoding ASCII

Write-Host "[2/3] Copia script di utilità e documentazione..." -ForegroundColor Yellow
Copy-Item "$root\installa_associazioni.ps1" -Destination "$outDir\" -Force -ErrorAction SilentlyContinue
Copy-Item "$root\installa_suite.ps1" -Destination "$outDir\" -Force -ErrorAction SilentlyContinue
Copy-Item "$root\rimuovi_associazioni.ps1" -Destination "$outDir\" -Force -ErrorAction SilentlyContinue
Copy-Item "$root\LICENSE" -Destination "$outDir\" -Force
Copy-Item "$root\THIRD_PARTY_NOTICES.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_WINSCP_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_EVERYTHING_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_TRILIUM_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_FILES_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_SETTLE_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\ANALISI_SLACK_REA.md" -Destination "$outDir\" -Force
Copy-Item "$root\norea_catalog.json" -Destination "$outDir\" -Force
Copy-Item "$root\CHANGELOG.md" -Destination "$outDir\" -Force -ErrorAction SilentlyContinue
Copy-Item "$root\docs\TELEMETRIA.md" -Destination "$outDir\" -Force -ErrorAction SilentlyContinue

$readmeContent = @"
==================================================
           NOREA Suite v3.2.0 — Versione Portatile
==================================================

COME USARE LA SUITE SU QUESTO PC:

1. Avvio immediato:
   - Fai doppio clic su "NoreaLauncher.exe" per aprire il launcher della suite.
     (Il Dock flottante "NOREA Dock" e' opzionale e disattivato di default.)
   - Oppure apri direttamente "NotepadREA.exe" per l'editor.
   - Apri "WinSCPREA.exe" per il client SFTP a due pannelli.
   - Apri "EverythingREA.exe" per la ricerca istantanea di file e cartelle.
   - Apri "TriliumREA.exe" per la knowledge base gerarchica con note collegate e diario.
   - Apri "FilesREA.exe" per il file manager multi-tab, doppio pannello, tag, DirectLook (Spazio),
     navigazione ZIP virtuale sicura, rinomina massiva (Ctrl+Shift+R), duplicati (Ctrl+Shift+D)
     e Undo (Ctrl+Z) con verifica SHA-256.
   - Apri "SettleREA.exe" per le note .md locali con Tabelle/Kanban auto-generate e Git checkpoints.
   - Apri "SlackREA.exe" per la messaggistica workspace local-first (con bridge Slack opzionale DPAPI).
   - Dal terminale, "norea search", "norea notes", "norea files" (inclusi "zip-ls" e "duplicates"),
     "norea settle" e "norea slack" usano i motori nativi.

2. Requisiti:
   - Windows 10 o Windows 11 (x64).
   - Se usi la versione leggera, e non hai .NET 10 Desktop Runtime,
     Windows ti proporra' automaticamente di scaricarlo in 30 secondi.

3. Installazione per l'utente, senza amministratore:
   - Esegui "installa_suite.ps1" per copiare la suite in %LocalAppData%\Programs\NOREA
     e creare il collegamento nel menu Start.

4. Associazioni file opzionali:
   - Se desideri aprire automaticamente file .txt, .cs, .py, .json, .log con NotepadREA,
     fai clic destro su "installa_associazioni.ps1" ed esegui con PowerShell.

Non richiede privilegi di amministratore per funzionare!
"@
Set-Content -Path (Join-Path $outDir "LEGGIMI_PORTATILE.txt") -Value $readmeContent -Encoding UTF8

# Senza i segreti di firma questa chiamata esce subito.
. (Join-Path $root "firma_authenticode.ps1")
$executables = @(Get-ChildItem -LiteralPath $outDir -Filter *.exe -File | ForEach-Object { $_.FullName })
Invoke-NoreaAuthenticode -Files $executables

Write-Host "[3/3] Compressione in archivio ZIP..." -ForegroundColor Yellow
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path "$outDir\*" -DestinationPath $zipPath -Force

$zipItem = Get-Item $zipPath
$sizeMb = [Math]::Round($zipItem.Length / 1MB, 2)
Write-Host "Pacchetto creato con successo!" -ForegroundColor Green
Write-Host "Percorso ZIP: $zipPath ($sizeMb MB)" -ForegroundColor Cyan
Write-Host "Cartella:     $outDir" -ForegroundColor Cyan

# Manifest winget (e MSIX solo se il workflow di release non passa -SkipMsix).
& (Join-Path $root "crea_installer.ps1") -PortableDir $outDir -ZipPath $zipPath -SkipMsix
