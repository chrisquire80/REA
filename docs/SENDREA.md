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

## 5. Hardening del pilota 1 (revisione PR #21)

1. **Consenso, PIN ed esito effettivo**:
   - Selezione vuota in ricezione (`accepted.Count == 0`) rifiutata con **HTTP `403`** (mai `204`).
   - **HTTP `204`** riservato esclusivamente ai messaggi testuali inline realmente accettati per intero; il client rifiuta qualsiasi `204` inatteso su file non testuali (`Failed`, mai `Completed`).
   - Esito tracciato distintamente tra accettati, rifiutati, confermati, falliti e **incerti** (`TransferItemStatus.Uncertain` su perdita risposta/timeout dopo invio body).
   - Lato mittente la conferma HTTP `2xx` viene registrata come **`LocalSha256Sent`** (SHA-256 locale inviato, non riverificato indipendentemente lato remoto); lato ricevente **`Sha256Verified`** dopo verifica effettiva del flusso ricevuto.
   - Protezione PIN separata tra **PIN ricezione** (`_txtReceivePin` in vista *Ricevi*) e **PIN destinatario** (`_txtTargetPin` in vista *Invia*); impossibile attivare `Richiedi PIN` con PIN vuoto (`TryConfigureReceivePin` e rifiuto server `403` anche su configurazione forzata vuota).
2. **Sessioni, annullamento sincronizzato e timeout**:
   - Scadenze reali su attesa conferma (`PendingDecisionTimeout`, HTTP `408`), sessione inattiva (`SessionIdleTimeout`), TTL token (`TokenTtl`), upload (`UploadTimeout`) e cancel di recupero (`CancelTimeout`).
   - Reaper periodico (`PeriodicTimer`) + cleanup su eccezioni/disconnessioni senza attendere un altro upload.
   - Ref-counting sugli upload attivi (`ActiveUploadCount`) e rilascio differito di `CancellationTokenSource` (zero `ObjectDisposedException` su race con `/cancel` o `StopAsync`).
   - Gate atomico sotto lock immediatamente prima di `PromotePinnedStagingHandle`: annullamento prima del commit → nessun file finale promosso; annullamento dopo il commit → file integro.
3. **File autorizzati e perimetro fisico (`SendPathGuard`)**:
   - Lato mittente: handle verificato in sola lettura (`FILE_SHARE_READ`, rifiuto reparse point negli antenati/target) mantenuto aperto tra calcolo SHA-256 e upload streaming, con controllo di identità fisica/timestamp/dimensione prima della trasmissione e verifica SHA-256 incrementale durante lo stream.
   - Lato ricevente: validazione e pinnaggio dell'intera catena degli antenati dalla radice del volume **prima** di creare cartelle mancanti; identità fisica `(VolumeSerialNumber, FileIndex, CanonicalPath)` della radice salvata alla conferma e riverificata in `HandleUploadAsync` e prima del commit.
   - Verifica esplicita dell'esito di `SetFileInformationByHandle(FileDispositionInfo)` in `TryMarkHandleDeleteOnClose`; in caso di errore nessun `File.Delete` via percorso non verificato e segnalazione esplicita del `.part` residuo nei log e nella cronologia.
4. **LAN selezionata e modalità Offline**:
   - Policy unica `LanScopePolicy` basata su IP e maschera IPv4 dell'interfaccia selezionata (loopback-only nei test) applicata a discovery UDP, aggiunta manuale, server in ingresso e client in uscita; rifiuto di altre subnet private e VPN non selezionate.
   - Binding esplicito del socket in uscita sull'interfaccia selezionata tramite `SocketsHttpHandler.ConnectCallback`.
   - Passaggio a **Offline** con cancellazione di invii attivi e registrazioni in background, blocco immediato di nuovi invii e attesa effettiva di shutdown (`StopAsync`).
   - Limiti su numero massimo di peer (`MaxDiscoveredPeers`), registrazioni concorrenti (`MaxConcurrentRegistrations`) e dimensione delle risposte JSON lette dal client (`/info`, `/register`, `/prepare-upload`).
5. **Rifiniture residue su timeout, esiti incerti e lifecycle**:
   - **Timeout sui body bloccati**: `PrepareUploadTimeout` (default `70 s`) copre attesa conferma + lettura JSON; `bodyReadCts` (`RequestTimeout`) copre anche una risposta `/prepare-upload` bloccata dopo gli header HTTP `200`; il server applica `RequestTimeout` (HTTP `408`) alla lettura dei body JSON su `/register` e `/prepare-upload`.
   - **Esiti incerti e contabilità completa dei batch**: messaggio inline interrotto dopo invio del body → `TransferItemStatus.Uncertain` (mai elenco `Items` vuoto); annullamento/Offline dopo il flush completo di tutti i byte di un file → `Uncertain` per il file in attesa di conferma; qualsiasi arresto anticipato nel ciclo di upload registra esplicitamente tutti i file residui (`Rejected` o `Cancelled`).
   - **Lifecycle serializzato e drain completo**: `ActiveHandlerCount` copre sia `HandlePrepareUploadAsync` sia `HandleUploadAsync` (zero race/dispose prematuri di `Cts` contro reaper, `/cancel` o `StopAsync`); `LocalSendClient` traccia anche chiamate dirette (`WaitForInFlightAsync`); `SendReaNode` serializza `StartAsync`/`StopAsync`/`DisposeAsync` con `_lifecycleLock`, sostituisce i task di registrazione non limitati con un **pool fisso + coda `Channel` limitata** (`MaxRegistrationQueueSize`, coalescing per endpoint e scarto su saturazione), blocca nuovi invii/registrazioni dall'inizio di `StopAsync` (prima del lock e dello shutdown del listener) ed evita il dispose di `nodeCts` finché eventuali task ritardatari non hanno drenato; `MainForm.FormClosing` arresta il nodo fuori dal thread UI per evitare deadlock sul `SynchronizationContext`.
   - **Timeout imposto su handler non cooperativo**: `HandlePrepareUploadAsync` attende `decisionTask.WaitAsync(decisionCts.Token)` (osservando eventuali eccezioni residue) e applica `_trustStore.AuthorizePeer(...)` solo sotto `_sessionLock` dopo aver confermato che la sessione non è scaduta né annullata — ogni decisione o trust tardivo viene ignorato.

