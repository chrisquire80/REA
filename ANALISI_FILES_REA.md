# Files App 4.3 (`files-community/Files`): analisi e ricostruzione (FilesREA)

## 1. Riferimento e metodo

| Elemento | Valore |
|---|---|
| Prodotto di riferimento | **Files** (`files-community/Files`, v4.3) |
| Licenza originale | MIT (open-source community) |
| Stack originale | WinUI 3 / Windows App SDK / pacchetto MSIX |
| Segnalazione | Articolo XDA Developers (*"I found a free open-source app that makes Windows File Explorer feel ancient"*) |
| Approccio NOREA | Ricostruzione *clean-room* da zero in C# .NET 10 WinForms con `NoreaDesign`, senza Windows App SDK né codice o asset del progetto originale |

## 2. Architettura e funzionalità chiave osservate

Files modernizza la navigazione del filesystem Windows superando i limiti di Esplora File classico tramite:
* **Navigazione Multi-Tab e Dual-Pane**: più schede aperte contemporaneamente e vista a doppio pannello affiancato all'interno della stessa scheda per confrontare, copiare e spostare file senza aprire più finestre.
* **File Tags colorati**: etichette personalizzabili assegnabili a file e cartelle senza duplicarli, con navigazione trasversale per tag nella barra laterale.
* **Command Palette (`Ctrl+Shift+P`)**: accesso rapido da tastiera a tutte le azioni del file manager.
* **Anteprima rapida (Preview Pane)**: ispezione immediata di file testuali, codice, immagini e metadati.
* **Integrazione archivi e sviluppatori**: compressione/estrazione ZIP nativa, stato Git nella cartella e apertura rapida nel terminale o nell'editor.

## 3. Ricostruzione: FilesREA 1.0.0

**FilesREA** è sviluppato interamente da zero in **C# .NET 10 WinForms** seguendo `NoreaDesign`, con logica di filesystem, tag e archivi separata in `FilesREA.Core` (zero dipendenze esterne).

| Area | Implementato |
|---|---|
| Navigazione | Schede multiple (`Ctrl+T` / `Ctrl+W`), **Doppio pannello** (`F3`) con copia/sposta diretta tra pannelli (`F5` / `F6`), cronologia Indietro/Avanti/Su, filtro istantaneo e sidebar Accesso Rapido + Unità |
| File Tags | Archivio atomico JSON (`%LocalAppData%\NOREA\FilesREA\tags.json`), tag colorati predefiniti e personalizzati, assegnazione multi-tag e vista filtrata per tag |
| Command Palette & Preview | Command Palette (`Ctrl+Shift+P`) per tutte le azioni + pannello Anteprima rapida (`Spazio`) per immagini, testo/codice, metadati e calcolo SHA-256 |
| Archivi & Git | Compressione/estrazione `.zip` integrata (`System.IO.Compression`) e rilevamento stato Git locale (`M`, `A`, `?`, `D`) |
| Integrazione Suite | Apertura diretta in **NotepadREA**, apertura terminale nella cartella corrente e comando CLI `norea files` (`ls`, `tags`, `tag`, `untag`, `tagged`, `zip`, `unzip`) |
