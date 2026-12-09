# PilotEars: Umbau für die Einbindung in AeroACARS (Windows)

Auftrag von Thomas (08.12.2026). Geschrieben von der AeroACARS-Seite für den
Agenten, der PilotEars baut. Erst die laufende Arbeit (CaptureBridge,
Limiter/Normalizer/Ducker) fertig machen und committen, dann dieser Umbau.

## Ziel

PilotEars bleibt ein **eigenständiges Programm** (eigenes Repo, eigene
Releases über Velopack, eigenes Fenster wie heute). Zusätzlich soll der
AeroACARS-Client (Tauri: Rust + Web-Oberfläche) PilotEars **fernsteuern**
können: Status, Start/Stopp, Presets, Werte, Pegelanzeigen. AeroACARS baut
die Tonverarbeitung nicht nach, es spricht nur mit PilotEars.

Der Nutzer soll PilotEars nicht mehr selbst öffnen müssen: AeroACARS startet
es unsichtbar im Hintergrund und bedient es aus seiner eigenen Oberfläche.

## 1. Steuerung aus dem Fenster lösen

Heute sitzt die Steuerlogik in `MainWindow.xaml.cs` (`_meterTimer`,
`_vpilotWatchTimer`, `_reconnectTimer`, vPilot/xPilot-Erkennung,
`new DiscordDucker(...)`, Neustart nach Geräteverlust). Das muss raus:

- Neue Klasse **`PilotEarsController`** (ohne WPF-Abhängigkeit), Eigentümer von
  `AudioEngine`, `DiscordDucker`, `Settings`, Presets, vPilot-Erkennung und
  Wiederverbinden. Timer über `System.Threading.Timer`/`PeriodicTimer`,
  nicht `DispatcherTimer`.
- Öffentliche Schnittstelle: `Start()`, `Stop()`, `ApplyPreset(name)`,
  `UpdateConfig(teilweise)`, `GetStatus()`, `GetDevices()`,
  `AutoDetectDiscord()`, `TestDucking()`, Ereignisse `StatusChanged`,
  `Error`, Abfrage der aktuellen Pegel.
- Thread-Sicherheit: Controller-Methoden dürfen von beliebigen Threads
  kommen (Fenster und Steuerkanal gleichzeitig); intern serialisieren.
- `MainWindow` ist danach nur noch Anzeige: liest Status vom Controller, ruft
  dessen Methoden auf. Verhalten des Fensters bleibt für den Nutzer gleich.
- Empfehlung: Controller + Audio in ein eigenes Projekt `PilotEars.Core`
  (Klassenbibliothek, `net10.0-windows`, ohne `UseWPF`), damit er ohne
  Fenster testbar ist.

## 2. Hintergrundmodus und eine Instanz

- `PilotEars.exe --headless`: kein Fenster, nur Controller + Steuerkanal
  (Tray-Symbol optional, mit „Fenster öffnen“).
- **Eine Instanz** je Benutzer (benannter Mutex). Startet man das Fenster,
  während die Hintergrund-Instanz läuft, zeigt diese ihr Fenster
  (ein Controller, nicht zwei Tonketten auf demselben Gerät).
- Fenster und AeroACARS steuern dieselbe Instanz; Änderungen von der einen
  Seite sieht die andere sofort (Ereignis `status`).
- Beenden: Befehl `shutdown` über den Kanal; AeroACARS ruft ihn nur, wenn es
  PilotEars selbst gestartet hat.

## 3. Steuerkanal (API)

- **Windows Named Pipe** `\\.\pipe\PilotEars.v1`, Zugriff nur für den
  aktuellen Benutzer (PipeSecurity/ACL). Kein HTTP-Port: keine
  Portkonflikte, keine Firewall-Abfrage, kein Zugriff von außen.
- Mehrere Clients gleichzeitig erlauben (mindestens 2).
- Format: **eine JSON-Nachricht je Zeile** (UTF-8, `\n`).
  - Anfrage: `{"id":1,"cmd":"start","args":{...}}`
  - Antwort: `{"id":1,"ok":true,"result":{...}}` oder
    `{"id":1,"ok":false,"error":{"code":"device_not_found","message":"..."}}`
  - Ereignis (ohne id): `{"event":"status","data":{...}}`

### Befehle

