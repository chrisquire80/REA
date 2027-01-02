# SendREA — Pilota 1 (LocalSend v2.2 mTLS su LAN privata)

> Ramo isolato `feat/sendrea-pilot` (base `main` `78e50e06d504f494e98ae3575aeaa4acfa09ed3b`). Nessun merge, tag, bump di versione o release in questa fase.

## 1. Perimetro del pilota

**SendREA** è un'implementazione indipendente in **C# 14 / .NET 10 / WinForms (`NoreaDesign 3.0`)** del **protocollo ufficiale LocalSend v2.2** (riferimento specifica `localsend/protocol` commit `62bd3406ec80d62f2ed46269cdc06c4dcc391083`, compatibilità sicurezza e DTO con **LocalSend v1.19.1**).

- **Incluso nel pilota 1**: `SendREA.Core` + `SendREA`, invio e ricezione bidirezionale di file e testo Unicode su LAN privata, mTLS obbligatorio con pinning SHA-256, discovery UDP multicast `224.0.0.167:53317` su attivazione esplicita, conferma ricezione (completa/parziale/rifiuto), PIN opzionale con rate limit, protezione percorso/staging/no-overwrite, temi Dark/Light/Alto Contrasto.
- **Esplicitamente rinviato a fasi successive**: QR/Web (*Share via link*), integrazione in `NoreaLauncher` / `NoreaCli` / MCP, preferiti persistenti e invio ricorsivo di cartelle.

## 2. Scelta HTTP/TLS: ASP.NET Core Kestrel (`Microsoft.AspNetCore.App`)

È stato scelto **Kestrel** nativo di .NET 10 invece di implementare HTTP/TLS manualmente:
- Stack TLS 1.2/1.3 e mTLS supportato e aggiornato da Microsoft tramite Windows Schannel.
- **Zero pacchetti NuGet esterni** aggiunti e **0 vulnerabilità** su tutti i 20 progetti della soluzione.
- Nessun servizio residente, nessuna modifica automatica al firewall, nessuna dipendenza cloud.

### Peso del pacchetto pilota standalone (`win-x64`)

| Modalità di pubblicazione | `SendREA.exe` | Cartella totale | Archivio ZIP | Prerequisiti |
| --- | ---: | ---: | ---: | --- |
| **Framework-dependent** (`PublishSingleFile=true`) | **0,92 MB** (968.137 byte) | 0,93 MB | **0,43 MB** (447.581 byte) | .NET 10 Desktop + ASP.NET Core 10 Runtime |
| **Self-contained** (`PublishSingleFile=true`) | **149,48 MB** (156.739.334 byte) | 149,86 MB | **59,43 MB** (62.315.093 byte) | Zero runtime esterni |

## 3. Protocollo, sicurezza e lesson learned da GHSA-hxmj-fjxh-v795

- **Endpoint implementati** (tutti sotto `/api/localsend/v2/`, esclusivamente HTTPS mTLS):
  - `GET /info`
  - `POST /register` (body max `16 KB`)
  - `POST /prepare-upload` (body max `1 MB`, supporto `?pin=...`, HTTP `200`/`204`/`400`/`401`/`403`/`409`/`413`/`429`/`507`)
  - `POST /upload?sessionId=...&fileId=...&token=...` (HTTP `200`/`400`/`403`/`409`/`413`/`422`/`500`/`507`)
  - `POST /cancel?sessionId=...` (HTTP `200`/`403`)
- **Nessun listener web condiviso**: seguendo l'advisory [GHSA-hxmj-fjxh-v795](https://github.com/localsend/localsend/security/advisories/GHSA-hxmj-fjxh-v795), il server nativo impone sempre `ClientCertificateMode.RequireCertificate` su ogni connessione. Non esiste alcuna modalità browser che indebolisca l'autenticazione dei peer.
- **Identità e pinning**:
  - Certificato self-signed **RSA-2048** (`CN=LocalSend User`, EKU `ServerAuth + ClientAuth`), persistenza locale opzionale cifrata con Windows DPAPI (`crypt32.dll`), fingerprint SHA-256 esadecimale maiuscolo sui byte DER (identico a LocalSend v1.19.1).
  - La discovery UDP **non conferisce fiducia**: ogni peer nasce `Non verificato`; il campo `fingerprint` dichiarato in JSON deve coincidere esattamente con il certificato mTLS reale (campi vuoti o discordanti vengono rifiutati con `403`).
  - La prima associazione richiede autorizzazione esplicita; qualsiasi cambio di certificato dopo il pairing blocca immediatamente la connessione.
  - Nessuna disabilitazione globale TLS, nessun fallback HTTP, nessun redirect né proxy.