## 6. Matrice di collaudo e confini di interoperabilità

### 6.1 Test sintetici superati (esclusivamente loopback / file temporanei)

Tutti i test automatici operano su **loopback / porte effimere / file sintetici** (nessun traffico verso dispositivi personali o LAN reale) — **334/334 test** totali della soluzione (inclusi i nuovi test su raffica di annunci con coda limitata/stop immediato e handler di conferma non cooperativo):

- **Protocollo bidirezionale** (`SendReaProtocolTests`): testo Unicode (`"Ciao città € 🚀"` inline HTTP `204`), file vuoto / piccolo / 5 MB / nome Unicode, SHA-256 identici e originali intatti, accettazione parziale, rifiuto (`403`), PIN errato (`401`) e rate limit (`429`), sessione concorrente (`409`), spoof `/register` (`403`), rilascio porta TCP dopo `StopAsync()`, assenza segreti nei log.
- **Sicurezza e storage** (`SendReaSecurityAndStorageTests`): cert client assente bloccato da mTLS, cert server cambiato dopo pairing bloccato, rifiuto esplicito prima associazione, metadata JSON oltre limite (`413`), nomi non validi e junction antenata, checksum errato (`422`), flusso eccedente (`413`), collisione a metà commit (`409` con preesistente intatto e `.part` rimosso), SHA-256 mancante (`LengthOnlyVerified`), token riutilizzato/errato/scaduto (`403`), upload troncato (`400`), `/cancel`, rilascio effettivo porta UDP dopo `Stop()`.
- **Hardening deterministico** (`SendReaHardeningTests`): selezione vuota (`403`), `204` inatteso su file binario rifiutato, PIN richiesto ma vuoto rifiutato (`TryConfigureReceivePin` e server `403`), scadenza automatica sessione inattiva e attesa conferma (`408`) senza altro upload, `/cancel` esattamente prima della promozione vs dopo commit, sostituzione sorgente dopo hash (blocco OS `FILE_SHARE_READ` + rilevazione in share-write), destinazione sostituita tra conferma e upload (`403`), cleanup `.part` fallito segnalato esplicitamente senza delete insicura, switch Offline durante upload, rifiuto altra subnet privata (`LanScopePolicy`), risposta JSON server oltre limite, timeout su risposta `/prepare-upload` bloccata dopo gli header e su body `/register` lento (`408`), esito `Uncertain` su caduta dopo invio body (file e testo inline) con contabilità completa dei file residui del batch, stress lifecycle `prepare-upload` vs `StopAsync` / reaper e `Start`/`Stop` concorrenti, raffica di 60 annunci + 20 duplicati con registrazioni bloccate (coda limitata, task fissi, blocco immediato allo `StopAsync`), handler di conferma non cooperativo che ignora il `CancellationToken` (timeout `408`, trust/cronologia tardivi ignorati e ripartenza pulita di nuova sessione).
- **UI STA** (`SendReaUiTests`): avvio strettamente Offline, cambio vista `Alt+1`/`Alt+2`, separazione/validazione PIN ricezione vs destinatario, card dispositivi senza sovrapposizioni, accessibilità, temi Dark / Light / Alto Contrasto, nessuna azione automatica su clipboard o file.

### 6.2 Interoperabilità ufficiale con `LocalSend-CLI 1.19.1` (non ancora collaudata)

- **Verifica integrità eseguita**: il binario ufficiale `LocalSend-CLI-1.19.1-windows-x86-64.exe` ([release v1.19.1](https://github.com/localsend/localsend/releases/tag/v1.19.1)) è stato scaricato in cartella temporanea esterna al repository, verificato prima dell'avvio (**`9.809.640` byte**, SHA-256 **`c71f51513174a3063fc29ad442b644816636131ac00ab0adb85beae131994c45`**, `--version` → `localsend-cli 1.19.1`), **mai eseguito in modalità di rete** e successivamente **rimosso** dal percorso temporaneo.
- **Motivo dello stop (nessun test live ancora eseguito)**: dall'ispezione di `--help` e del sorgente ufficiale `localsend/localsend@v1.19.1` (`cli/src/storage/config.rs`, `cli/src/app/mod.rs`, `cli/src/app/headless.rs`):
  - `config.toml` (`#[serde(deny_unknown_fields)]`) accetta solo `alias`, `port` e `destination`: **nessun modo per disattivare la discovery UDP multicast (`224.0.0.167:53317` + IPv6) o lo scan subnet** né per vincolare il bind a `127.0.0.1`.
  - La CLI **non supporta PIN** né in ricezione (`pin: None`) né in invio (`401` gestito come `"PIN required (not supported by the CLI)"`).
  - L'invio headless (`send --to <IP>`) usa porta fissa `53317`; la ricezione con conferma (`Y/N/P`) richiede TTY interattiva (`ratatui`).
  - **Windows Sandbox** non è disponibile sull'host attuale; per evitare qualsiasi traffico verso la LAN reale o il Pixel, il collaudo ufficiale (SendREA ↔ `LocalSend-CLI 1.19.1` e dispositivi reali Android/iOS) resta **rinviato a una VM Windows isolata senza scheda di rete esterna**.
