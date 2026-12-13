# PilotEars

**Klarer VATSIM-Funk · Clear VATSIM radio** — für Piloten und Lotsen · for pilots and controllers

[🇩🇪 Deutsch](#-deutsch) · [🇬🇧 English](#-english) · [⬇️ Download](https://github.com/MANFahrer-GF/PilotEars/releases/latest)

![PilotEars 2.0 – vorher und nachher · before and after](docs/before-after.png)

---

## 🇩🇪 Deutsch

PilotEars sitzt zwischen deinem VATSIM-Programm (vPilot, xPilot, TrackAudio …) und deinem Headset. Leise Piloten werden lauter, laute leiser, plötzliche Spitzen werden abgefangen – und Discord wird automatisch leiser, sobald jemand auf der Frequenz spricht. Du drehst nie wieder am Lautstärkeregler.

**Keine Treiber, keine virtuellen Kabel** – PilotEars nutzt Windows-WASAPI-Loopback.

### Was ist neu in 2.0.6

- **Keine Discord-Gerätewahl mehr.** Pilot Ears findet Discord auf allen Geräten selbst und macht es überall leiser; das Feld „Discord spielt auf“ ist weg. „Finden“ sucht nur noch neu, angezeigt wird das Gerät, auf dem Discord gerade am lautesten ist.
- **Update aus AeroACARS.** Liegt ein Update bereit, zeigt AeroACARS im Reiter „Pilot Ears“ den Knopf „Jetzt aktualisieren“; Pilot Ears installiert es und startet neu. Pilot Ears sucht außerdem alle 6 Stunden nach Updates, nicht nur beim Start.

### Was ist neu in 2.0.5

- **Discord wird auf jedem Gerät leiser.** Spielt Discord auf einem anderen Gerät als dem, das „Finden“ gespeichert hat (z. B. ein Headset oder eine Freisprecheinrichtung), wurde es bisher nicht leiser, weder bei Funk noch beim Senden. Das gewählte Gerät bestimmt jetzt nur noch die Anzeige; „Gefunden auf“ nennt alle Geräte, auf denen Discord läuft.

### Was ist neu in 2.0.4

- **Ducking nur noch für Discord:** Spielte Discord auf einem anderen Gerät als der Funk, machte Pilot Ears bisher das ganze Gerät leiser (bei starkem Ducking sogar stumm), also auch MSFS und alles andere, was dort lief. Jetzt wird nur noch Discord selbst leiser.
- **Discord auch beim Senden:** Unter „Discord ducken“ gibt es „Auch beim Senden“. Solange du deine VATSIM-Sprechtaste hältst, wird Discord so viel leiser wie eingestellt, bei 100 % ist es ganz aus. Die Taste weist du mit „Taste zuweisen“ zu: einfach dieselbe Taste wie in vPilot drücken, auch ein Joystick-Knopf geht. vPilot meldet anderen Programmen nicht, wann du sendest, darum beobachtet Pilot Ears die Taste selbst. Die Einstellungsdatei von vPilot liest es nicht.
- **Tipp für Discord:** Damit deine Freunde den Funkspruch nicht hören, stell in Discord unter Einstellungen → Tastenbelegungen die Aktion „Push to Mute“ auf dieselbe Taste (nur Tastatur- oder Maustaste). Push to Mute schaltet dein Mikrofon in Discord stumm, Pilot Ears macht Discord für dich leiser.

### Was ist neu in 2.0.3

- **Mehr für AeroACARS:** `getStatus` liefert zusätzlich `details`: ob Discord gefunden ist, ob Funk an der Quelle ankommt (auch ausgeschaltet) und die Diagnose der Tonkette. Damit zeigt der Reiter „Pilot Ears“ in AeroACARS dasselbe wie dieses Fenster.

### Was ist neu in 2.0.2

- **VATSIM-Modus mit kurzer Verzögerung:** etwa 70 ms statt etwa 320 ms (Look-ahead 10 ms, Puffer 60 ms), damit du beim Live-Funk niemandem auf die Frequenz trittst. Wer den alten VATSIM-Modus unverändert nutzte, bekommt die neuen Werte einmalig.
- **Puffer greift sofort:** Eine Änderung am Puffer wirkt in der nächsten Funkpause, ohne Aus und Ein.

### Was ist neu in 2.0

- **Neue Oberfläche:** ein großer Start-Knopf, Status oben, Live-Kurve „was ankommt / was du hörst“, Modi mit Erklärung beim Drüberfahren
- **Kompakte Leiste**, auf Wunsch immer über dem Simulator
- **Neu gebauter Audio-Kern:** bleibt auch bei Geräten mit abweichendem Takt synchron, echter Look-ahead-Limiter
- **API-Schnittstelle:** andere Programme auf deinem PC können PilotEars steuern ([Dokumentation](#fernsteuerung--remote-control-api))
- **Kein .NET mehr nötig:** der Installer bringt alles mit

![Kompakte Leiste](docs/screenshot-compact.png)

### Funktionen

- **Gleichmäßige Lautstärke** – leise Piloten hoch, laute runter, Ziel einstellbar (Standard −18 dB)
- **Spitzen-Schutz** – Look-ahead-Limiter, nichts wird lauter als die eingestellte Decke
- **Richtung** – Funk links, Mitte oder rechts, gut zum Unterscheiden von Discord
- **Discord bei Funk leiser** – findet Discord auf allen Geräten; es wird immer nur Discord leiser, auch auf einem eigenen Lautsprecher (Anker, Jabra, Yealink …); MSFS und andere Programme bleiben gleich laut (seit 2.0.4). Discord läuft nie durch PilotEars, du hörst es nie doppelt
- **Vier Modi + eigene** – VATSIM (empfohlen), Live (kleinste Verzögerung), Kräftig, Natürlich
- **A/B-Vergleich** – „Halten: Original hören“ zeigt sofort den Unterschied
- **Gerät weg?** PilotEars verbindet sich automatisch neu
- **Deutsch / Englisch**

### Schnellstart

1. **[PilotEars-win-Setup.exe](https://github.com/MANFahrer-GF/PilotEars/releases/latest)** herunterladen und starten. Updates kommen danach automatisch.
2. **In vPilot** → Settings → Audio → Speaker Device: einen Ausgang wählen, den du nicht hörst (z. B. freier HDMI- oder Digitalausgang).
3. **In PilotEars** unter „Geräte“: **Quelle** = dieser Ausgang, **Ausgabe** = dein Headset. „Funk kommt an“ zeigt, dass es klappt; „♪ Testton“ prüft das Headset.
4. **START** drücken – fertig. Modus **VATSIM** ist voreingestellt.

Discord leiser: Discord etwas abspielen lassen (z. B. Mikrofontest), **Finden** klicken, Schalter an. **Testen** macht Discord 2 Sekunden leiser.

Der **?**-Knopf in der App öffnet die ausführliche Hilfe.

### Für Lotsen

PilotEars funktioniert mit jedem Programm, bei dem du das Ausgabegerät wählen kannst – also auch auf der Lotsen-Seite mit **TrackAudio** (z. B. zu EuroScope oder VRC), dem **Audio for VATSIM Standalone Client**, **VectorAudio** sowie **vatSys** und **CRC** mit eingebautem Funk:

1. Im Funkprogramm als **Headset-/Lautsprecher-Ausgang** einen ungenutzten Ausgang wählen (Mikrofon bleibt, wie es ist).
2. In PilotEars diesen Ausgang als **Quelle**, dein Headset als **Ausgabe** wählen, **START**.

**vACS** (Gespräche zwischen Lotsen) kann auf dem echten Headset bleiben oder ebenfalls über PilotEars laufen. „Automatisch starten“ reagiert auf alle diese Programme. Fehlt eins, fügst du es unter Feintuning → „+ Programm hinzufügen (.exe)“ selbst hinzu.

### Voraussetzungen

- Windows 10 / 11
- vPilot, xPilot oder swift – oder als Lotse TrackAudio, AFV, VectorAudio, vatSys, CRC
- Zwei verschiedene Wiedergabegeräte (eins für vPilot, eins zum Hören)

### Selbst kompilieren

```powershell
dotnet build PilotEars.csproj -c Release
dotnet test tests/PilotEars.Tests          # Hardware-Tests zusätzlich mit $env:PILOTEARS_HW = "1"
# eine einzelne exe, ohne vorinstalliertes .NET:
dotnet publish PilotEars.csproj -c Release -r win-x64
```

Aufbau: `Core/` enthält Tonkette, Discord-Ducking, Einstellungen und den `PilotEarsController` (ohne Fenster testbar); das Fenster ist nur Anzeige. Fernsteuerung siehe [API](#fernsteuerung--remote-control-api).

### Warum es das gibt

VATSIM-Funk ist ungefiltert: Piloten senden zwischen Flüstern und voller Übersteuerung. Bei jedem Funkspruch am Regler zu drehen nervt. PilotEars macht das automatisch, während du fliegst.

Inspiriert von Katies *KatiePilot Audio Normaliser* (closed source) – gleiche Problemdomäne, komplett eigene Implementierung mit Zusatzfunktionen.

### Lizenz

MIT – siehe [LICENSE](LICENSE).

---

## 🇬🇧 English

PilotEars sits between your VATSIM program (vPilot, xPilot, TrackAudio …) and your headset. Quiet pilots come up, loud ones come down, sudden peaks are caught – and Discord turns down automatically whenever someone talks on frequency. No more chasing the volume knob.

**No drivers, no virtual cables** – PilotEars uses Windows WASAPI loopback.

![PilotEars 2.0](docs/screenshot-en.png)

### What's new in 2.0.6

- **No Discord device choice any more.** PilotEars finds Discord on every device by itself and ducks it everywhere; the "Discord plays on" field is gone. "Find" only searches again; the device where Discord is loudest right now is shown.
- **Update from AeroACARS.** When an update is ready, the "Pilot Ears" tab in AeroACARS shows an "Update now" button; PilotEars installs it and restarts. PilotEars also looks for updates every 6 hours, not only at startup.

### What's new in 2.0.5

- **Discord is ducked on every device.** If Discord played on a different device than the one "Find" had saved (e.g. a headset or speakerphone), it was not lowered, neither for radio nor while transmitting. The chosen device now only sets what is displayed; "Found on" names every device Discord plays on.

### What's new in 2.0.4

- **Ducking only touches Discord:** if Discord played on a different device than the radio, Pilot Ears used to lower that whole device (and mute it when ducking hard), so MSFS and everything else on it went quiet too. Now only Discord itself is lowered.
- **Discord also while you transmit:** "Duck Discord" now has "Also while I transmit". While you hold your VATSIM push-to-talk key, Discord gets as much quieter as set; at 100 % it is off. Assign the key with "Assign key": just press the same key as in vPilot, a joystick button works too. vPilot does not tell other programs when you transmit, so Pilot Ears watches the key itself. It does not read vPilot's settings file.
- **Tip for Discord:** so your friends don't hear your radio call, set the action "Push to Mute" to the same key in Discord under Settings → Keybinds (keyboard or mouse key only). Push to Mute mutes your microphone in Discord, Pilot Ears turns Discord down for you.

### What's new in 2.0.3

- **More for AeroACARS:** `getStatus` now also returns `details`: whether Discord was found, whether radio audio reaches the source (even while switched off) and the audio chain diagnostics. The "Pilot Ears" tab in AeroACARS now shows the same as this window.

### What's new in 2.0.2

- **VATSIM mode with a short delay:** about 70 ms instead of about 320 ms (look-ahead 10 ms, buffer 60 ms), so you don't step on transmissions in live radio. If you used the old VATSIM mode unchanged, you get the new values once.
- **Buffer applies right away:** a buffer change takes effect in the next radio pause, no off and on needed.

### What's new in 2.0

- **New interface:** one big start button, status at the top, live scope "incoming / what you hear", modes with hover explanations
- **Compact strip**, optionally always on top of the simulator
- **Rebuilt audio core:** stays in sync even with devices whose clocks drift, true look-ahead limiter
- **API:** other programs on your PC can control PilotEars ([documentation](#fernsteuerung--remote-control-api))
- **No .NET install needed:** the installer brings everything

### Features

- **Even loudness** – quiet pilots up, loud ones down, adjustable target (default −18 dB)
- **Peak protection** – look-ahead limiter, nothing gets louder than the ceiling
- **Direction** – radio left, centre or right, handy to tell it apart from Discord
- **Duck Discord during radio** – finds Discord on any device; only Discord ever gets quieter, also on its own speaker (Anker, Jabra, Yealink …); MSFS and other programs keep their level (since 2.0.4). Discord never goes through PilotEars, you never hear it twice
- **Four modes + your own** – VATSIM (recommended), Live (lowest delay), Punchy, Natural
- **A/B compare** – "Hold to hear the original" shows the difference instantly
- **Device lost?** PilotEars reconnects automatically
- **German / English**

### Quick start

1. Download and run **[PilotEars-win-Setup.exe](https://github.com/MANFahrer-GF/PilotEars/releases/latest)**. Updates arrive automatically afterwards.
2. **In vPilot** → Settings → Audio → Speaker Device: pick an output you don't listen on (e.g. a spare HDMI or digital output).
3. **In PilotEars** under "Devices": **Source** = that output, **Output** = your headset. "Radio audio is arriving" shows it works; "♪ Test tone" checks the headset.
4. Press **START** – done. Mode **VATSIM** is preselected.

Discord ducking: let Discord play something (e.g. the mic test), click **Find**, switch it on. **Test** turns Discord down for 2 seconds.

The **?** button in the app opens the detailed help.

### For controllers

PilotEars works with any program that lets you choose its output device – so on the controller side too, with **TrackAudio** (e.g. alongside EuroScope or VRC), the **Audio for VATSIM standalone client**, **VectorAudio**, and **vatSys** and **CRC** with their built-in voice:

1. In the voice client, set the **headset/speaker output** to an unused output (keep your microphone as it is).
2. In PilotEars pick that output as **Source**, your headset as **Output**, press **START**.

**vACS** (controller-to-controller calls) can stay on your real headset or go through PilotEars as well. "Start automatically" reacts to all of these programs. If one is missing, add it under Fine-tuning → "+ Add program (.exe)".

### Requirements

- Windows 10 / 11
- vPilot, xPilot or swift – or, as a controller, TrackAudio, AFV, VectorAudio, vatSys, CRC
- Two distinct playback devices (one for vPilot, one to listen on)

### Build from source

```powershell
dotnet build PilotEars.csproj -c Release
dotnet test tests/PilotEars.Tests          # hardware tests too with $env:PILOTEARS_HW = "1"
# one single exe that needs no installed .NET:
dotnet publish PilotEars.csproj -c Release -r win-x64
```

Layout: `Core/` holds the audio chain, Discord ducking, settings and the `PilotEarsController` (testable without a window); the window only displays. Remote control: see [API](#fernsteuerung--remote-control-api).

### Why this exists

VATSIM radio is unfiltered: pilots transmit anywhere between a whisper and full clipping. Chasing the volume knob every transmission is a chore. PilotEars does it automatically while you fly.

Inspired by Katie's *KatiePilot Audio Normaliser* (closed source) – same problem domain, completely independent implementation with additional features.

### License

MIT – see [LICENSE](LICENSE).

---

## Fernsteuerung / Remote control (API)

Andere Programme auf deinem PC (z. B. Flug-Tools) können PilotEars fernsteuern. · Other programs on your PC (e.g. flight tools) can drive PilotEars remotely.

- **Start:** `PilotEars.exe --headless` läuft ohne Fenster (Tray-Symbol mit „Fenster öffnen“). Es gibt immer nur **eine Instanz** pro Benutzer: ein zweiter Start öffnet das Fenster der laufenden Instanz. Fenster und Fernsteuerung bedienen denselben Zustand. · Runs without a window; one instance per user, a second start shows the running instance's window.
- **Finden · Locate:** `HKCU\Software\PilotEars\InstallPath` (von installierten und portablen Versionen bei jedem Start geschrieben; selbst gebaute nur mit `--register`). Ersatz · fallback: `%LocalAppData%\PilotEars\current\PilotEars.exe`.
- **Kanal · Channel:** Named Pipe `\\.\pipe\PilotEars.v1`, nur der aktuelle Windows-Benutzer, kein Netzwerk, bis zu 8 Clients gleichzeitig. Eine JSON-Nachricht pro Zeile (UTF-8, `\n`).
  - Anfrage · request: `{"id":1,"cmd":"start","args":{}}`
  - Antwort · reply: `{"id":1,"ok":true,"result":{…}}` oder · or `{"id":1,"ok":false,"error":{"code":"device_not_found","message":"…"}}`
  - Ereignis · event: `{"event":"status","data":{…}}`
  - Anfragen eines Clients werden der Reihe nach beantwortet (eine lange wie `testDucking` hält die folgenden dieses Clients kurz auf); wer parallel arbeiten will, öffnet eine zweite Verbindung. Zeilen über 1 MiB werden abgelehnt, ein Client, der 5 s lang nichts liest, wird getrennt. · One client's requests are answered in order; lines over 1 MiB are refused; a client that reads nothing for 5 s is disconnected.
- **Testen · Try it:** `tools/PipeProbe` (`dotnet run --project tools/PipeProbe`) verbindet, ruft `hello`/`getStatus`/`start` auf, liest 3 s Pegel mit und stoppt. Einzelbefehle: `PipeProbe applyPreset name=VATSIM`, `PipeProbe setConfig normalizerTargetDb=-16`.

| cmd | args | result |
|---|---|---|
| `hello` | `{"client","clientVersion"}` (optional) | `{"api":1,"appVersion"}` |
| `getStatus` | – | Status (unten · below) + `details` (ab · since 2.0.3) |
| `getDevices` | – | `{"render":[{"id","name","isDefault"}]}` |
| `start` / `stop` | – | Status |
| `getConfig` | – | alle Einstellungen · all settings (camelCase, wie · like `settings.json`) + `startWithWindows` |
| `setConfig` | Teilmenge der Felder · any subset of the fields | neue Config, sofort gespeichert · new config, saved |
| `setBypass` | `{"on":true}` | Status (A/B: Original hören, nur bei laufender Tonkette · original signal, only while running) |
| `playTestTone` | – | `{"ok":true,"deviceId"}` (Gong auf dem Ausgabegerät · chime on the output device, ≈ 0,85 s) |
| `listPresets` | – | `[{"name","builtIn"}]` |
| `applyPreset` | `{"name":"VATSIM","custom":false?}` | neue Config · new config |
| `autoDetectDiscord` | – | `{"deviceId","deviceName","mechanism":"session"}` (bis · until 2.0.3 auch · also `"device"`; ab · since 2.0.6 wird nichts gespeichert · nothing is saved) |
| `testDucking` | – | `{"ok":true,"sessions":n}` (2 s Discord leiser · Discord ducked for 2 s) |
| `subscribeMeters` | `{"hz":15}` (0–30, `0` = aus · off) | `{"ok":true}` |
| `showWindow` | `{"update":true}` optional (ab · since 2.0.6) | `{"ok":true,"updating":bool}`; mit `update` und bereitem Update wird es installiert und Pilot Ears startet neu, sonst öffnet sich das Fenster · with `update` and an update ready it is installed and PilotEars restarts, else the window opens |
| `shutdown` | – | `{"ok":true}`, danach beendet · then exits |

- **`customPresets`** wird mit `setConfig` immer als ganze Liste ersetzt · is always replaced as a whole list: lesen, ändern, ganz zurückschicken · read, change, send back whole. `null` → `invalid_value`.
- **`startWithWindows`** steht nicht in `settings.json`, sondern ist PilotEars' eigener Eintrag unter `HKCU\…\CurrentVersion\Run` · is PilotEars' own Run-key entry. Lehnt Windows ab · refused by Windows → `internal_error`, nichts geändert · nothing changed.
- **`extraClientPrograms`**: weitere Programme für „Automatisch starten“, als exe-Namen ohne Pfad und ohne `.exe` (`["MyRadio"]`), je 1–64 Zeichen, eindeutig, höchstens 20; immer als ganze Liste · more programs for auto-start, exe names without path and `.exe`, 1–64 characters each, unique, at most 20; always the whole list.
- **`setBypass`** gilt bis `{"on":false}`, bis `stop` oder bis der Client die Verbindung trennt · lasts until switched off, `stop` or the client disconnects.

**Status:** `{"running","state":"off"|"running"|"reconnecting","bypass","inputDeviceId","outputDeviceId","vpilotDetected","duckingActive","preset","presetIsCustom","latencyMs","reconnectAttempts","lastError":null|{"code","message"}}`

**`details`** (nur in der Antwort auf `getStatus`, nie im `status`-Ereignis · only in the `getStatus` reply, never in `status` events): `{"discord":{"found","deviceNames","sessions","ducking","seenApps"},"sourceSignal","sourcePeakDb","engine":null|{"inputFormat","outputFormat","bufferedMs","targetMs","driftPpm","underruns"}}`. `sourceSignal` = Quellpegel über −55 dB in den letzten 2 s, gemessen am Endpunkt, also auch ausgeschaltet; `sourcePeakDb` = lautester Wert seit der letzten Abfrage. Der Endpunkt wird nur gelesen, solange alle paar Sekunden gefragt wird (etwa einmal je Sekunde) · source peak above −55 dB in the last 2 s, read from the endpoint, so also while off; `sourcePeakDb` = loudest since the last request. The endpoint is only read while someone asks every few seconds (about once a second). `engine` nur bei laufender Tonkette · only while running. Ab · since 2.0.4: `"ptt":{"binding","kind","code","keyName","device","button","pressed","capturing"}` = die Sprechtaste · the push-to-talk key (`kind` `key`/`mouse`/`joystick`, `button` ab 1 · from 1, `pressed` = gerade gedrückt · held now, `capturing` = wartet auf die Taste · waiting for the key). Ab · since 2.0.6: `"update":null|{"version"}` = heruntergeladenes, bereites Update · downloaded update ready to install.

`vpilotDetected` = irgendein VATSIM-Programm läuft (vPilot, xPilot, swift, TrackAudio, Audio for VATSIM, VectorAudio, vatSys, CRC, vACS); der Name bleibt aus Kompatibilitätsgründen · any VATSIM pilot or controller voice client is running; the name stays for compatibility.

**Ereignisse · Events:**
- `status`: bei jeder Änderung · on every change (Start/Stopp, Preset, Einstellung, Gerät weg, VATSIM-Programm erkannt, Ducking an/aus).
- `meters` (nach · after `subscribeMeters`): `{"inPeak","inEnv","agcGainDb","limiterReductionDb","outPeak","discordLevel"}`. Pegel in dBFS (Untergrenze −120), Verstärkung und Limiter-Absenkung in dB (Absenkung ≤ 0), `discordLevel` = verbleibende Discord-Lautstärke 0..1. Spitzen seit dem letzten Ereignis, keine geht verloren.
- `error`: `{"code","message"}` für Fehler ohne Anfrage · for errors nobody asked about (Gerät weg, Autostart fehlgeschlagen).

**Fehlercodes · Error codes:** `no_devices`, `same_device`, `device_not_found`, `device_lost`, `already_running`, `start_failed`, `invalid_value`, `preset_not_found`, `discord_not_found`, `bad_request`, `unknown_command`, `shutting_down`, `internal_error`. Feste Codes, keine übersetzten Texte; `message` nur fürs Log. Ungültige Werte werden abgelehnt, nie still begrenzt. Bereiche wie die Regler im Fenster · ranges as in the window: `normalizerTargetDb` −30…−12 (ab · since 2.0.7: darüber nahm der Limiter die Lautstärke wieder weg · above it the limiter took the level right back. Wie in api 1 werden −11…−6 weiter angenommen, aber als −12 gespeichert; die Antwort zeigt den gespeicherten Wert, auch für `customPresets.targetDb` · as in api 1, −11…−6 are still accepted but stored as −12; the reply shows the stored value, also for `customPresets.targetDb`. Ältere gespeicherte Werte werden beim Start auf −12 gesetzt · older stored values move to −12 on start), `limiterCeilingDb` −24…0, `limiterReleaseMs` 5…500, `limiterLookaheadMs` 0…200, `latencyMs` 10…200 (gilt ab dem nächsten Start · applies from the next start), `pan` −1…1, `duckAmount` 0…1, `pttDuckAmount` 0…1 (2.0.4; 1 = Discord stumm · muted). `pttDuckEnabled` true/false. `pttBinding`: `"key:<vk>"`, `"mouse:<vk>"` (Mitte/4/5 · middle/4/5), `"joy:<DirectInput-Instanz-GUID>:<Knopf 0–127>"` oder · or `null`; der Sonderwert · the special value `"capture"` wartet bis 10 s auf die nächste gedrückte Taste und speichert sie · waits up to 10 s for the next key pressed and stores it; ein ausdrücklicher Wert beendet das Warten · an explicit value ends the wait.

**Versionierung · Versioning:** `api` ist eine Ganzzahl. Neue Felder und Befehle dürfen dazukommen (Clients ignorieren Unbekanntes). Wer Bestehendes ändert, macht `api` 2 und eine neue Pipe `PilotEars.v2`.

---

Entwickelt mit ♥ aus Gifhorn · Thomas Kant
