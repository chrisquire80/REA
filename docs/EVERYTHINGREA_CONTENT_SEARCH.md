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

| Formato | Libreria / Approccio | Licenza | Motivazione |
| --- | --- | --- | --- |
| **PDF (solo testo nativo)** | **`PdfPig` `0.1.16`** | Apache 2.0 | Estrazione testo per pagina senza rendering, esecuzione JS, form, azioni o allegati incorporati |
| **DOCX (solo corpo)** | **`ZipArchive` + `XmlReader` built-in** | .NET Runtime (MIT) | Zero dipendenze NuGet aggiuntive, zero estrazione ZIP su disco, DTD proibiti (`DtdProcessing.Prohibit`), risolutore nullo (`XmlResolver = null`), `MaxCharactersFromEntities = 0` |
| **TXT / MD** | Pipeline Fase 1 invariata | — | Decodifica UTF-8/UTF-16/UTF-32 con BOM |

Fuori perimetro: OCR, DOC legacy, XLSX, PPTX, PDF cifrati/protetti da password e allegati incorporati.  
Audit transitivo (`dotnet list NOREA.slnx package --vulnerable --include-transitive`): **0 pacchetti vulnerabili** su tutti i **21 progetti** della soluzione. Documentato anche in `THIRD_PARTY_NOTICES.md` (Sezione 8).

### 7.2 Architettura ad isolamento di processo (`EverythingREA.DocWorker`)

- **Worker dedicato fuori processo**: `EverythingREA.DocWorker.exe`, pool limitato (`IsolatedDocumentWorkerPool`, **max 2 worker**), avvio solo su richiesta per PDF e DOCX.
- **Sandboxing Win32 Job Object**: `KILL_ON_JOB_CLOSE`, `ActiveProcessLimit = 1` (nessun processo figlio) e limite memoria per worker (`384 MB`).
- **IPC binario length-prefixed (`NDW1`) su stdin/stdout**: riceve solo byte già verificati tramite `TryOpenVerifiedReadStream` (nessun percorso file passato al worker, nessun file temporaneo, nessun dump del testo nei log).
- **Timeout reale e drain immediato**: in caso di timeout (`15 s` per documento) o annullamento/revoca/chiusura (`CancelAndDrainAllWorkers()`), il processo worker viene terminato con `Kill(entireProcessTree: true)` senza processi orfani.
- **Solo corpo e metadati esclusi**:
  - **DOCX**: legge solo `word/document.xml` (paragrafi, run spezzati concatenati senza spazi artificiali, tabelle), saltando `docProps`, `comments`, `w:del`, `w:moveFrom`, `w:instrText`, `w:fldChar`, oggetti incorporati e relazioni esterne.
  - **PDF**: estrae il testo pagina per pagina (`Pag. N`), senza eseguire azioni/form/JavaScript.

### 7.3 Consenso esplicito, migrazione, limiti e contabilizzazione budget

- **Whitelist dei 4 formati**: `[".txt", ".md", ".pdf", ".docx"]`. I nuovi formati **PDF e DOCX restano disabilitati di default anche sui profili migrati**; una lista esplicita `[]` viene rispettata senza alcun fallback automatico.
- **Migrazione transazionale v1 → v2**: `EnsureSchema` aggiunge in transazione la colonna `sections_json` e aggiorna `schema_version = 2` senza attivare PDF/DOCX né perdere documenti già indicizzati.
- **Limiti configurabili**:
  - TXT / MD: **2 MiB** per file.
  - PDF / DOCX: **20 MiB** per file, **200 pagine PDF**, **32 MiB** di XML DOCX decompresso (verificato in streaming con `BoundedReadStream`), **2 MiB** di testo estratto, **15 s** timeout, **max 2 worker**.
  - Budget indice FTS5: **256 MiB** (`ContentMaxIndexBytes`), contabilizzato su **testo estratto UTF-8 + `sections_json` + margine WAL** (non solo sulla dimensione compressa del file).
