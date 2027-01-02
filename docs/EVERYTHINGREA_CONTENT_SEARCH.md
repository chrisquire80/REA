# EverythingREA — Ricerca nel contenuto (Pilota v1, SQLite FTS5)

> Ramo isolato `feat/everythingrea-content-search` (base `main` `da53177`). Nessun merge, tag, bump di versione o release in questa fase.

## 1. Confronto tecnico: Windows Search vs SQLite FTS5

Prima di scrivere codice è stato eseguito un test in sola lettura di **Windows Search** (senza modificare la configurazione di Windows) su una cartella sintetica temporanea contenente due file `.txt` e `.md`:

- **Servizio `WSearch`**: `Running (StartType=Automatic)`
- **Probe ADODB (`Provider=Search.CollatorDSO`)**: **`0 / 2` risultati in `373 ms`**
- **Limiti rilevati**: non garantisce copertura immediata o completa delle cartelle arbitrarie scelte dall'utente (dipende dallo scope configurato globalmente in Windows) e non fornisce snippet evidenziati con corrispondenza diacritica controllata.

Scelta tecnica adottata: **SQLite FTS5** tramite **`Microsoft.Data.Sqlite` `10.0.16`** (dipendenza nativa `e_sqlite3.dll`).

| Criterio | Windows Search (probe) | SQLite FTS5 (adottato) |
| --- | --- | --- |
| Copertura cartelle selezionate | Non garantita (`0/2` su cartella sintetica) | Deterministica (solo cartelle esplicitamente scelte) |
| Frasi esatte e accenti italiani | Dipende dal filtro Windows | `unicode61 remove_diacritics 2` + `MATCH` parametrizzato |
| Snippet evidenziato | Non garantito | `snippet(..., '«', '»', '…', 20)` + `bm25` + evidenziazione `RichTextBox` |
| Isolamento e privacy | Indice globale di sistema | File locale separato `content-index.db`, nessuna telemetria né rete |
| Licenza e sicurezza | Componente OS | `Microsoft.Data.Sqlite` (MIT), `SQLitePCLRaw` (Apache 2.0), `e_sqlite3` (Public Domain) — **0 vulnerabilità** |

> Nota sicurezza dipendenze: la versione iniziale `10.0.1` trascinava `SQLitePCLRaw.lib.e_sqlite3` `2.1.11` (`GHSA-2m69-gcr7-jv3q`, High). L'aggiornamento a **`Microsoft.Data.Sqlite` `10.0.16`** risolve completamente la vulnerabilità (`dotnet list NOREA.slnx package --vulnerable --include-transitive`: **0 pacchetti vulnerabili** su tutti i 18 progetti).

## 2. Architettura, privacy e garanzie operative

