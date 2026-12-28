# Slack Installer (`Store Installer`): analisi statica PE e ricostruzione clean-room (`SlackREA`)

## 1. Input e metodo — analisi statica PE di `Slack_Installer.exe`

| Elemento | Valore rilevato |
|---|---|
| Binario analizzato | `Slack_Installer.exe` (stub web Microsoft Store) |
| Dimensione | `813.088` byte (`0,78 MB`) |
| SHA-256 | `F7316A73526B7E00C06DB085C9F36E3481B0AAE8FE714B342F46433F5870CE16` |
| Prodotto / Versione | `Store Installer` · `22609.1501.4.0+2ee876db97d84a09e734c9def92bfc09c32ab513` |
| Azienda / Firma | `Microsoft Corporation` — Authenticode **Valid** (`CN=Microsoft Corporation`, `Microsoft Marketplace CA G 023`, timestamp `Microsoft Time-Stamp PCA 2010`, cert table `29.216` byte a `0xBF600`) |
| Formato PE | **PE32** (`0x010B`), x86 (`0x014C`), sottosistema Windows GUI (`2`), 3 sezioni |
| Entropia globale | `6,86` (`.text`: raw `0xB0A00`, entropia `6,81`; `.rsrc`: raw `0xE800`, entropia `7,92`; `.reloc`: raw `0x200`, entropia `0,10`) |
| Runtime | **.NET Framework 4.7.2** (`CLR v4.0.30319`, header CLR `72` byte a `0x2008`, unica DLL importata: `mscoree.dll`) |
| Hardening PE | `DllCharacteristics = 0x8560` (`HIGH_ENTROPY_VA`, `ASLR`, `DEP/NX`, `NO_SEH`, `TERMINAL_SERVER_AWARE`); CFG non applicato (IL managed) |
| Manifest UAC | `StoreInstaller.App`, `requestedExecutionLevel="asInvoker"` (`uiAccess="false"`), nessuna elevazione richiesta |

L'analisi è stata eseguita in sola lettura sui metadati PE, sulle sezioni, sugli import, sulla firma PKCS#7 e sulle stringhe ASCII/UTF-16LE, senza eseguire il binario.

### Architettura osservata dello stub
1. **Zero codice Slack nel binario**: nessuna stringa `Slack` o `ProductId` in chiaro nel PE.
2. **Tagging dinamico in Authenticode**: Microsoft incorpora i metadati dell'app (`ProductId`, `CampaignId`, `CatalogId`) nei marcatori **`MSStoreTag001`** (`0xC0CEB`) e **`MSStoreDynTag001`** (`0xC48EB`) negli attributi non autenticati della firma PKCS#7, mantenendo la stessa firma Microsoft valida per ogni app distribuita dallo Store.
3. **Flusso di installazione osservato**: carica `StoreWinMd` (`EnsureStoreWinMdLoadedAsync`), verifica eventuali blocchi di policy (`IsStoreBlockedByPolicyAsync`), interroga il catalogo (`FindPackageInCatalogAsync`) e avvia il download tramite Store Agent (`BeginStoreAgentDownload` / UI `MiniPDP`) oppure reindirizza allo Store (`RedirectToStore` / `OpenStore`).

## 2. Architettura del client desktop Slack di riferimento

Il client desktop Slack su Windows è un'applicazione **Electron / Chromium** (tipicamente ~300–400 MB su disco e ~350–600 MB di RAM in uso). Le funzionalità core di riferimento sono:
* Organizzazione in **workspace** con canali pubblici (`#`), canali privati e messaggi diretti (`@DM`).
* **Thread** annidati per mantenere ordinata la conversazione principale.
* **Reazioni emoji**, **messaggi fissati (pin)**, **stato di presenza** e **allegati / snippet**.
* **Ricerca con modificatori** (`in:#canale`, `from:@utente`, `has:pin`, `has:attachment`, `has:thread`, `!esclusione`).
* Integrazione esterna opzionale via **Incoming Webhooks** e **Slack Web API** (`auth.test`, `conversations.list`, `conversations.history`, `chat.postMessage`).

## 3. Ricostruzione clean-room: `SlackREA`

**SlackREA** è sviluppato interamente da zero in **C# 14 / .NET 10 WinForms (`NoreaDesign 3.0`)**, senza Electron/Chromium e senza codice o asset di terzi.

| Area | Implementato |
|---|---|
| Motore `SlackREA.Core` | Libreria `net10.0` a **zero dipendenze NuGet esterne**; archivio JSON atomico (`.tmp` + `File.Replace` con `.bak`) in `%LocalAppData%\NOREA\SlackREA\workspace.json` (sovrascrivibile via `SLACKREA_WORKSPACE_PATH`). |
| Sicurezza credenziali | Token Slack Bot (`xoxb-...`) e URL Incoming Webhook cifrati localmente con **Windows DPAPI** (`crypt32.dll`, `CRYPTPROTECT_UI_FORBIDDEN`, entropia `NOREA.SlackREA.v1`, prefisso `dpapi:`). Nessun segreto in chiaro su disco, log o UI (solo mascheramento). |
| Modalità ibrida | **Local-first** subito utilizzabile offline + connettore opzionale **Slack Webhook & Web API** (`auth.test`, `conversations.list`, `conversations.history`, `chat.postMessage` con `thread_ts` e deduplicazione per `RemoteTs`). |
| Interfaccia `NoreaDesign 3.0` | Sidebar canali/DM e presenza, timeline owner-drawn con reazioni/pin/contatore thread, composer multiline con allegati e toggle invio a Slack, drawer destro comprimibile (**Thread**, **Ricerca**, **Fissati**), temi Scuro / Chiaro / Alto Contrasto WCAG AAA e accessibilità tastiera completa. |
| CLI & MCP sicuri | Comandi `norea slack` (`channels`, `create-channel`, `read`, `post`, `search`, `export`) con blocco esplicito di `delete`/`rm`/`remove`; strumenti MCP `norea_slack_list_channels`, `norea_slack_read_messages`, `norea_slack_post_message`, `norea_slack_search`. |