- **Esiti distinti**: scansione vuota (`NoTextScanOrEmpty`), file cifrato (`Encrypted`), file corrotto/XML ostile (`CorruptedOrMalformed`), file bloccato, troppo grande (`TooLarge`) e timeout (`Timeout`). Nessun estratto parziale indicizzato come completo; gli estratti obsoleti vengono rimossi quando il file diventa non leggibile o non più autorizzato.
- **Revoca per formato o cartella (anche in modalità Nome)**: annulla e drena i worker, invalida query/lista/anteprima, elimina i contenuti revocati, ricostruisce FTS5, esegue `VACUUM` e verifica `PRAGMA wal_checkpoint(TRUNCATE)`. Verifica TOCTOU pre-commit con scarto e ritentativo se il sorgente muta durante l'estrazione nel worker.

### 7.4 UI, localizzazione delle corrispondenze e anteprima

- Filtro **Tipo** esteso a `.txt`, `.md`, `.pdf`, `.docx`; Impostazioni con **4 checkbox esplicite**, limite `Max PDF/DOCX (MB)` e contatori degli esiti saltati (`⚠ Indice incompleto` quando applicabile).
- Colonna **Estratto** con prefisso di posizione reale (`[Pag. N]` per PDF; `[Sez. "..." · Par. N]` o `[Tabella T]` per DOCX, senza inventare numeri di pagina Word) ed evidenziazione grafica dei termini trovati.
- **Anteprima rapida unificata**: passa dalla stessa pipeline verificata (incluso il worker isolato) con annullamento su cambio selezione (`_previewGeneration` / `_previewCts`).
- Screenshot reali Dark/Light acquisiti dal pacchetto portatile estratto in isolamento su corpus sintetico TXT/MD/PDF/DOCX (`--export-content-preview --query "clausola rinnovo"`): **4/4 documenti trovati in 27 ms**, `Corrispondenze evidenziate: 4` su DOCX con paragrafo split-run e riga tabella, `[Pag. 2]` su PDF.

### 7.5 Benchmark misti comparativi (`everything-content-phase2`)

Eseguiti con `NOREA.Benchmarks` sullo stesso PC, corpus sintetico misto in parti uguali (25% `.txt`, 25% `.md`, 25% `.pdf` 2 pagine, 25% `.docx`), impostazioni e cache isolate, `WatchFileSystem = false`, 20 iterazioni query (`"clausola rinnovo prioritaria"`, presente nel 5% dei file):

| Corpus | Motore | Indicizzazione | Query p50 | Query p95 | Aggiornamento 1 TXT | DB (MB) | RAM Host picco | RAM Worker picco | RAM Totale picco | Incompleto |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **100 doc** (`Name`: 19 ms / 101 voci) | `PHASE1_TXT_MD` (50 doc) | 284 ms | 24,89 ms | 28,88 ms | — | 0,12 | — | — | — | `False` |
| **100 doc** | `PHASE2_ALL4` (100 doc) | 1.356 ms | 50,57 ms | 71,38 ms | 15,94 ms | 0,18 | 61 MB | 53 MB | 114 MB | `False` |
| **1.000 doc** (`Name`: 20 ms / 1.010 voci) | `PHASE1_TXT_MD` (500 doc) | 1.851 ms | 103,61 ms | 109,91 ms | — | 0,58 | — | — | — | `False` |
| **1.000 doc** | `PHASE2_ALL4` (1.000 doc) | 8.752 ms | 106,26 ms | 115,52 ms | 16,83 ms | 1,11 | 63 MB | 65 MB | 128 MB | `False` |
| **10.000 doc** (`Name`: 34 ms / 10.100 voci) | `PHASE1_TXT_MD` (5.000 doc) | 17.060 ms | 110,86 ms | 141,71 ms | — | 5,32 | — | — | — | `False` |
| **10.000 doc** | `PHASE2_ALL4` (10.000 doc) | 86.073 ms | 110,20 ms | 114,81 ms | 15,81 ms | 10,43 | 88 MB | 66 MB | 154 MB | `False` |