- **Avvio offline e perimetro LAN**:
  - Nessuna porta TCP/UDP aperta all'avvio. Ascolto e discovery solo dopo azione esplicita su un'interfaccia IPv4 privata (RFC 1918; loopback ammesso solo nei test isolati). Arresto effettivo con rilascio delle porte alla disattivazione/chiusura.
- **Protezione trasferimenti e file (`SendPathGuard`)**:
  - Conferma obbligatoria in ricezione con mittente, fingerprint mTLS verificato, nomi, dimensioni, destinazione e accettazione parziale.
  - PIN opzionale confrontato in tempo costante (`FixedTimeEquals`) con rate limit per IP (`429` dopo 5 tentativi falliti/minuto).
  - Token casuali da 32 byte monouso con scadenza, legati a `(sessionId, fileId, fingerprint, IP)`.
  - Validazione nomi semplici (rifiuto traversal `..`, separatori, unità/ADS `:`, UNC, caratteri di controllo, spazi/punti finali e nomi riservati Windows).
  - Blocco reparse point/junction lungo tutta la catena degli antenati, pin Win32 della directory senza `FILE_SHARE_DELETE`, staging esclusivo `CREATE_NEW` `.part`, promozione atomica `SetFileInformationByHandle(FileRenameInfo, ReplaceIfExists=false)` (mai sovrascrive né cancella file preesistenti), cleanup dei soli temporanei propri via `MarkHandleDeleteOnClose`.
  - Verifica lunghezza e SHA-256 quando dichiarato (`422` su mismatch); se assente viene indicato esplicitamente `Solo lunghezza verificata` senza inventare hash.
  - Nessun token, PIN o testo dei messaggi nei log (`SendSafeLog`). Nessuna apertura automatica di file né accesso automatico agli appunti.

## 4. Benchmark (`NOREA.Benchmarks sendrea`, loopback mTLS)

Trasferimento sintetico end-to-end su `127.0.0.1` con Kestrel TLS 1.3 mTLS, calcolo SHA-256, pinning Win32 e promozione atomica:

| Dimensione file | Tempo | Throughput | RAM picco (Working Set) | Esito |
| ---: | ---: | ---: | ---: | --- |
| **1 MB** (include handshake iniziale mTLS) | 206 ms | 4,8 MB/s | 67 MB | `True` |
| **100 MB** | 583 ms | **171,2 MB/s** | **76 MB** | `True` |

Avvio UI `--export-preview`: freddo **2.255 ms**, caldo **2.063 ms**.

## 5. Matrice di collaudo e confini di interoperabilità

Tutti i test automatici operano esclusivamente su **loopback / porte effimere / file sintetici** (nessun traffico verso dispositivi personali o LAN reale):

- **Protocollo bidirezionale** (`SendReaProtocolTests`): testo Unicode (`"Ciao città € 🚀"` inline HTTP `204`), file vuoto / piccolo / 5 MB / nome Unicode, SHA-256 identici e originali intatti, accettazione parziale, rifiuto (`403`), PIN errato (`401`) e rate limit (`429`), sessione concorrente (`409`), spoof `/register` (`403`), rilascio porta TCP dopo `StopAsync()`, assenza segreti nei log.
- **Sicurezza e storage** (`SendReaSecurityAndStorageTests`): cert client assente bloccato da mTLS, cert server cambiato dopo pairing bloccato, rifiuto esplicito prima associazione, metadata JSON oltre limite (`413`), nomi non validi e junction antenata, checksum errato (`422`), flusso eccedente (`413`), collisione a metà commit (`409` con preesistente intatto e `.part` rimosso), SHA-256 mancante (`LengthOnlyVerified`), token riutilizzato/errato/scaduto (`403`), upload troncato (`400`), `/cancel`, rilascio effettivo porta UDP dopo `Stop()`.
- **UI STA** (`SendReaUiTests`): avvio strettamente Offline, cambio vista `Alt+1`/`Alt+2`, card dispositivi senza sovrapposizioni, accessibilità, temi Dark / Light / Alto Contrasto, nessuna azione automatica su clipboard o file.

> **Nota esplicita su interoperabilità reale**: il binario ufficiale **LocalSend v1.19.1** non è installato localmente (nessun file esterno è stato scaricato senza conferma). I test attuali validano il protocollo v2.2/v1.19.1 **tra due istanze isolate di SendREA su loopback**. Il collaudo di interoperabilità con il **client ufficiale LocalSend v1.19.1** e su **dispositivi Android/iOS reali (es. Pixel)** **non è ancora stato eseguito** e costituisce una verifica separata dopo la revisione del pilota.