- **Default invariato**: la modalità iniziale resta **Nome** (`Alt+1` Nome / `Alt+2` Contenuto). `ContentIndexedRoots` è **vuoto di default** (`ContentIndexingEnabled = false`); nessuna indicizzazione automatica del profilo utente o di altre unità.
- **Formati iniziali (pilota leggero)**: solo **`.txt`** e **`.md`** (decodifica UTF-8/UTF-16/BOM). **PDF e Office (DOCX/XLSX/PPTX)** sono rinviati alla Fase 2 dopo la revisione del pilota.
- **Indice separato**: database SQLite WAL `content-index.db` (override `EVERYTHINGREA_CONTENT_INDEX_PATH`), separato dalla cache dei nomi `index.json`. `ClearIndex()` svuota l'indice (`DELETE` + `VACUUM`) senza mai toccare i documenti originali.
- **Accesso in sola lettura con perimetro effettivo**: `ContentPathFilter` valida l'intera catena degli antenati della root contro reparse point/junction (`HasReparsePointInChain`), risolve il percorso finale con `GetFinalPathNameByHandleW` (gestendo i nomi brevi 8.3 tramite `GetLongPathNameW`) e apre i file con `FILE_FLAG_OPEN_REPARSE_POINT` verificando l'handle effettivo sia per l'indicizzazione sia per l'anteprima (`TryOpenVerifiedReadStream`).
- **Revoca del consenso immediata (`EnforceScope` / `ClearIndex`)**: rimuovendo una o tutte le cartelle (anche in modalità **Nome** o alla riapertura) il servizio avanza l'`epoch`, ferma tutti i watcher, annulla eventuali lavori in corso/in pausa, elimina i contenuti revocati dal DB, ricostruisce l'indice FTS5 (`'rebuild'`) anche dopo revoca parziale, esegue `VACUUM` e verifica `PRAGMA wal_checkpoint(TRUNCATE)` segnalando eventuali errori di pulizia/compattazione (senza promettere cancellazione forense sul supporto fisico). La UI reagisce a `IndexChanged`, invalida eventuali ricerche asincrone in volo e svuota/aggiorna immediatamente lista e anteprima aperte.
- **Ricerca solo nel corpo**: in modalità Contenuto `BuildSafeFtsQuery` limita FTS5 esclusivamente a `body : (...)` con `bm25(content_fts, 0.0, 1.0)`; le parole presenti esclusivamente nel nome restano separate nella modalità **Nome**.
- **Anteprima coerente con codifica e dimensione**: decodifica UTF-8/UTF-16/UTF-32 con BOM (`DecodeTextPreservingUnicode`) e finestra di anteprima centrata sulla prima corrispondenza anche oltre i 64 KB (`BuildPreviewFromStream`).
- **Limite disco effettivo pre-commit (`DB + WAL <= ContentMaxIndexBytes`)**: `TryWriteDocsWithinBudget` applica `PRAGMA max_page_count` con margine riservato per il WAL in tutti e tre i percorsi di scrittura (scansione, `ApplySingleFileUpdate`, `ReconcileDirectorySubtreeAsync`). Se un singolo file o batch non entra nel budget, effettua rollback (`SQLITE_FULL`), rimuove l'eventuale vecchio estratto obsoleto, tronca il WAL e persiste `IsIncomplete = true`.
- **Aggiornamento incrementale robusto**: verifica combinata di **dimensione, timestamp UTC e hash SHA-256**, così da rilevare modifiche esterne anche a **parità di lunghezza in byte e di timestamp**.
- **Limiti configurabili e aggiornamenti live unificati**:
  - `ContentMaxFileBytes` (default **2 MB**): file più grandi vengono saltati (e rimossi se precedentemente indicizzati), con conteggio esplicito nella barra di stato.
  - `ContentMaxIndexBytes` (default **256 MB**): applicato in modo proattivo prima di scrivere su batch e RAM in scansione, `ApplySingleFileUpdate` e riconciliazione di sottocartella (`ReconcileDirectorySubtreeAsync`), con `wal_checkpoint` periodico. I file già indicizzati che diventano bloccati vengono rimossi (nessun estratto obsoleto mostrato come attuale) e lo stato incompleto/di errore viene persistito in `content_meta` anche dopo riapertura.
- **Filtro unificato (`ContentPathFilter`)**: condiviso fra scansione ricorsiva e `FileSystemWatcher`; applica cartelle escluse, visibilità nascosti/sistema, estensioni ammesse, blocco di **junction/symlink/reparse point** e tracciamento dell'identità NTFS `(VolumeSerialNumber, FileIndex)` contro cicli di directory.
- **Riconciliazione e stato incompleto**: supporto pausa/riprendi/annulla, rimozione di file/cartelle eliminate o rinominate, riconciliazione del sottoalbero dopo `Error` (buffer overflow watcher). Qualsiasi risultato parziale (annullamento, file bloccati, limite spazio disco) è esplicitamente marcato (`IsIncomplete = true`, `IncompleteReason`).
- **Query sicura**: `BuildSafeFtsQuery` costruisce query FTS5 parametrizzate supportando frasi esatte tra virgolette e token alfanumerici senza permettere injection di operatori FTS.

## 3. Interfaccia utente (`EverythingREA`)

- Selettore **Nome / Contenuto** (`Alt+1` / `Alt+2`), filtri dedicati per **cartella** e **tipo** (`.txt` / `.md`), pulsante **Cartelle...**, controlli **Pausa / Riprendi / Annulla** durante l'indicizzazione.
- Colonna dinamica **Estratto** in modalità Contenuto e conteggio risultati con tempo in millisecondi.
- Pannello anteprima `RichTextBox` in sola lettura con **evidenziazione accent-insensitive** dei termini/frasi trovati, aggiornata correttamente al cambio tema **Dark ↔ Light** (evitando residui di sfondo scuro nel tema chiaro).
- Impostazioni a due schede (`Ricerca per nome` / `Contenuto (TXT/MD)`) con elenco root dedicate, limiti in MB, statistiche indice e pulsante `Svuota indice`.