| cmd | args | result |
|---|---|---|
| `hello` | `{"client":"AeroACARS","clientVersion":"3.x"}` | `{"api":1,"appVersion":"1.8.0"}` |
| `getStatus` | – | Status-Objekt (unten) |
| `getDevices` | – | `{"render":[{"id","name","isDefault"}]}` |
| `start` / `stop` | – | Status |
| `getConfig` | – | alle Settings-Werte (wie `settings.json`) |
| `setConfig` | Teilmenge der Settings-Felder | neue Config; wird gespeichert |
| `listPresets` | – | `[{"name","builtIn"}]` |
| `applyPreset` | `{"name":"VATSIM"}` | neue Config |
| `autoDetectDiscord` | – | `{"deviceId","mechanism":"session"\|"device"}` |
| `testDucking` | – | `{"ok":true}` |
| `subscribeMeters` | `{"hz":15}` (max. 30, `0` = aus) | `{"ok":true}` |
| `shutdown` | – | `{"ok":true}`, danach beendet |

### Status-Objekt

```json
{"running":true,"bypass":false,"inputDeviceId":"...","outputDeviceId":"...",
 "vpilotDetected":true,"duckingActive":false,"lastError":null}
```

### Ereignisse

- `status`: bei jeder Zustandsänderung (Start/Stopp, Preset, Gerät weg, vPilot
  erkannt).
- `meters` (nur nach `subscribeMeters`): `{"inPeak","inEnv","agcGainDb",
  "limiterReductionDb","outPeak","discordLevel"}` in dB bzw. 0..1, Einheit
  dokumentieren.
- `error`: `{"code","message"}`.

### Regeln

- **Fehler und Zustände als feste Codes** (`device_not_found`,
  `device_lost`, `already_running`, `invalid_value`, …), keine übersetzten
  Texte. AeroACARS übersetzt selbst (DE/EN). `message` nur fürs Log.
- **Versionierung:** `api` ist eine Ganzzahl. Neue Felder/Befehle dürfen
  dazukommen (Client ignoriert Unbekanntes). Wer etwas Bestehendes ändert
  oder entfernt, macht `api` 2 und eine neue Pipe `PilotEars.v2`; v1 bleibt
  eine Weile parallel.
- `settings.json` bleibt die einzige Quelle der Audio-Einstellungen;
  AeroACARS speichert keine eigene Kopie.
- Werte prüfen und begrenzen (z. B. Zielpegel, Ceiling); ungültige Werte →
  `invalid_value`, nicht still übernehmen.

## 4. Auffinden und Ausliefern

- AeroACARS muss die exe finden: beim Start (bzw. durch Velopack-Hook) den
  Pfad nach `HKCU\Software\PilotEars\InstallPath` schreiben. Ersatzweise den
  Velopack-Standardpfad `%LocalAppData%\PilotEars\current\PilotEars.exe`
  dokumentieren.
- Release zusätzlich **self-contained** (ohne vorinstallierte
  .NET-10-Laufzeit), damit AeroACARS-Nutzer nichts nachinstallieren müssen.

## 5. Prüfbar machen

- Kleines Konsolenwerkzeug `tools/PipeProbe` (verbindet, `hello`,
  `getStatus`, `start`, Meter 3 s mitlesen, `stop`), damit beide Seiten den
  Kanal ohne AeroACARS testen können.
- Tests für den Controller ohne Fenster (Start/Stopp, Preset, setConfig mit
  ungültigen Werten, zwei Clients gleichzeitig, Gerät verschwindet).
- Im README einen Abschnitt „Fernsteuerung / API“ mit dieser Befehlstabelle.

## Nicht Teil dieses Umbaus

- Keine Änderung am Klang/DSP-Verhalten.
- Das Fenster bleibt vollständig nutzbar wie bisher.
- Die AeroACARS-Seite (Rust-Pipe-Client, Funk-Audio-Feld) baut die
  AeroACARS-Sitzung, sobald `api` 1 steht. Bitte bei Abweichungen von diesem
  Entwurf hier im Dokument vermerken, was anders gebaut wurde.

## Umsetzung (PilotEars-Seite, 08.12.2026)

`api` 1 steht: Branch `fix/bugs-and-net10`, Befehlstabelle und Formate im
README-Abschnitt „Fernsteuerung / Remote control (API)“. Abweichungen und
Ergänzungen zu diesem Entwurf:

- **Projekt:** `Core/PilotEars.Core.csproj` (ohne WPF) mit `PilotEarsController`,
  `PipeServer`, Tonkette und Settings. Alle Controller-Aufrufe laufen
  serialisiert auf einem eigenen MTA-Thread.
- **Config-Felder in camelCase** (`normalizerTargetDb`, `duckEnabled`, …), sonst
  dieselben Felder wie `settings.json`. Eingaben werden ohne Groß-/Kleinschreibung
  erkannt; unbekannte Felder und falsche Typen → `invalid_value`.
- **Status zusätzlich:** `state` (`off`/`running`/`reconnecting`), `preset`,
  `presetIsCustom`, `latencyMs`, `reconnectAttempts`. `lastError` ist `null`
  oder `{"code","message"}`.
