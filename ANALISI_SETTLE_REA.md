# Settle (Alternativa local-first a Notion): analisi e ricostruzione (SettleREA)

## 1. Riferimento e metodo

| Elemento | Valore |
|---|---|
| Prodotto di riferimento | **Settle** (articolo XDA Developers di Nolen Jonker: *"I tried dozens of Notion alternatives, then built my own notes app with Claude"*) |
| Stack originale | Electron + file Markdown (`.md`) locali + connettore MCP locale + Git checkpoints |
| Approccio NOREA | Ricostruzione *clean-room* nativa in **C# .NET 10 WinForms** con `NoreaDesign`, senza Electron né dipendenze esterne |

## 2. Concetti chiave dell'app originale

Settle nasce per eliminare il lock-in e la complessità di configurazione dei database di Notion:
* **File `.md` locali puri**: ogni nota è un normale file Markdown su disco con frontmatter YAML (`---`), leggibile e modificabile da qualsiasi strumento.
* **Viste Tabella e Bacheca Kanban auto-generate**: le colonne della tabella e le corsie della bacheca vengono generate automaticamente dalle proprietà del frontmatter (`status`, `priority`, `category`, ecc.) senza dover definire schemi di database.
* **Checkpoint Git e Rollback**: snapshot Git integrati per salvare lo stato dello spazio di lavoro e tornare indietro in sicurezza.
* **Integrazione AI / MCP sicura**: logica di lettura/scrittura condivisa tra GUI e CLI/MCP, con **blocco architetturale della cancellazione da parte dell'AI** (gli agenti possono creare, leggere, aggiornare o archiviare, ma mai eliminare file).

## 3. Ricostruzione: SettleREA 1.0.0

**SettleREA** implementa l'intero flusso in **C# .NET 10** separando il motore in `SettleREA.Core` e l'interfaccia in `SettleREA` (eseguibile portatile < 0,4 MB).

| Area | Implementato |
|---|---|
| Archivio Markdown | Cartella locale di file `.md` reali (`%LocalAppData%\NOREA\SettleREA\workspace` o cartella personalizzata) con parser/serializer YAML frontmatter e salvataggio atomico |
| Auto-Table & Auto-Kanban | Generazione automatica delle colonne tabella da tutte le proprietà trovate nei file `.md`; vista **Bacheca Kanban** raggruppabile per qualsiasi proprietà (`status`, `priority`, `category`, …) con spostamento rapido tra colonne |
| Editor & Proprietà | Editor Markdown con pannello proprietà chiave-valore inline (aggiunta/modifica/rimozione senza scrivere YAML a mano) e apertura diretta in **NotepadREA** |
| Git Checkpoints | Inizializzazione automatica repository Git, creazione checkpoint 1-clic, elenco cronologia commit e rollback sicuro di una nota o dello workspace |
| CLI & Sicurezza AI | Comandi `norea settle` (`list`, `read`, `upsert`, `set-prop`, `table`, `board`, `checkpoint`, `history`) con **divieto di cancellazione AI** by design |
