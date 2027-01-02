# SettleREA: Bases

Evoluzione local-first di **SettleREA** ispirata a [Obsidian Bases](https://obsidian.md/help/bases/syntax), sviluppata su C# 14 / .NET 10, WinForms e NoreaDesign 3.0 sul ramo isolato `feat/settlerea-bases`.

> **Nota sullo stato**: questo documento descrive il pilota su ramo `feat/settlerea-bases`. Nessun merge su `main`, tag, bump di versione o pubblicazione è stato eseguito.

---

## 1. Fondamenta e sicurezza dei dati

### Proprietà tipizzate (`SettleREA.Core/PropertyValue.cs`)
Ogni chiave YAML del frontmatter è rappresentata come `PropertyValue` con tipo esplicito:
- **Proprietà tipizzate**: ogni chiave YAML è rappresentata come `PropertyValue` (`Missing`, `String`, `Number`, `Boolean`, `Date`, `List`, `Complex`), con `Missing` rigorosamente distinto da `0`, `false` e `""`. Le stringhe numeriche o con zeri iniziali (es. `"001"`) vengono sempre quotate in scrittura per evitare coercion da parte di parser YAML 1.1/1.2.
- `String` (inclusi codici con zeri iniziali come `"00123"` e valori quotati)
- `Number` (`decimal`, cultura invariante)
- `Boolean` (`true` / `false`)
- `Date` (`DateOnly`, formato ISO `yyyy-MM-dd`)
- `List` (sequenze YAML di scalari)
- `Complex` (oggetti annidati e liste complesse, preservati verbatim)

### Parsing YAML e patch chirurgica lossless (`SettleREA.Core/LosslessFrontmatter.cs`)
- Basato su **YamlDotNet 18.1.2** (licenza MIT, privo della vulnerabilità GHSA-r5w3-c3gf-w53h presente in 16.3.0).
- **Nessuna riscrittura automatica all'apertura**: aprire uno workspace o caricare le viste Bases non modifica alcun file su disco.
- Preserva byte-per-byte:
  - **BOM UTF-8** (presenza o assenza)
  - **EOL** (`\r\n` o `\n`)
  - **Commenti YAML** (righe `#` e commenti inline sulle proprietà scalari)
  - **Ordine delle chiavi**, chiavi sconosciute e blocchi complessi
  - **Corpo Markdown** esatto
- **Patch singola proprietà** (`SetNoteTypedProperty`): la modifica da tabella editabile o spostamento Kanban altera esclusivamente lo span della proprietà interessata e ri-valida lo YAML risultante prima del commit.
- **Sola lettura con avviso esplicito**: file con frontmatter non chiuso, YAML malformato, radice non-mapping, chiavi duplicate, merge key (`<<`) o anchor/alias (`&`/`*`) vengono aperti con `IsReadOnlyDueToFormat = true` e `FormatWarning` valorizzato (banner nell'Editor, modifica/salvataggio disabilitati, scrittura bloccata da `ReadOnlyNoteException`).

### Indice incrementale con verifica SHA-256 completa (`SettleREA.Core/BaseNoteIndex.cs`)
- Legge esclusivamente il blocco frontmatter (fino al delimiter di chiusura `---`).
- Ogni cache hit è verificato su singolo handle OS tramite snapshot completo: **`Length` + `LastWriteUtc` + `SHA-256` dell'intero file + identità fisica NTFS (`VolumeSerialNumber`, `FileIndex`)**.
- Anche una modifica esterna con **identica lunghezza in byte e identico timestamp UTC** invalida immediatamente la cache e blocca sovrascritture silenziose (`ExternalNoteChangedException`).
- Ogni `MarkdownNote` restituito dall'indice include sempre un `NoteDiskSnapshot` reale per la protezione di edit tabella inline e spostamenti Kanban.

### Snapshot concorrenti, scrittura atomica e rollback (`SettleREA.Core/FileSafety.cs`)
- `NoteDiskSnapshot`: acquisito su singolo handle `FileStream` (`FileShare.ReadWrite | FileShare.Delete`) con `IncrementalHash` SHA-256 e `GetFileInformationByHandle`.
- Verifica anticipata dello snapshot prima di controlli di scrittura o patch, così le modifiche esterne concorrenti lanciano sempre `ExternalNoteChangedException`.
- `SafeAtomicFileWriter`: scrittura su file temporaneo `.tmp` con `FileOptions.WriteThrough` e `Flush(true)`, doppia verifica snapshot prima del commit, `File.Replace` con backup `.bak`, verifica dimensione post-scrittura e rollback automatico in caso di errore (conservando il `.bak` se il rollback dovesse fallire).
- Preservati integralmente: blocco cancellazione AI/CLI/MCP (`allowHumanDelete: false`) e `GitCheckpointService`.

---

## 2. Configurazioni Bases e viste dinamiche

- Le configurazioni delle Bases risiedono in file locali separati dalle note Markdown:
  ```text
  <WorkspaceDir>\.settle-bases\<id>.base.json
  ```
- La lettura di `BaseConfigStore.LoadAllBases()` non crea directory né file se `.settle-bases` non esiste.
- Sezione **Bases** aggiunta nella navigazione principale (`Ctrl+5`), mantenendo invariate `Ctrl+1..4` (`Dashboard`, `Editor`, `Tabella`, `Kanban`).
- Quando **Bases** è attiva, la UI si espande a piena larghezza per dare spazio alle viste multi-colonna senza sovrapposizioni.
- **4 viste dinamiche sulle stesse note** (nessuna duplicazione di file `.md`):
  1. **Tabella editabile** (`VirtualMode = true` su `DataGridView`): modifica inline di proprietà scalari/liste con patch chirurgica; colonne `file.*`, `formula.*`, campi `Complex` e note in sola lettura sono protetti.
  2. **Schede (Cards)**: griglia responsiva con paginazione (`120` card per blocco + pulsante *Carica altre*).
  3. **Kanban**: raggruppamento per proprietà configurabile (default `status`), proprietà e barre avanzamento direttamente sulle card, badge *In ritardo*, pulsante *Sposta* con patch chirurgica.
  4. **Calendario Scadenze**: griglia mensile `Lun..Dom` con navigazione `<`, `Oggi`, `>`, selettore proprietà data e chip cliccabili colorati per stato/ritardo.
- **Modello integrato "Progetti IT"**: KPI (`Totale progetti`, `Budget totale`, `Avanzamento medio`, `In ritardo`), formule (`avanzamento`, `giorni_scadenza`, `stato_scadenza`) e 4 viste salvate pronte all'uso.

---

## 3. Motore formule dichiarativo e sicuro (`SettleREA.Core/BaseFormulaEngine.cs`)

- Tokenizer + parser AST a discesa ricorsiva + valutatore puro C#.
- **Nessun `eval`, nessuno script dinamico, nessuna reflection, nessun comando proveniente dal Markdown.**
- **Semantica rigorosa Mancante ≠ Zero**:
  - Una proprietà mancante vale `Missing`, mai `0`.
  - `Missing == 0` → `false`; `empty(Missing)` → `true`; `empty(0)` → `false`.
  - Operazioni aritmetiche con `Missing` restituiscono `Missing` (usare `coalesce(x, 0)` per fallback esplicito).
  - `sum`, `avg`, `min`, `max` ignorano `Missing`; se tutte le righe sono mancanti restituiscono `Missing`.
- **Funzioni supportate**: `if`, `coalesce`, `empty`, `today`, `daysUntil`, `isOverdue`, `round`, `abs`, `min`, `max`, `clamp`, `percent`, `progress`, `contains`, `lower`, `upper`, `len`, `concat`.
- **Operatori**: `+`, `-`, `*`, `/`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `&&`, `||`, `!`, `-` unario.
- **Rilevamento cicli e gestione errori non distruttiva**: grafo di dipendenze DFS a 3 colori. Cicli diretti/indiretti, errori di sintassi, divisioni per zero e chiamate a funzioni non consentite restituiscono valori `#ERR: ...` senza eccezioni né corruzione dei dati.
- **Riepiloghi KPI**: `Count`, `CountNonEmpty`, `Sum`, `Avg`, `Min`, `Max`, `CountIf`, `Percent`.

---

## 4. Importazione in sola lettura Obsidian `.base` (`SettleREA.Core/ObsidianBaseImporter.cs`)

Il file `.base` originale viene aperto esclusivamente in lettura e **non viene mai modificato**.

| Elemento `.base` | Stato | Note |
| --- | --- | --- |
| `filters`: `and`, `or`, `not` semplice | Supportato | `not` su sottogruppi complessi annidati → warning + fail-closed |
| `file.inFolder("...")`, `file.hasTag("...")` | Supportato | Inclusi sottodirectory e tag gerarchici |
| Confronti `==`, `!=`, `<`, `<=`, `>`, `>=` e `.contains("...")` | Supportato | Su proprietà tipizzate e campi `file.name`/`file.folder`/`file.ext` |
| `properties.<campo>.displayName` | Supportato | Altre opzioni proprietà segnalate in `UnsupportedFeatures` |
| `formulas` | Parziale | Importate nel motore sicuro; espressioni non supportate segnalate come errore |
| `views`: `type: table` / `cards` / `kanban` / `calendar`, `name`, `order`, `sort`, `groupBy`, `limit`, `filters` | Supportato | Tipi vista non supportati (es. `map`, `list`) segnalati esplicitamente |
| Funzioni avanzate (es. `file.hasLink(...)`, `file.backlinks`, espressioni JS-like) | **Non supportato** | **Fail-closed**: marcate `UnsupportedFailClosed` (restituiscono sempre `false`, mai trattate come filtro riuscito) |

---

## 5. Benchmark sintetico comparativo (1.000 e 10.000 note)

Workspace sintetici temporanei con 3 cartelle (`Progetti`, `Operazioni`, `Archivio`), frontmatter completo tipizzato e corpo Markdown ~2 KB per nota (`BaseNoteIndex` header-only vs lettura integrale):

| Note | FullRead (integrale + SHA-256) | HeaderCold (`BaseNoteIndex` parallelo) | HeaderWarm (cache verificata SHA-256) | Query AND/OR + Formule + Sort + KPI | Righe filtrate |
| ---: | ---: | ---: | ---: | ---: | ---: |
| **1.000** | 6.724 ms | 233 ms | 113 ms | 24 ms | 534 |
| **10.000** | 7.659 ms | 1.999 ms | 871 ms | 283 ms | 5.334 |

- **Lettura a freddo**: ~3,8×–28× più veloce rispetto a `FullRead` integrale sequenziale (lettura *header-only* + verifica snapshot parallela + guardia junction/cicli).
- **Refresh a caldo verificato**: **871 ms** su 10.000 note (incluso calcolo **SHA-256** completo di ogni file su singolo handle OS e guardia reparse point), garantendo zero dati obsoleti anche con modifiche esterne a parità di lunghezza e timestamp.
- **Interattività**: query completa con filtri AND/OR, 3 formule calcolate, ordinamento multi-chiave e 4 KPI su 10.000 note completata in **283 ms**.

---

## 6. Copertura test aggiunta

- `NOREA.Tests/SettleReaBasesFoundationTests.cs`: proprietà tipizzate, apertura senza scritture, patch singola proprietà con BOM/CRLF e no-BOM/LF, commenti e YAML complesso, file malformati/non chiusi/anchor/duplicati in sola lettura, modifiche esterne concorrenti, rollback atomico su errore disco simulato.
- `NOREA.Tests/SettleReaBasesFormulaAndImportTests.cs`: semantica mancante ≠ zero, cicli/errori/chiamate bloccate, helper scadenze e riepiloghi, import `.base` in sola lettura senza alterare il file originale, politica fail-closed sui filtri non supportati, persistenza `.settle-bases/*.base.json` separata dalle note.
- `NOREA.Tests/SettleReaBasesUiAndPerfTests.cs`: navigazione `Ctrl+1..5`, switching 4 viste senza duplicazioni, banner sola lettura nell'Editor, temi Dark/Light/HighContrast, accessibilità, benchmark 1.000 e 10.000 note.