- **`start` bei laufender Tonkette** → Fehler `already_running`; `stop` ist immer ok.
- **`applyPreset`** nimmt optional `"custom":true|false` (eigene Presets dürfen wie
  ein eingebautes heißen).
- **`autoDetectDiscord`** liefert zusätzlich `deviceName`.
- **`testDucking`** liefert `{"ok":true,"sessions":n}`; reagiert keine
  Discord-Sitzung → Fehler `discord_not_found`. Dauert ca. 2,5 s.
- **Reihenfolge:** Anfragen eines Clients werden strikt der Reihe nach beantwortet
  (nach dem Review: sonst konnte z. B. `stop` ein vorher gesendetes `start`
  überholen). Ein langes `testDucking` hält die folgenden Anfragen desselben Clients
  auf; Ereignisse kommen weiter. Zeilen über 1 MiB → `bad_request` und Trennung;
  wer 5 s nichts liest, wird getrennt. Neuer Fehlercode `shutting_down`.
- **Neuer Befehl `showWindow`** (öffnet das Fenster der laufenden Instanz; so
  öffnet auch ein zweiter Programmstart das Fenster).
- **`latencyMs`** wirkt ab 2.0.2 im laufenden Betrieb: Etwa 600 ms nach der letzten Änderung startet PilotEars die Audio-Kette in einer Funkpause (300 ms leise) neu, wie im Fenster. Gilt auch für `applyPreset` mit anderem Puffer.
- **Meter:** Pegel in dBFS mit Untergrenze −120 (nie unendlich),
  `limiterReductionDb` ≤ 0, `discordLevel` = verbleibende Discord-Lautstärke 0..1.
  Spitzen werden zwischen zwei Ereignissen gehalten.
- **Registry:** `HKCU\Software\PilotEars\InstallPath` (+ `ApiVersion`) schreiben
  nur installierte Versionen; Entwicklungs-Builds nur mit `--register`. Beim
  Deinstallieren wird der Schlüssel entfernt.
- **Fenster schließen:** Wurde PilotEars mit `--headless` gestartet, läuft es nach
  dem Schließen des Fensters weiter (Tray). Wurde es normal gestartet, beendet das
  Schließen PilotEars; AeroACARS sollte bei Verbindungsverlust neu verbinden bzw.
  `--headless` starten.
- **Pipe-Name ist rechnerweit:** PilotEars legt die erste Pipe-Instanz mit
  `FirstPipeInstance` an und tritt nie einer fremden Pipe bei. Sind zwei
  Windows-Sitzungen gleichzeitig aktiv, hat nur die erste PilotEars-Instanz eine
  Fernsteuerung; die zweite läuft ohne (seltener Fall).
- **Self-contained:** Befehl im README (`dotnet publish … --self-contained true`).
  Eine Release-Pipeline gibt es im Repo noch nicht; das Velopack-Packen muss diesen
  Publish-Ordner verwenden.
- **Ergänzt am 09.12.2026 (Wünsche der AeroACARS-Seite, nur neue Felder/Befehle):**
  - `setBypass {"on":bool}` → Status. A/B-Vergleich wie der Vergleichs-Knopf im
    Fenster; nur bei laufender Tonkette (sonst bleibt `bypass` false). Endet mit
    `{"on":false}`, `stop` oder wenn der Client die Verbindung trennt (ein
    abgestürzter Client lässt nie den unbearbeiteten Ton an).
  - `playTestTone` → `{"ok":true,"deviceId"}`: derselbe Gong wie „Testton“ im
    Fenster auf dem gespeicherten Ausgabegerät (≈ 0,85 s, kein `seconds`).
    Fehler `no_devices`, `device_not_found`, `start_failed`.
  - `startWithWindows` (bool) in `getConfig`/`setConfig`/`applyPreset`-Antworten.
    PilotEars setzt/entfernt nur seinen eigenen Wert „PilotEars“ unter
    `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; nicht in `settings.json`.
    Lehnt Windows ab → `internal_error`, und auch die übrigen Felder der Anfrage
    bleiben unverändert. Beim Deinstallieren wird der Eintrag entfernt.
  - `customPresets` wird per `setConfig` vollständig ersetzt (ganze Liste schicken).
  - Installationsort: `InstallPath` (voller Pfad zur exe) wie oben.
- **Prüfen:** `tools/PipeProbe`; Tests in `tests/PilotEars.Tests/ControllerTests.cs`
  (Controller ohne Fenster, Pipe mit mehreren Clients, ungültige Werte) und ein
  Hardware-Test für Start, Meter und Wiederverbinden nach Geräteverlust.
