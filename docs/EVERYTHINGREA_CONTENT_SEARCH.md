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
- **Accesso in sola lettura**: apertura dei documenti con `FileAccess.Read` e `FileShare.ReadWrite | FileShare.Delete`; nessuna alterazione di contenuto, metadati o timestamp.
- **Aggiornamento incrementale robusto**: verifica combinata di **dimensione, timestamp UTC e hash SHA-256**, così da rilevare modifiche esterne anche a **parità di lunghezza in byte e di timestamp**.
- **Limiti configurabili**:
  - `ContentMaxFileBytes` (default **2 MB**): file più grandi vengono saltati (e rimossi se precedentemente indicizzati), con conteggio esplicito nella barra di stato.
  - `ContentMaxIndexBytes` (default **256 MB**): applicato sia durante la scansione a batch sia durante gli aggiornamenti live (`ApplySingleFileUpdate`), marcando l'indice come incompleto invece di sforare il disco.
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

- `NOREA.Tests`: **303 / 303 superati** (0 falliti, 0 ignorati), compresi:
  - Default sicuri (`ContentIndexedRoots` vuoto, indice separato dalla cache nomi).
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

## 7. Fase 2 (successiva alla revisione del pilota)

Solo dopo approvazione di questo pilota si valuterà l'estensione del motore ai formati **PDF** e **Office (DOCX/XLSX)**, mantenendo parser isolati, limiti di estrazione e stessa politica locale opt-in.
