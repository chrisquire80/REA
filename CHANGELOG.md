# Changelog

Generato dai messaggi di commit fra i tag `v*`. Se esiste `docs/release-notes/<tag>.md`, quella sezione usa quel testo. Il workflow di release aggiorna questo file e usa la sezione del tag come note della release.

## v3.2.0

- Suite unificata alla versione stabile **3.2.0** (C# 14 / .NET 10 LTS, `NoreaDesign 3.0`, 8 app GUI + `NoreaCli`/MCP).
- Nuova applicazione clean-room **`SlackREA`** (`SlackREA.Core` a zero dipendenze NuGet + GUI `NoreaDesign 3.0`, ~64 MB RAM, zero Electron):
  - **Local-first**: archivio JSON atomico (`.tmp` + `File.Replace` con `.bak`), canali pubblici (`#`), privati, DM (`@`), thread, reazioni, pin, allegati, presenza, export Markdown e ricerca (`in:#`, `from:@`, `has:pin`, `has:attachment`, `has:thread`, `!esclusione`).
  - **Connettore opzionale Slack Webhook & Web API**: cifratura locale dei token Bot (`xoxb-...`) e URL Incoming Webhook tramite **Windows DPAPI** (`crypt32.dll`, zero segreti in chiaro su disco, mascheramento UI), validazione HTTPS `hooks.slack.com/services/...`, `auth.test`, `conversations.list`, `conversations.history`, `chat.postMessage` (`thread_ts`) e merge deduplicato per `RemoteTs`.
  - **Analisi statica PE** di `Slack_Installer.exe` (`Store Installer v22609.1501.4.0`, PE32 x86 `.NET Framework 4.7.2`, Authenticode Microsoft `Valid`, marcatori `MSStoreTag001`/`MSStoreDynTag001`) documentata in `ANALISI_SLACK_REA.md`.
- **CLI & MCP sicuri**: `norea slack` (`channels`, `create-channel`, `read`, `post`, `search`, `export` con blocco di `delete`/`rm`/`remove`) e 4 tool MCP (`norea_slack_list_channels`, `norea_slack_read_messages`, `norea_slack_post_message`, `norea_slack_search`).
- **CI & Test**: `199/199` test xUnit superati su `windows-latest`; `SlackREA.exe` incluso in `NOREA_Suite_Portable.zip` e `NOREA_Suite_unsigned.msix`.
- Nota firma: il pacchetto MSIX resta esplicitamente non firmato (`NOREA_Suite_unsigned.msix`) in assenza di certificato Authenticode.

## v3.1.0

- Suite unificata alla versione stabile **3.1.0** (C# 14 / .NET 10 LTS) con `NoreaDesign 3.0`, senza modifiche al formato dati, alle impostazioni utente o alla taskbar di Windows.
- **FilesREA 3.1**:
  - Caricamento asincrono progressivo con `VirtualMode` e stato esplicito (`Partial`, `Completed`, `Cancelled`, `Error`).
  - Filtro asincrono con debounce e aggiornamento O(1) della griglia (~31 ms mediana su 100.000 file sintetici).
  - **DirectLook (`Spazio`)**: anteprima rapida di testo, codice, immagini (via `MemoryStream`, zero lock su disco) e contenuti ZIP virtuali.
  - **Navigazione ZIP virtuale sicura**: esplorazione diretta come cartelle, estrazione singolo elemento e protezioni contro path traversal, symlink Unix (`0xA000`), junction/symlink NTFS e limiti anti zip-bomb.
  - **Rinomina massiva (`Ctrl+Shift+R`)**, **Ricerca duplicati 3-stage (`Ctrl+Shift+D`)** con conferma esplicita e preservazione garantita di almeno una copia, e **Undo (`Ctrl+Z`)** con verifica live del contenuto tramite **SHA-256** sia sul file target sia sulla copia superstite (anche a parità di dimensione e data di modifica).
- **NoreaLauncher 3.1**:
  - **NOREA Dock** flottante opzionale (**disattivato di default**, `ShowFloatingDock=false`), zero modifica della taskbar di Windows; attivabile da *Impostazioni* o Command Palette.
- **NoreaCli**:
  - Nuovi comandi `norea files zip-ls` e `norea files duplicates`.
- **Affidabilità & Stabilità**:
  - **NotepadREA**: risolta la race condition in `GitGutter.UpdateGutterAsync` con guardie strict sul thread UI/STA e cancellazione prima del `Dispose` (150 cicli stress in repo Git reale senza crash nativi Scintilla).
  - **EverythingREA**: test di digitazione rapida e reindicizzazione reso deterministico con gate di sincronizzazione `ManualResetEventSlim` e arresto esplicito del debounce contro risultati obsoleti.
  - **CI & Test**: `194/194` test xUnit superati su `windows-latest` con serializzazione delle suite pesanti (`HeavyUiAndIo`), copertura **63.7%** linee / **42.9%** rami, `PSScriptAnalyzer` con **0 errori**, `pytest` e benchmark verdi.
- Nota firma: il pacchetto MSIX resta esplicitamente non firmato (`NOREA_Suite_unsigned.msix`) in assenza di certificato Authenticode.

## v3.0.0

- Suite unificata alla versione stabile **3.0.0** (C# 14 / .NET 10 LTS) con adozione definitiva di **WinForms modernizzato (`NoreaDesign 3.0`)** su tutte e 7 le applicazioni (`NoreaLauncher`, `FilesREA`, `TriliumREA`, `EverythingREA`, `SettleREA`, `WinSCPREA`, `NotepadREA`) più `NoreaCli` / server MCP.
- Componenti condivisi `NoreaDesign 3.0`: cornice Windows 11 (`NoreaFluentChrome`), tema chiaro/scuro e nuovo tema **Alto contrasto** WCAG AAA, scrollbar scure, scaling DPI 100/150/200% e navigazione completa da tastiera.
- Migrazione sicura impostazioni `2.6.4 → 3.0.0`: le configurazioni esistenti con `IncludePreReleases=true` (senza `SettingsSchemaVersion`) vengono migrate automaticamente a `IncludePreReleases=false` (`SettingsSchemaVersion = 2`) e richiedono ora **consenso esplicito** (`IncludePreReleasesExplicitOptIn`) tramite la nuova casella nelle *Impostazioni → Aggiornamenti cloud*. Anche `release.yml` gestisce automaticamente tag prerelease (`prerelease: true`, `make_latest: false`).
- Ottimizzazioni di avvio e RAM senza compromessi su funzionalità o sicurezza: `FilesREA` (doppio pannello lazy, più veloce di `2.6.4` anche su 1.000 file), `NotepadREA` (terminale Scintilla lazy e cache icone toolbar, p95 ridotto da 1.067 ms a 621 ms), `NoreaLauncher` (impostazioni e guida rapida lazy, snapshot processi OS singolo).
- Affidabilità e hardening:
  - **EverythingREA**: `ListView` virtualizzata, annullamento cooperativo della ricerca, protezione contro risultati obsoleti (*stale-result*), benchmark su 100.000 file sintetici.
  - **WinSCPREA**: coda trasferimenti annullabile con staging `.part` univoco e rinomina remota **no-overwrite** esplicita (`SSH_FXP_RENAME`, `isPosix: false`) anche in caso di race TOCTOU fra `Exists` e `RenameFile`.
  - **NotepadREA**: barra laterale *Esplora file*, dialoghi Fluent (*Preferenze*), `Scintilla` + `Lexilla` con cancellazione alla chiusura e marshaling thread-safe verificato con stress test asincrono.
  - **CI & Test**: `174/174` test xUnit superati su `windows-latest` con serializzazione delle suite che condividono variabili d'ambiente e `paramiko` installato automaticamente per i test SFTP isolati.
- Nota firma: il pacchetto MSIX resta esplicitamente non firmato (`NOREA_Suite_unsigned.msix`) in assenza di certificato Authenticode.

## v2.6.4

- NoreaLauncher: introdotto **commit point esplicito** nella disinstallazione (`InstallService.UninstallAppAsync`). Se la pulizia finale della cartella temporanea fallisce dopo il salvataggio del manifest, l'app non ripristina mai una cartella parzialmente svuotata ma mantiene `manifest.json` coerente e segnala il residuo da rimuovere.
- Rollback locale interrotto (`InstallService.RollbackApp`): se il salvataggio di `manifest.json` fallisce dopo il ripristino dei file, lo snapshot corrente viene automaticamente ripristinato; se fallisce anche questo contro-ripristino, la directory `.rb_swap_*` viene conservata con `recovery-info.txt` e percorso esplicito nel messaggio di errore.
- Aggiunti 3 nuovi test xUnit simulati (disinstallazione post-commit, rollback interrotto con ripristino stato corrente e rollback con doppio fallimento e snapshot di recupero conservato).
- Nota firma: il pacchetto MSIX resta esplicitamente non firmato (`NOREA_Suite_unsigned.msix`) in assenza di certificato Authenticode.

## v2.6.3

- NoreaLauncher: installazione e disinstallazione transazionali. Rimosse le eccezioni silenziose su copia DLL/`runtimes`, rimozione cartella e salvataggio di `manifest.json`. La disinstallazione sposta prima la cartella in staging atomico e ripristina integralmente tutti i file se l'operazione viene interrotta.
- Rollback locale completo: ripristina eseguibile, tutte le DLL e la cartella `runtimes` dallo snapshot `.rollback_prev`, aggiornando correttamente versione e SHA-256 nel `manifest.json` (con fallback retrocompatibile per le installazioni con solo `.prev`).
- Aggiornamento cloud e differito: se fallisce anche il rollback, i backup in `backup\` vengono conservati con `rollback-manifest.txt`, la pulizia `--cleanup-update` li rispetta e l'esito viene salvato in `deferred-update-status.json` per essere mostrato all'utente al riavvio (con pulsante *Apri backup*).
- Nuove applicazioni native integrate nella suite, nel launcher e in CLI/MCP: **TriliumREA** (v1.0.0), **FilesREA** (v1.0.0) e **SettleREA** (v1.0.0).
- Verifica reale dell'aggiornamento da `v2.6.2` a `v2.6.3` in cartella isolata completata con successo.
- Nota firma: il pacchetto MSIX resta esplicitamente non firmato (`NOREA_Suite_unsigned.msix`) finché non viene configurato un certificato Authenticode o Azure Artifact Signing nei segreti GitHub.

## v2.6.2

- NoreaLauncher: verifica SHA-256 prima della sostituzione locale dell'eseguibile, mantenendo la versione precedente in `.prev`.
- Il rollback locale sostituisce il binario senza rimuovere prima l'eseguibile corrente; il manifest viene salvato con staging atomico.
- Test Windows per installazione/rollback, temporaneo preesistente e file in uso. Il protocollo di aggiornamento cloud non cambia. Il rollback non è transazionale per DLL e associazioni.

## v2.6.1

- EverythingREA: la ricerca copia l'indice sotto lock e non dereferenzia più campi nulli. Dopo la ricostruzione un watcher poteva passare un elemento nullo a CompileQuery e chiudere l'app con NullReferenceException.
- NoreaLauncher: il repository salvato `ChristianRobecchi/REA` (vecchio default del client aggiornamenti, HTTP 404) viene corretto in `chrisquire80/REA`. Se il repository configurato risponde ancora 404, la barra degli aggiornamenti lo segnala invece di lasciare solo un avviso nel log.

## v2.6.0

- Versione di suite 2.6.0: firma Authenticode opzionale, note di rilascio generate dai tag, installer per utente, MSIX e manifest winget, benchmark di EverythingREA, telemetria con opt-out e test della logica delle finestre.

## v2.5.0

- feat: add EverythingREA instant file search engine and launcher integration

## v2.4.1

- fix(launcher): exclude library/core projects from sidebar and fix scrolled usage guide text rendering

## v2.4.0

- test: add xUnit coverage for WinSCPREA.Core and WinScpAgentCli
- feat: add WinSCPREA SFTP client, NoreaDesign system, and CLI/agent harness
- fix(launcher): exclude benchmark tools from catalog and clean test conflicts

## v2.3.0

- feat: add NOREA.Benchmarks project, release attestations verification, and 51 unit tests
- fix(cli): prevent test runners from overwriting norea.exe in local user path
- Agent Host changes for agents/progetto-analisi (#1)
- Agent Host changes for agents/progetto-analisi
- fix: exclude cli/mcp tools (norea, noreacli) from user app catalog
- feat: add NoreaCli universal command line and native MCP server for Claude Code & Antigravity

## v2.2.0

- feat: add modern dark update notification flyout in ArtCraft style
- fix: display dynamic launcher version v2.2.0 in title bar and settings
- fix: bump suite version to v2.2.0 and dynamically resolve app version from binary metadata
- feat: add embedded powershell terminal, git gutter diff, hex viewer, and rich github showcase

## v2.1.0

- chore: set default GitHub repo to chrisquire80/REA
- feat: implement GitHub Cloud Releases distribution and auto-update client in NoreaLauncher
- feat: add portable side-by-side detection and packaging script crea_pacchetto_portatile.ps1
- feat: add side-by-side file compare, text transforms suite, CLI PATH integration, and live process telemetry
- fix: embed native Scintilla/Lexilla libraries and fix working directory in launcher
- docs: update publish instructions for high-performance instant startup
- perf: enable ReadyToRun & TieredPGO, parallelize FindInFiles, optimize TextCodec, cache GDI fonts, and streamline event-driven process tracking
- feat: complete overhaul of NotepadREA and NoreaLauncher with tests, master-detail UI, and icon fixes
- chore: stato iniziale NotepadREA + NoreaLauncher