> Osservazioni: la ricerca per nome e la latenza query di ricerca nel contenuto non mostrano regressioni (a 10.000 documenti: **p50 110,20 ms** vs **110,86 ms**, **p95 114,81 ms** vs **141,71 ms**). L'aggiornamento incrementale di un singolo file TXT resta stabile (~15,8–16,8 ms). Il picco di memoria del worker isolato resta contenuto a **66 MB** (**154 MB** totali host + worker su 10k doc). *Nota*: i valori p50/p95 sono più alti rispetto ai 5,39 ms della tabella Fase 1 perché la query del benchmark Fase 2 colpisce intenzionalmente il 5% del corpus (fino a 500 risultati con calcolo snippet e posizione).

### 7.6 Delta peso del pacchetto portatile (`win-x64`)

Output reale di `crea_pacchetto_portatile.ps1` (framework-dependent, `PublishSingleFile=true`; aggiunto `Condition="'$(PublishSingleFile)' != 'true'"` al `ProjectReference` di `EverythingREA.DocWorker` in `EverythingREA.csproj` per evitare `NETSDK1151`, con pubblicazione dedicata dell'eseguibile worker):

| Artefatto | Fase 1 | Fase 2 | Delta |
| --- | ---: | ---: | ---: |
| `EverythingREA.exe` | 1.505.046 byte (1,44 MB) | 9.686.991 byte (9,24 MB) | +7,80 MB |
| `EverythingREA.DocWorker.exe` | — | 6.366.334 byte (6,07 MB) | +6,07 MB (nuovo) |
| `e_sqlite3.dll` (SQLite FTS5) | 2.008.576 byte (1,92 MB) | 2.008.576 byte (1,92 MB) | 0,00 MB |
| `NoreaCli.exe` | 17.472.729 byte (16,66 MB) | 25.617.810 byte (24,43 MB) | +7,77 MB (`EverythingREA.Core` include `PdfPig`) |
| `NOREA_Suite_Portable.zip` totale | 31.070.926 byte (29,63 MB) | 42.237.921 byte (40,28 MB) | +10,65 MB |

### 7.7 Test e smoke test portatile

- **Build Release `NOREA.slnx`**: **0 avvisi, 0 errori** (21/21 progetti).
- **Suite `NOREA.Tests`**: **339 / 339 superati** (0 falliti, 0 ignorati) — 334 esistenti + 5 nuovi test end-to-end (Core + UI) su documenti sintetici PDF 1.4 e DOCX:
  - PDF multipagina (`Pag. 2`), DOCX con run spezzati, accenti italiani e tabelle (`Sez. ... · Par. N` / `Tabella 1`), esclusione di nome file, `docProps`, commenti e revisioni eliminate `w:del`, anteprima unificata tramite worker e zero alterazioni SHA-256/mtime degli originali.
  - Classificazione distinta di PDF vuoto/scansione, cifrato, corrotto, oltre 200 pagine, DOCX con XML malformato, DTD/XXE ostile e ZIP bomb (34 MiB); timeout reale del worker con terminazione del processo (`KilledWorkerCount >= 1`, PID verificato terminato).
  - Revoca del solo formato `.pdf` con assenza della sentinella in DB/WAL compattato, modifica TOCTOU durante estrazione nel worker, blocco junction esterna e rimozione di estratti obsoleti per file divenuti corrotti.
  - Test UI STA (`ContentMode_PdfDocxFilters_LocationPreview_AndFormatRevocation`): filtri per tipo, visualizzazione posizione, anteprima evidenziata e revoca formato live.
- **Smoke test da `NOREA_Suite_Portable.zip` estratto in `%TEMP%`**: `EverythingREA.exe --export-content-preview ... --query "clausola rinnovo"` → exit code **`0`**, `content-index.db` creato (`53.248 byte`), **`ORPHAN_WORKERS=0`**, 4/4 file indicizzati e visualizzati correttamente in Dark e Light.
