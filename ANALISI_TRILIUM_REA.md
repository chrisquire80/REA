# Trilium Notes 0.108.0: analisi e ricostruzione (TriliumREA)

## 1. Input e metodo

| Elemento | Valore |
|---|---|
| Binario analizzato | `trilium.exe` (distribuzione portatile `trillium`) |
| Prodotto e versione | Trilium Notes 0.108.0 (Trilium Notes Team) |
| Dimensione binario | 250.062.496 byte (~238,5 MB) |
| Archivio applicazione | `resources\app.asar` (149.513.797 byte, ~142,6 MB) + `app.asar.unpacked` |
| Ingombro totale pacchetto | 494,0 MB (runtime Electron 45.4.1 / Chromium + locale packs) |
| SHA-256 (`trilium.exe`) | `1910b2305088c9338b2aa0afcc3fed70e075bc3f13ea6886c74158ace5750705` |
| Formato | PE32+ (`0x020B`), AMD64 (`0x8664`), sottosistema Windows GUI, 15 sezioni |
| Hardening PE | ASLR attivo, DEP/NX attivo, Control Flow Guard (CFG) attivo (`0xC160`) |
| Script inclusi | `trilium-portable.bat`, `trilium-safe-mode.bat`, `trilium-no-cert-check.bat` |

La ricognizione locale ha letto i metadati PE, le caratteristiche di sicurezza e la struttura del pacchetto originale. Nessun codice sorgente, asset grafico o componente Electron/Chromium del prodotto originale è stato riutilizzato.

## 2. Comportamento e architettura osservata

Trilium Notes è una knowledge base personale gerarchica orientata a basi di conoscenza di grandi dimensioni:
* Organizza le note in un **albero gerarchico a profondità arbitraria**, con tipologie distinte (testo/Markdown, codice con linguaggio, cartella/raccoglitore, note giornaliere del diario).
* Supporta **attributi strutturati** (etichette `#tag`, coppie `#chiave=valore` e relazioni `~relazione=target`) con ereditarietà dalle note genitore.
* Collega le note tra loro con **wiki-link** (`[[Titolo]]`) e traccia automaticamente i **backlink** in ingresso.
* Offre **ricerca full-text istantanea**, **diario giornaliero** (`Anno / Mese / Giorno`), **cronologia revisioni**, **protezione crittografica** delle note sensibili e import/export in Markdown/HTML.
* Il runtime Electron originale richiede circa 494 MB su disco e tempi di avvio e consumo RAM propri di Chromium.

## 3. Ricostruzione: TriliumREA 1.0.0

**TriliumREA** è sviluppato interamente da zero in **C# .NET 10 WinForms** seguendo il design system **NoreaDesign**, con il motore della knowledge base separato in `TriliumREA.Core` (zero dipendenze esterne, zero Electron/Chromium).

| Area | Implementato |
|---|---|
| Motore Vault | Archivio JSON atomico (`.tmp` + `File.Replace` con backup), albero gerarchico illimitato, cestino con ripristino, note fissate e ordinamento |
| Tipologie & Diario | Note `Testo` (Markdown), `Codice` (con linguaggio e font monospace), `Cartella` (Book) e `Diario` con creazione automatica `Diario / Anno / Mese / Giorno` (`Ctrl+D`) |
| Attributi & Wiki-link | Etichette `#tag`, coppie `#chiave=valore`, relazioni `~rel=target`, ereditarietà dagli antenati, link `[[Titolo]]` e pannello backlink cliccabili |
| Sicurezza & Revisioni | Cifratura reale **AES-256-GCM** con derivazione **PBKDF2-SHA256** (100.000 iterazioni) per note protette; cronologia revisioni automatica con ripristino |
| Ricerca & CLI | Ricerca full-text istantanea con filtri (`#tag`, `type:`, `pinned:`, `protected:`, `!esclusione`) + comandi CLI `norea notes` (`list`, `search`, `add`, `show`, `daily`) |
| Integrazione Suite | Apertura di qualsiasi nota direttamente in **NotepadREA**, import/export Markdown e HTML, tema Scuro/Chiaro `NoreaDesign` |
