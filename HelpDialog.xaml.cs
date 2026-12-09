using System.Windows;
using System.Windows.Controls;

namespace PilotEars;

public partial class HelpDialog : Window
{
    public HelpDialog(string lang)
    {
        InitializeComponent();
        Title = lang == "DE" ? "PilotEars — Hilfe" : "PilotEars — Help";
        CloseBtn.Content = lang == "DE" ? "Schließen" : "Close";
        BuildContent(lang);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void BuildContent(string lang)
    {
        var sections = lang == "DE" ? GermanContent : EnglishContent;
        foreach (var (style, text) in sections)
        {
            var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            if (style is not null)
            {
                if (FindResource(style) is Style s) tb.Style = s;
            }
            ContentPanel.Children.Add(tb);
        }
    }

    private static readonly (string? style, string text)[] EnglishContent = new[]
    {
        ((string?)"H1", "PilotEars"),
        ((string?)"Muted", "v" + App.AppVersion() + " — Real-time audio polishing for VATSIM pilots and controllers"),

        ((string?)"H2", "What it does"),
        (null, "PilotEars sits between vPilot / xPilot and your headset. It listens to the radio audio in real time and:"),
        (null, "•  Brings quiet and loud pilots to one even level"),
        (null, "•  Never lets sudden peaks get louder than the ceiling (look-ahead limiter)"),
        (null, "•  Puts the radio left, centre or right (Direction)"),
        (null, "•  Turns Discord down while someone talks on frequency, then back up"),
        (null, "No drivers, no virtual cables — uses Windows WASAPI loopback."),

        ((string?)"H2", "Setup (Devices card)"),
        ((string?)"H3", "1. Source – where vPilot sends the radio"),
        (null, "Pick an output you don't listen on, e.g. a spare HDMI or digital output (S/PDIF). In vPilot → Settings → Audio → Speaker Device choose the same device. The line 'Radio audio is arriving' shows it works — even before Start."),
        ((string?)"H3", "2. Output – your headset"),
        (null, "Your real headset or speakers. '♪ Test tone' plays a short chime there. Source and output must be two different devices."),
        ((string?)"H3", "3. Press START"),
        (null, "Audio flows: vPilot → unused output → PilotEars → your headset. The status at the top shows live / waiting for radio / device lost."),

        ((string?)"H2", "For controllers (TrackAudio, AFV, VectorAudio, vatSys, CRC)"),
        (null, "PilotEars works with any program that lets you choose its headset/speaker device. In your voice client (e.g. TrackAudio with EuroScope, or the audio settings of vatSys / CRC) set the headset output to the unused device, and pick that device as PilotEars' Source. Your microphone stays as it is."),
        (null, "Tip: leave vACS (controller-to-controller calls) on your real headset if you only want to polish the frequency, or route it through PilotEars too."),
        (null, "'Start automatically' also reacts to these programs. Missing one? Fine-tuning → '+ Add program (.exe)'."),

        ((string?)"H2", "Modes"),
        (null, "VATSIM (recommended): smooth and even, short delay for live talk. Target -18 dB, look-ahead 10 ms, buffer 60 ms."),
        (null, "Live: lowest delay. Target -15 dB, look-ahead 5 ms."),
        (null, "Punchy: maximum clarity for weak signals. Target -12 dB, fast release."),
        (null, "Natural: gentle levelling only, no look-ahead."),
        (null, "'+ Save current settings' stores your own mode; it appears under 'Mine'. Hover over a mode for its explanation."),

        ((string?)"H2", "The live scope"),
        (null, "It shows what comes in and what you hear, against the target line. If what you hear stays even while the input swings, PilotEars is doing its job. An amber band means Discord is turned down right now."),

        ((string?)"H2", "Hold to hear the original"),
        (null, "While you hold this button you hear the radio without processing; let go to hear the difference. There is no time jump, so the comparison is direct. STOP ends PilotEars' audio completely."),

        ((string?)"H2", "Duck Discord during radio"),
        (null, "•  Open Discord and let it play something (Settings → Voice & Video → mic test)"),
        (null, "•  Click 'Find'. PilotEars looks for Discord on all devices"),
        (null, "•  'How much quieter': 100 % = muted while someone talks"),
        (null, "•  'Test' turns Discord down for 2 seconds so you can hear and see that it works"),
        (null, "Discord on its own speaker (Anker, Jabra, Yealink …): choose it under 'Discord plays on' or use Find. PilotEars then turns that whole device down. Discord on your headset: only Discord gets quieter, the radio stays loud."),

        ((string?)"H2", "Compact view"),
        (null, "The compact strip shows start button, mini scope and status; it can stay on top of the simulator."),

        ((string?)"H2", "Troubleshooting"),
        ((string?)"H3", "I don't hear anything"),
        (null, "vPilot's speaker device must be PilotEars' source. 'Radio audio is arriving' must appear when ATC talks; if not, the routing is wrong."),
        ((string?)"H3", "Discord doesn't get quieter"),
        (null, "Try 'Test' first. If Test works but real radio doesn't, lower 'Discord trigger level' under Fine-tuning. If Test doesn't work either, click Find while Discord is playing."),
        ((string?)"H3", "Audio is choppy"),
        (null, "Fine-tuning → raise Buffer to 100 or 150 ms. Takes effect in the next radio pause."),
        ((string?)"H3", "I hear clicks on loud transmissions"),
        (null, "Fine-tuning → raise Look-ahead (e.g. 5 → 20 ms). The limiter catches peaks more cleanly."),
    };

    private static readonly (string? style, string text)[] GermanContent = new[]
    {
        ((string?)"H1", "PilotEars"),
        ((string?)"Muted", "v" + App.AppVersion() + " — Echtzeit-Audio-Polishing für VATSIM-Piloten und -Lotsen"),

        ((string?)"H2", "Was das Tool macht"),
        (null, "PilotEars sitzt zwischen vPilot / xPilot und deinem Headset. Es lauscht in Echtzeit auf den Funk und:"),
        (null, "•  Gleicht leise und laute Piloten auf ein gleichmäßiges Niveau an"),
        (null, "•  Lässt plötzliche Spitzen nie lauter werden als die Decke (Look-ahead-Limiter)"),
        (null, "•  Legt den Funk nach links, Mitte oder rechts (Richtung)"),
        (null, "•  Macht Discord leiser, solange auf der Frequenz gesprochen wird, und danach wieder lauter"),
        (null, "Keine Treiber, keine virtuellen Kabel — nutzt Windows WASAPI-Loopback."),

        ((string?)"H2", "Einrichtung (Karte „Geräte“)"),
        ((string?)"H3", "1. Quelle – wohin vPilot den Funk schickt"),
        (null, "Einen Ausgang wählen, den du nicht hörst, z. B. einen freien HDMI- oder Digitalausgang (S/PDIF). In vPilot → Einstellungen → Audio → Speaker Device dasselbe Gerät wählen. Die Zeile „Funk kommt an“ zeigt, dass es klappt – schon vor dem Start."),
        ((string?)"H3", "2. Ausgabe – dein Headset"),
        (null, "Dein echtes Headset oder deine Lautsprecher. „♪ Testton“ spielt dort einen kurzen Gong. Quelle und Ausgabe müssen zwei verschiedene Geräte sein."),
        ((string?)"H3", "3. START drücken"),
        (null, "Der Ton fließt: vPilot → ungenutzter Ausgang → PilotEars → dein Headset. Oben zeigt der Status live / wartet auf Funk / Gerät weg."),

        ((string?)"H2", "Für Lotsen (TrackAudio, AFV, VectorAudio, vatSys, CRC)"),
        (null, "PilotEars funktioniert mit jedem Programm, bei dem du das Headset-/Lautsprecher-Gerät wählen kannst. Im Funkprogramm (z. B. TrackAudio zu EuroScope oder die Audio-Einstellungen von vatSys / CRC) als Headset-Ausgang das ungenutzte Gerät einstellen und dieses Gerät in PilotEars als Quelle wählen. Das Mikrofon bleibt, wie es ist."),
        (null, "Tipp: vACS (Gespräche zwischen Lotsen) auf dem echten Headset lassen, wenn nur die Frequenz bearbeitet werden soll – oder ebenfalls über PilotEars leiten."),
        (null, "„Automatisch starten“ reagiert auch auf diese Programme. Fehlt eins? Feintuning → „+ Programm hinzufügen (.exe)“."),

        ((string?)"H2", "Modi"),
        (null, "VATSIM (empfohlen): ruhig und gleichmäßig, kurze Verzögerung für Live-Funk. Ziel -18 dB, Look-ahead 10 ms, Puffer 60 ms."),
        (null, "Live: kleinste Verzögerung. Ziel -15 dB, Look-ahead 5 ms."),
        (null, "Kräftig: maximal verständlich bei schwachem Funk. Ziel -12 dB, schnelles Release."),
        (null, "Natürlich: nur sanft angleichen, ohne Look-ahead."),
        (null, "„+ Aktuelle Einstellung speichern“ legt einen eigenen Modus an; er erscheint unter „Eigene“. Fahr mit der Maus über einen Modus für die Erklärung."),

        ((string?)"H2", "Die Live-Kurve"),
        (null, "Sie zeigt, was ankommt und was du hörst, gegen die Ziel-Linie. Bleibt das Gehörte gleichmäßig, während der Eingang schwankt, macht PilotEars seinen Job. Ein bernsteinfarbenes Band heißt: Discord ist gerade leiser."),

        ((string?)"H2", "Halten: Original hören"),
        (null, "Solange du den Knopf hältst, hörst du den Funk ohne Bearbeitung; loslassen und den Unterschied hören. Es gibt keinen Zeitsprung, der Vergleich ist direkt. STOPP beendet den Ton durch PilotEars ganz."),

        ((string?)"H2", "Discord bei Funk leiser"),
        (null, "•  Discord öffnen und etwas abspielen lassen (Einstellungen → Sprache & Video → Mikrofontest)"),
        (null, "•  „Finden“ klicken. PilotEars sucht Discord auf allen Geräten"),
        (null, "•  „Wie viel leiser“: 100 % = stumm, solange gesprochen wird"),
        (null, "•  „Test“ macht Discord 2 Sekunden leiser, damit du hörst und siehst, dass es klappt"),
        (null, "Discord auf eigenem Lautsprecher (Anker, Jabra, Yealink …): unter „Discord spielt auf“ wählen oder „Finden“ nutzen. PilotEars macht dann dieses ganze Gerät leiser. Discord auf dem Headset: nur Discord wird leiser, der Funk bleibt laut."),

        ((string?)"H2", "Kompaktansicht"),
        (null, "Die kompakte Leiste zeigt Start-Knopf, Mini-Kurve und Status; sie kann über dem Simulator im Vordergrund bleiben."),

        ((string?)"H2", "Problemlösungen"),
        ((string?)"H3", "Ich höre nichts"),
        (null, "vPilots Speaker Device muss die Quelle von PilotEars sein. „Funk kommt an“ muss erscheinen, wenn ATC spricht; sonst stimmt das Routing nicht."),
        ((string?)"H3", "Discord wird nicht leiser"),
        (null, "Erst „Test“ probieren. Klappt Test, echter Funk aber nicht: unter Feintuning die Discord-Auslöseschwelle senken. Klappt auch Test nicht: „Finden“ klicken, während Discord etwas abspielt."),
        ((string?)"H3", "Ton ist abgehackt"),
        (null, "Feintuning → Puffer auf 100 oder 150 ms erhöhen. Greift in der nächsten Funkpause."),
        ((string?)"H3", "Knacken bei lauten Funksprüchen"),
        (null, "Feintuning → Look-ahead erhöhen (z. B. 5 → 20 ms). Der Limiter erwischt Spitzen dann sauberer."),
    };
}