## 4. Collaudo e verifica

Tutti i test usano **esclusivamente dati sintetici** in cartelle temporanee e variabili d'ambiente isolate (`EVERYTHINGREA_SETTINGS_PATH`, `EVERYTHINGREA_CACHE_PATH`, `EVERYTHINGREA_CONTENT_INDEX_PATH`):

- `NOREA.Tests`: **310 / 310 superati** (0 falliti, 0 ignorati), compresi:
  - Default sicuri (`ContentIndexedRoots` vuoto, indice separato dalla cache nomi).
  - Revoca consenso parziale/totale, `ClearIndex()` durante job in pausa, arresto watcher e riapertura con zero risultati revocati (anche revoca in modalità **Nome** via `ApplyUpdatedSettingsAsync`).
  - Blocco junction nell'antenato della root, sostituzione mid-scan di sottocartella con junction esterna e blocco anteprima fuori perimetro (`TryOpenVerifiedReadStream`).
  - Limiti e aggiornamenti live: sottocartella grande oltre `ContentMaxIndexBytes`, file già indicizzato poi bloccato (nessun estratto obsoleto), pausa + `ClearIndex()` durante riconciliazione e persistenza di `IsIncomplete` dopo riapertura.
  - Ricerca realmente solo nel corpo (parola solo nel nome → 0 risultati), accenti italiani (`città`/`perché`/`attività`), UTF-16 LE BOM e anteprima a finestra per file > 64 KB (sia Core sia UI `MainForm`).
  - Frase presente solo nel corpo, accenti italiani (`città`/`perché`/`attività`), omonimi, filtri per cartella e tipo, zero alterazioni SHA-256/mtime dei documenti originali.
  - Modifica esterna a parità di lunghezza e timestamp rilevata tramite SHA-256.
  - File bloccato, file oltre limite e raggiungimento limite spazio disco indice con segnalazione `IsIncomplete = true`.
  - Rinomina/eliminazione cartella, overflow `FileSystemWatcher` con riconciliazione, esclusioni e blocco junction NTFS reale (`mklink /J`).
  - Annullamento, `ClearIndex()`, chiusura e riapertura DB senza toccare gli originali.
  - Test UI STA (`EverythingReaContentUiTests`): default `Nome`, `Alt+1`/`Alt+2`, ricerca frase, evidenziazione `RichTextBox`, filtri, temi Dark/Light/Alto Contrasto, accessibilità e assenza sovrapposizioni.
- **Build Release `NOREA.slnx`**: **0 avvisi, 0 errori**.
- **Audit dipendenze**: **0 pacchetti vulnerabili** (`--vulnerable --include-transitive`).
- **Smoke test pacchetto portatile**: `norea_portable\EverythingREA.exe` avviato in isolamento con `--export-content-preview` → exit code `0`, `content-index.db` creato correttamente, `e_sqlite3.dll` caricata senza errori.

## 5. Benchmark comparativi (corpus sintetico identico)

Eseguiti con `NOREA.Benchmarks` comando `everything-content [fileCount] 20` sullo stesso PC, con impostazioni e cache isolate e `WatchFileSystem = false`:

| Corpus | Motore | Indicizzazione | Query p95 | Aggiornamento 1 file | Spazio indice/cache | RAM picco | Incompleto |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| **10.000 file** | `BASELINE_NAME` (`FileIndexService`) | 42 ms | 5,81 ms | — | 4,02 MB | 71 MB | — |
| **10.000 file** | `CONTENT_FTS5` (`ContentIndexService`) | 1.658 ms | 5,39 ms | 3,16 ms | 14,19 MB | 94 MB | `False` |
| **100.000 file** | `BASELINE_NAME` (`FileIndexService`) | 233 ms | 34,85 ms | — | 40,19 MB | 305 MB | — |
| **100.000 file** | `CONTENT_FTS5` (`ContentIndexService`) | 63.462 ms | 59,80 ms | 4,89 ms | 103,58 MB | 350 MB | `False` |

