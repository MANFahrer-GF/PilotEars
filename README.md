# PilotEars

**Echtzeit-Audio-Polishing für VATSIM vPilot / xPilot · Real-time audio polishing for VATSIM vPilot / xPilot**

[🇩🇪 Deutsch](#-deutsch) · [🇬🇧 English](#-english)

![PilotEars Screenshot](docs/screenshot.png)

---

## 🇩🇪 Deutsch

PilotEars sitzt zwischen vPilot/xPilot und deinem Headset. Es gleicht leise und laute Piloten an, kappt plötzliche Peaks, kann ATC-Audio im Panorama platzieren und senkt Discord automatisch wenn ATC spricht — damit du auf VATSIM fliegen kannst ohne dass dir bei jedem Funkspruch das Trommelfell wegfliegt.

**Keine Treiber, keine virtuellen Kabel** — nutzt Windows WASAPI-Loopback.

### Features

- **Normalisierung (AGC)** — leise Piloten hoch, laute runter. Default-Ziel -18 dB (Broadcast-Standard).
- **Brick-Wall-Limiter** — Peak-Ceiling mit optionalem Look-ahead. Keine Knacker bei Schreiern.
- **Panorama** — ATC frei von links nach rechts platzieren.
- **Discord Auto-Ducking** — automatische Mechanik-Wahl: spielt Discord auf demselben Gerät wie der PilotEars-Ausgang, wird per-App-Volume gesenkt; auf separatem Gerät (z.B. Anker, Jabra, Yealink) wird der Geräte-Master gemutet/abgesenkt. Discord wird **niemals** in den PilotEars-Output gemischt — kein doppeltes Discord.
- **Live-Pegel-Anzeigen** — Eingang / AGC-Gain / Ausgang / Discord, 30 fps live.
- **Vier Presets + eigene** — VATSIM (empfohlen, Katie-Referenz-Werte), Live (Low-Latency), Aggressive, Minimal. Eigene speichern mit dem +-Knopf.
- **DE/EN** — komplett lokalisiert.

### Schnellstart

1. **Ungenutztes Render-Gerät identifizieren** in Windows-Sound — irgendein Gerät das du nicht aktiv hörst (Realtek Digital Output, ungenutztes HDMI, ausgeschalteter Bluetooth-Speaker).
2. **vPilot → Settings → Audio → Speaker Device** → dieses ungenutzte Gerät wählen.
3. **PilotEars starten.** Einstellen:
   - **Quelle** = das ungenutzte Gerät aus Schritt 1
   - **Ausgabe** = dein echtes Headset / Lautsprecher
   - **VATSIM**-Preset klicken
4. **Start klicken.** vPilot-Audio fließt jetzt normalisiert + limitiert in dein Headset.

Für Discord-Ducking: Discord öffnen, irgendein Sound abspielen, **„Auto"**-Knopf neben dem Discord-Quelle-Dropdown klicken. PilotEars erkennt Discords Gerät automatisch und konfiguriert das Ducking. Mit **„Ducking testen"** verifizierst du dass Discord hörbar leiser wird.

Der **„?"-Knopf** in der App öffnet einen ausführlichen Help-Dialog in DE/EN.

### Voraussetzungen

- Windows 10 / 11
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- vPilot oder xPilot
- Zwei verschiedene Audio-Render-Geräte

### Selbst kompilieren

```powershell
dotnet build PilotEars.csproj -c Release
dotnet test tests/PilotEars.Tests          # Hardware-Tests zusätzlich mit $env:PILOTEARS_HW = "1"
# Release ohne vorinstalliertes .NET (für AeroACARS-Nutzer):
dotnet publish PilotEars.csproj -c Release -r win-x64 --self-contained true
```

Output: `bin/Release/net10.0-windows/win-x64/publish/PilotEars.exe`

Aufbau: `Core/` enthält Tonkette, Discord-Ducking, Einstellungen und den `PilotEarsController` (ohne WPF, ohne Fenster testbar); das Fenster ist nur Anzeige. Fernsteuerung siehe [Fernsteuerung / API](#fernsteuerung--remote-control-api).

### Warum es das gibt

VATSIM-Funk ist ungefiltert. Piloten senden mit allem zwischen -40 dB (Geflüster) und voller Übersteuerung (Schreier). Bei jedem Funkspruch am Lautstärkeregler zu drehen ist nervig. PilotEars macht das automatisch während du fliegst.

Inspiriert von Katies *KatiePilot Audio Normaliser* (closed-source-Binary) — gleiche Problemdomäne, komplett eigene Implementierung, mit Zusatzfeatures (Discord-Ducking, Pan, Presets, Live-Meter, Lokalisierung).

### Lizenz

MIT — siehe [LICENSE](LICENSE).

---

## 🇬🇧 English

PilotEars sits between vPilot/xPilot and your headset. It normalises quiet and loud pilots to a consistent level, hard-caps sudden peaks, optionally pans the radio audio, and automatically ducks Discord when ATC is speaking — so you can fly on VATSIM with Discord open and never get blasted out of your chair.

**No drivers, no virtual cables** — uses Windows WASAPI loopback.

### Features

- **Normalizer (AGC)** — quiet pilots come up, loud ones come down. Target -18 dB by default (broadcast standard).
- **Brick-wall limiter** — peak ceiling with optional look-ahead. No clicks on screamers.
- **Pan** — place ATC anywhere from full-left to full-right.
- **Discord auto-ducking** — auto-picks the mechanic: if Discord plays on the same device as PilotEars's output, per-app Windows volume is ducked; if it plays on a separate device (e.g. Anker, Jabra, Yealink speakerphone), that device's master is muted/lowered. Discord audio is **never** mixed into PilotEars's output — no double Discord.
- **Live level meters** — input / AGC gain / output / Discord, all live at 30 fps.
- **Four presets + custom presets** — VATSIM (recommended, Katie reference values), Live (low-latency), Aggressive, Minimal. Save your own with the `+` button.
- **DE / EN** — fully localized.

### Quick start

1. **Pick an unused render device** in Windows Sound — any device you don't actively listen on (Realtek Digital Output, unused HDMI, off Bluetooth speaker).
2. **vPilot → Settings → Audio → Speaker Device** → pick that unused device.
3. **Launch PilotEars.** Set:
   - **Source** = the unused device from step 1
   - **Output** = your real headset / speakers
   - Click the **VATSIM** preset
4. **Click Start.** vPilot audio now flows through PilotEars into your headset, normalised and limited.

For Discord ducking: open Discord, play any sound, click the **Auto** button next to the Discord-source dropdown. PilotEars auto-detects Discord's device and configures ducking. Use the **Test ducking** button to verify Discord audibly drops.

The `?` button in the app opens a detailed help dialog in DE/EN.

### Requirements

- Windows 10 / 11
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- vPilot or xPilot
- Two distinct audio render devices

### Build from source

```powershell
dotnet build PilotEars.csproj -c Release
dotnet test tests/PilotEars.Tests          # hardware tests too with $env:PILOTEARS_HW = "1"
# release that needs no installed .NET (for AeroACARS users):
dotnet publish PilotEars.csproj -c Release -r win-x64 --self-contained true
```

Layout: `Core/` holds the audio chain, Discord ducking, settings and the `PilotEarsController` (no WPF, testable without a window); the window only displays. Remote control: see [Remote control (API)](#fernsteuerung--remote-control-api).

Output: `bin/Release/net10.0-windows/win-x64/publish/PilotEars.exe`

### Why this exists

VATSIM radio is unfiltered. Pilots transmit anywhere from -40 dB (whispers) to peaking the digital ceiling (screamers). Chasing the volume slider every transmission is a chore. PilotEars does it automatically while you fly.

Inspired by Katie's *KatiePilot Audio Normaliser* (closed-source binary) — same problem domain, completely independent implementation, with additional features (Discord ducking, pan, presets, live meters, localization).

### License

MIT — see [LICENSE](LICENSE).

---

## Fernsteuerung / Remote control (API)

Andere Programme (z. B. AeroACARS) können PilotEars fernsteuern. · Other programs (e.g. AeroACARS) can drive PilotEars remotely.

- **Start:** `PilotEars.exe --headless` läuft ohne Fenster (Tray-Symbol mit „Fenster öffnen“). Es gibt immer nur **eine Instanz** pro Benutzer: ein zweiter Start öffnet das Fenster der laufenden Instanz. Fenster und Fernsteuerung bedienen denselben Zustand. · Runs without a window; one instance per user, a second start shows the running instance's window.
- **Finden · Locate:** `HKCU\Software\PilotEars\InstallPath` (von installierten Versionen bei jedem Start geschrieben; Entwicklungs-Builds nur mit `--register`). Ersatz · fallback: `%LocalAppData%\PilotEars\current\PilotEars.exe`.
- **Kanal · Channel:** Named Pipe `\\.\pipe\PilotEars.v1`, nur der aktuelle Windows-Benutzer, kein Netzwerk, bis zu 8 Clients gleichzeitig. Eine JSON-Nachricht pro Zeile (UTF-8, `\n`).
  - Anfrage · request: `{"id":1,"cmd":"start","args":{}}`
  - Antwort · reply: `{"id":1,"ok":true,"result":{…}}` oder · or `{"id":1,"ok":false,"error":{"code":"device_not_found","message":"…"}}`
  - Ereignis · event: `{"event":"status","data":{…}}`
  - Anfragen eines Clients werden der Reihe nach beantwortet (eine lange wie `testDucking` hält die folgenden dieses Clients kurz auf); wer parallel arbeiten will, öffnet eine zweite Verbindung. Zeilen über 1 MiB werden abgelehnt, ein Client, der 5 s lang nichts liest, wird getrennt. · One client's requests are answered in order; lines over 1 MiB are refused; a client that reads nothing for 5 s is disconnected.
- **Testen · Try it:** `tools/PipeProbe` (`dotnet run --project tools/PipeProbe`) verbindet, ruft `hello`/`getStatus`/`start` auf, liest 3 s Pegel mit und stoppt. Einzelbefehle: `PipeProbe applyPreset name=VATSIM`, `PipeProbe setConfig normalizerTargetDb=-16`.

| cmd | args | result |
|---|---|---|
| `hello` | `{"client","clientVersion"}` (optional) | `{"api":1,"appVersion"}` |
| `getStatus` | – | Status (unten · below) |
| `getDevices` | – | `{"render":[{"id","name","isDefault"}]}` |
| `start` / `stop` | – | Status |
| `getConfig` | – | alle Einstellungen · all settings (camelCase, wie · like `settings.json`) + `startWithWindows` |
| `setConfig` | Teilmenge der Felder · any subset of the fields | neue Config, sofort gespeichert · new config, saved |
| `setBypass` | `{"on":true}` | Status (A/B: Original hören, nur bei laufender Tonkette · original signal, only while running) |
| `playTestTone` | – | `{"ok":true,"deviceId"}` (Gong auf dem Ausgabegerät · chime on the output device, ≈ 0,85 s) |
| `listPresets` | – | `[{"name","builtIn"}]` |
| `applyPreset` | `{"name":"VATSIM","custom":false?}` | neue Config · new config |
| `autoDetectDiscord` | – | `{"deviceId","deviceName","mechanism":"session"\|"device"}` |
| `testDucking` | – | `{"ok":true,"sessions":n}` (2 s Discord leiser · Discord ducked for 2 s) |
| `subscribeMeters` | `{"hz":15}` (0–30, `0` = aus · off) | `{"ok":true}` |
| `showWindow` | – | `{"ok":true}` |
| `shutdown` | – | `{"ok":true}`, danach beendet · then exits |

- **`customPresets`** wird mit `setConfig` immer als ganze Liste ersetzt · is always replaced as a whole list: lesen, ändern, ganz zurückschicken · read, change, send back whole. `null` → `invalid_value`.
- **`startWithWindows`** steht nicht in `settings.json`, sondern ist PilotEars' eigener Eintrag unter `HKCU\…\CurrentVersion\Run` · is PilotEars' own Run-key entry. Lehnt Windows ab · refused by Windows → `internal_error`, nichts geändert · nothing changed.
- **`setBypass`** gilt bis `{"on":false}`, bis `stop` oder bis der Client die Verbindung trennt · lasts until switched off, `stop` or the client disconnects.

**Status:** `{"running","state":"off"|"running"|"reconnecting","bypass","inputDeviceId","outputDeviceId","vpilotDetected","duckingActive","preset","presetIsCustom","latencyMs","reconnectAttempts","lastError":null|{"code","message"}}`

**Ereignisse · Events:**
- `status`: bei jeder Änderung · on every change (Start/Stopp, Preset, Einstellung, Gerät weg, vPilot erkannt, Ducking an/aus).
- `meters` (nach · after `subscribeMeters`): `{"inPeak","inEnv","agcGainDb","limiterReductionDb","outPeak","discordLevel"}`. Pegel in dBFS (Untergrenze −120), Verstärkung und Limiter-Absenkung in dB (Absenkung ≤ 0), `discordLevel` = verbleibende Discord-Lautstärke 0..1. Spitzen seit dem letzten Ereignis, keine geht verloren.
- `error`: `{"code","message"}` für Fehler ohne Anfrage · for errors nobody asked about (Gerät weg, Autostart fehlgeschlagen).

**Fehlercodes · Error codes:** `no_devices`, `same_device`, `device_not_found`, `device_lost`, `already_running`, `start_failed`, `invalid_value`, `preset_not_found`, `discord_not_found`, `bad_request`, `unknown_command`, `shutting_down`, `internal_error`. Feste Codes, keine übersetzten Texte; `message` nur fürs Log. Ungültige Werte werden abgelehnt, nie still begrenzt. Bereiche wie die Regler im Fenster · ranges as in the window: `normalizerTargetDb` −30…−6, `limiterCeilingDb` −24…0, `limiterReleaseMs` 5…500, `limiterLookaheadMs` 0…200, `latencyMs` 10…200 (gilt ab dem nächsten Start · applies from the next start), `pan` −1…1, `duckAmount` 0…1.

**Versionierung · Versioning:** `api` ist eine Ganzzahl. Neue Felder und Befehle dürfen dazukommen (Clients ignorieren Unbekanntes). Wer Bestehendes ändert, macht `api` 2 und eine neue Pipe `PilotEars.v2`.

---

Entwickelt mit ♥ aus Gifhorn · Thomas Kant