> Osservazioni: la ricerca per nome resta intatta; su 100.000 file l'indice FTS5 occupa ~103,6 MB con soli +45 MB di RAM picco rispetto alla sola ricerca per nome, query p95 di 59,80 ms e aggiornamento incrementale singolo in 4,89 ms.

## 6. Peso del pacchetto portatile (`win-x64`)

Output di `crea_pacchetto_portatile.ps1` (modalità framework-dependent, `PublishSingleFile=true`):

| Artefatto | Dimensione |
| --- | ---: |
| `EverythingREA.exe` | 1.505.046 byte (1,44 MB) |
| `e_sqlite3.dll` (nativa SQLite FTS5) | 2.008.576 byte (1,92 MB) |
| `NoreaCli.exe` / `norea.exe` | 17.472.729 byte cad. (include anche le librerie Core condivise) |
| `NOREA_Suite_Portable.zip` totale | 31.070.926 byte (**29,63 MB**) |

## 7. Fase 2 — Ricerca nei PDF nativi e nei DOCX (`feat/everythingrea-pdf-docx`)

> Ramo isolato `feat/everythingrea-pdf-docx` (base `main` `0c0c4bf530e1d3aa5f29624ea71881681218fc59`). Nessun merge, tag, bump di versione o release in questa fase.

### 7.1 Scelta dei parser e audit dipendenze

| Formato | Libreria / Approccio | Licenza | Progetto | Motivazione |
| --- | --- | --- | --- | --- |
| **PDF (solo testo nativo)** | **`PdfPig` `0.1.16`** | Apache 2.0 | **Solo `EverythingREA.DocWorker`** | Estrazione testo per pagina senza rendering, esecuzione JS, form, azioni o allegati incorporati |
| **DOCX (solo corpo)** | **`ZipArchive` + `XmlReader` built-in** | .NET Runtime (MIT) | **Solo `EverythingREA.DocWorker`** | Zero dipendenze NuGet aggiuntive, zero estrazione ZIP su disco, DTD proibiti (`DtdProcessing.Prohibit`), risolutore nullo (`XmlResolver = null`), `MaxCharactersFromEntities = 0` |
| **TXT / MD** | Pipeline Fase 1 invariata | — | `EverythingREA.Core` | Decodifica UTF-8/UTF-16/UTF-32 con BOM |

- **`PdfPig` assente da Core, Host e CLI**: verificato con `dotnet list ... package --include-transitive` su `EverythingREA.Core` e `NoreaCli`. Nelle build di sviluppo l'output completo del worker è isolato in `docworker\`; nel pacchetto portatile `EverythingREA.DocWorker.exe` è pubblicato single-file accanto all'host.
- Fuori perimetro: OCR, DOC legacy, XLSX, PPTX, PDF cifrati/protetti da password e allegati incorporati.
- Audit transitivo (`dotnet list NOREA.slnx package --vulnerable --include-transitive`): **0 pacchetti vulnerabili** su tutti i **21 progetti**. Documentato anche in `THIRD_PARTY_NOTICES.md` (Sezione 8).

### 7.2 Architettura ad isolamento di processo (`EverythingREA.DocWorker`)

- **Worker dedicato fuori processo**: `EverythingREA.DocWorker.exe`, pool limitato (`IsolatedDocumentWorkerPool`, **max 2 worker**), avvio solo su richiesta per PDF e DOCX (**0 worker** quando sono selezionati solo TXT/MD).
- **Job Object Win32 obbligatorio (limiti di risorsa/processo)**: `KILL_ON_JOB_CLOSE`, `ActiveProcessLimit = 1` (nessun processo figlio) e limite memoria per worker (`384 MB`). Se l'assegnazione del Job Object fallisce o l'handle è invalido, il worker viene **terminato immediatamente prima dell'invio di qualsiasi documento** e viene restituito `WorkerError` esplicito (`SkippedWorkerErrors`), senza interrompere l'indicizzazione TXT/MD. Anche un eseguibile worker mancante o un avvio fallito producono `SkippedWorkerErrors` controllato (`IsIncomplete = true`).
  - *Precisazione di sicurezza*: il Job Object Win32 impone limiti di risorse, processi figli e terminazione; **non costituisce una sandbox di permessi/ACL del sistema operativo** (nessun AppContainer o token ristretto).
- **IPC binario length-prefixed (`NDW1`) su stdin/stdout**: riceve solo byte già verificati tramite `TryOpenVerifiedReadStream` (nessun percorso file passato al worker, nessun file temporaneo, nessun dump del testo nei log).
- **Revoca coordinata per generazione e timeout reale**: il pool mantiene un contatore `_generation` e un `_generationCts`. `CancelAndDrainAllWorkers()` avanza la generazione, annulla tutte le richieste attive, in coda sul semaforo o in fase di spawn, e termina i worker (`Kill(entireProcessTree: true)`) impedendo che vecchi lavori restituiscano risultati o riavviino worker dopo revoca/reset/pausa.
- **Solo corpo e validazione DOCX rigorosa**:
  - **DOCX** (`RichDocumentExtractors.cs`): rifiuta percorsi assoluti, `:`, `..`, `.` e `word/document.xml` duplicati/ambigui (case-insensitive dopo normalizzazione `\` → `/`). In `ParseDocumentBody` rifiuta `<w:body>` duplicati e continua a leggere fino a EOF dopo `</w:body>` validando `</w:document>` e rifiutando XML malformati anche dopo il corpo; salta `docProps`, `comments`, `w:del`, `w:moveFrom`, `w:instrText`, `w:fldChar`, oggetti incorporati e relazioni esterne.
  - **PDF**: estrae il testo pagina per pagina (`Pag. N`), senza eseguire azioni/form/JavaScript.

### 7.3 Consenso esplicito, migrazione, limiti e contabilizzazione budget

- **Whitelist dei 4 formati**: `[".txt", ".md", ".pdf", ".docx"]`. I nuovi formati **PDF e DOCX restano disabilitati di default anche sui profili migrati**; una lista esplicita `[]` viene rispettata senza alcun fallback automatico.
- **Migrazione transazionale v1 → v2**: `EnsureSchema` aggiunge in transazione la colonna `sections_json` e aggiorna `schema_version = 2` senza attivare PDF/DOCX né perdere documenti già indicizzati.
- **Limiti configurabili**:
  - TXT / MD: **2 MiB** per file.
  - PDF / DOCX: **20 MiB** per file, **200 pagine PDF**, **32 MiB** di XML DOCX decompresso (verificato in streaming con `BoundedReadStream`), **2 MiB** di testo estratto, **15 s** timeout, **max 2 worker**.
  - Budget indice FTS5: **256 MiB** (`ContentMaxIndexBytes`), contabilizzato su **testo estratto UTF-8 + `sections_json` + margine WAL** (non solo sulla dimensione compressa del file).
- **Esiti distinti**: scansione vuota (`NoTextScanOrEmpty`), file cifrato (`Encrypted`), file corrotto/XML ostile (`CorruptedOrMalformed`), file bloccato, troppo grande (`TooLarge`), timeout (`Timeout`) ed errore worker isolato (`WorkerError`, persistito come `skipped_worker_errors`). Nessun estratto parziale indicizzato come completo; gli estratti obsoleti vengono rimossi quando il file diventa non leggibile o non più autorizzato.
- **Revoca per formato o cartella (anche in modalità Nome)**: annulla e drena i worker per generazione, invalida query/lista/anteprima, elimina i contenuti revocati, ricostruisce FTS5, esegue `VACUUM` e verifica `PRAGMA wal_checkpoint(TRUNCATE)`. Verifica TOCTOU condivisa (`ReverifyVerifiedRead`) sia in indicizzazione sia in `BuildPreviewForVerifiedFileAsync` (controllando anche `startEpoch` e `_activeFilter`).

### 7.4 UI, localizzazione delle corrispondenze e anteprima

- Filtro **Tipo** esteso a `.txt`, `.md`, `.pdf`, `.docx`; Impostazioni con **4 checkbox esplicite**, limite `Max PDF/DOCX (MB)` e contatori degli esiti saltati inclusi gli errori worker (`⚠ Indice incompleto` quando applicabile).
- Colonna **Estratto** con prefisso di posizione reale (`[Pag. N]` per PDF; `[Sez. "..." · Par. N]` o `[Tabella T]` per DOCX, senza inventare numeri di pagina Word) ed evidenziazione grafica dei termini trovati.
- **Anteprima rapida unificata**: passa dalla stessa pipeline verificata (incluso il worker isolato e riconvalida post-worker `ReverifyVerifiedRead` + consenso) con annullamento su cambio selezione (`_previewGeneration` / `_previewCts`).
- Screenshot reali Dark/Light acquisiti dal pacchetto portatile estratto in isolamento su corpus sintetico TXT/MD/PDF/DOCX (`--export-content-preview --query "clausola rinnovo"`): **4/4 documenti trovati in 22 ms**, `Corrispondenze evidenziate: 4` su DOCX con paragrafo split-run e riga tabella, `[Pag. 2]` su PDF.

### 7.5 Benchmark misti e apples-to-apples (`everything-content-phase2` e `everything-content`)

Eseguiti con `NOREA.Benchmarks` sullo stesso PC, impostazioni e cache isolate, `WatchFileSystem = false`, 20 iterazioni query:

| Corpus | Profilo | Indicizzazione | Query p50 | Query p95 | Single TXT upd | DB (MB) | RAM Host | RAM Worker | RAM Totale | Incompleto |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **100 doc** (`Name`: 17 ms) | `MIXED_TXT_MD` (50/100) | 257 ms | 25,01 ms | 28,15 ms | — | 0,12 | — | — | — | `False` |
| **100 doc** (puro TXT/MD) | `PURE_TXT_MD` (100/100) | 317 ms | 39,87 ms | 46,87 ms | — | 0,18 | — | **0 MB** | — | `False` |
| **100 doc** (misto 4 tipi) | `PHASE2_ALL4` (100/100) | 1.339 ms | 49,98 ms | 80,49 ms | 11,75 ms | 0,18 | 64 MB | 53 MB | 117 MB | `False` |
| **1.000 doc** (`Name`: 22 ms) | `MIXED_TXT_MD` (500/1.000) | 1.943 ms | 102,31 ms | 109,09 ms | — | 0,58 | — | — | — | `False` |
| **1.000 doc** (puro TXT/MD) | `PURE_TXT_MD` (1.000/1.000) | 3.024 ms | 81,60 ms | 86,61 ms | — | 1,02 | — | **0 MB** | — | `False` |
| **1.000 doc** (misto 4 tipi) | `PHASE2_ALL4` (1.000/1.000) | 8.616 ms | 97,64 ms | 106,55 ms | 24,50 ms | 1,11 | 65 MB | 66 MB | 131 MB | `False` |
| **10.000 doc** (`Name`: 32 ms) | `MIXED_TXT_MD` (5.000/10.000) | 16.950 ms | 110,02 ms | 115,08 ms | — | 5,32 | — | — | — | `False` |
| **10.000 doc** (puro TXT/MD) | `PURE_TXT_MD` (10.000/10.000) | 31.964 ms | 108,17 ms | 121,14 ms | — | 9,56 | — | **0 MB** | — | `False` |
| **10.000 doc** (misto 4 tipi) | `PHASE2_ALL4` (10.000/10.000) | 85.012 ms | 116,85 ms | 124,00 ms | 18,96 ms | 10,43 | 89 MB | 66 MB | 155 MB | `False` |

Confronto diretto 1:1 comando baseline **`everything-content 10000 20`** sullo stesso PC (10.000 TXT/MD):
- `BASELINE_NAME`: `IndexMs=37`, `QueryP95Ms=8,95`, `CacheMB=4,02`, `PeakWsMB=71`.
- `CONTENT_FTS5`: `IndexMs=34.405`, `QueryP95Ms=121,07`, `SingleUpdateMs=17,62`, `DbMB=9,95`, `PeakWsMB=92`.

> Osservazioni: sul medesimo PC e corpus da 10.000 file TXT/MD puri, `PURE_TXT_MD` (Fase 2) registra **0 MB di RAM worker** (nessun processo `DocWorker` avviato), **`31.964 ms`** di indicizzazione e **`9,56 MB`** di DB, in linea con `CONTENT_FTS5` (`34.405 ms`, `9,95 MB`). Con tutti e 4 i formati (inclusi PDF/DOCX tramite worker isolato), il picco worker resta fermo a **66 MB** (**155 MB** totali host + worker su 10k doc).

### 7.6 Delta peso del pacchetto portatile (`win-x64`)

Output reale di `crea_pacchetto_portatile.ps1` dopo lo spostamento di `PdfPig 0.1.16` nel solo `EverythingREA.DocWorker`:

| Artefatto | Fase 1 | Fase 2 (pre-split) | Fase 2 (post-split) | Delta vs Fase 1 |
| --- | ---: | ---: | ---: | ---: |
| `EverythingREA.exe` | 1.505.046 byte (1,44 MB) | 9.686.991 byte (9,24 MB) | **1.730.326 byte (1,65 MB)** | **+0,21 MB** |
| `EverythingREA.DocWorker.exe` | — | 6.366.334 byte (6,07 MB) | **6.372.990 byte (6,08 MB)** | +6,08 MB (nuovo, contiene `PdfPig`) |
| `e_sqlite3.dll` (SQLite FTS5) | 2.008.576 byte (1,92 MB) | 2.008.576 byte (1,92 MB) | **2.008.576 byte (1,92 MB)** | 0,00 MB |
| `NoreaCli.exe` | 17.472.729 byte (16,66 MB) | 25.617.810 byte (24,43 MB) | **17.661.145 byte (16,84 MB)** | **+0,18 MB** |
| `NOREA_Suite_Portable.zip` totale | 31.070.926 byte (29,63 MB) | 42.237.921 byte (40,28 MB) | **33.466.732 byte (31,92 MB)** | **+2,29 MB** |

### 7.7 Test e smoke test portatile

- **Build Release `NOREA.slnx`**: **0 avvisi, 0 errori** (21/21 progetti).
- **Suite `NOREA.Tests`**: **344 / 344 superati** (0 falliti, 0 ignorati) — 334 esistenti + 10 test end-to-end dedicati a Fase 2 (Core + UI):
  - PDF multipagina (`Pag. 2`), DOCX con run spezzati, accenti italiani e tabelle, esclusione nome/metadati/commenti/revisioni `w:del`, anteprima unificata e zero alterazioni agli originali.
  - Classificazione distinta di PDF vuoto/scansione, cifrato, corrotto, oltre 200 pagine, DOCX malformato, DTD/XXE ostile, ZIP bomb (34 MiB); timeout reale del worker con terminazione verificata del PID.
  - `WorkerJobObjectFailure_BlocksExecution_KillsWorker_AndPreservesTxtMdIndexing`: Job Object negato → blocco prima dell'invio, worker terminato, `SkippedWorkerErrors == 2`, TXT/MD indicizzati.
  - `MissingWorkerExecutable_ReportsWorkerError_WithoutBreakingTxtMdIndexing`: worker assente → `SkippedWorkerErrors == 1`, TXT/MD indicizzati.
  - `RevocationDuringActiveWorker_QueuedRequest_MidSpawn_Pause_AndPreview_LeavesZeroOrphansAndSentinels`: worker attivo + richiesta accodata, race mid-spawn, revoca live con anteprima e revoca in pausa → zero orfani, zero sentinelle in DB/WAL.
  - `Preview_ReverifiesHashAndConsentAfterWorker_DiscardsOnMutationOrRevocation`: mutazione del file o revoca `.pdf` post-worker → anteprima scartata.
  - `Docx_DuplicateDocumentXml_AndMalformedXmlAfterBody_AreRejected`: `word/document.xml` duplicato, XML malformato dopo `</w:body>` e doppio `<w:body>` → tutti rifiutati (`SkippedCorrupted == 3`, `IndexedFiles == 0`).
  - Test UI STA (`ContentMode_PdfDocxFilters_LocationPreview_AndFormatRevocation`): filtri per tipo, visualizzazione posizione, anteprima evidenziata e revoca formato live.
- **Smoke test da `NOREA_Suite_Portable.zip` estratto in `%TEMP%`**: `EverythingREA.exe --export-content-preview ... --query "clausola rinnovo"` → exit code **`0`**, `content-index.db` creato (`53.248 byte`), **`PDFPIG_IN_APP=0`**, **`ORPHAN_WORKERS=0`**, 4/4 file indicizzati e visualizzati correttamente in Dark e Light.
