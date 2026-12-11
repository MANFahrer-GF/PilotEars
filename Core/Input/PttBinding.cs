using System.Globalization;

namespace PilotEars.Input;

public enum PttKind { Key, Mouse, Joystick }

/// <summary>
/// The radio push-to-talk key PilotEars watches: a keyboard key, a mouse button
/// (not left/right: those click the UI) or a joystick button. Stored as text:
/// "key:&lt;vk&gt;", "mouse:&lt;vk&gt;", "joy:&lt;device guid&gt;:&lt;button 0–127&gt;".
/// vPilot does not report its own PTT to plugins, so the user assigns the same
/// key here; PilotEars never reads vPilot's settings file (it holds the password).
/// </summary>
public readonly record struct PttBinding(PttKind Kind, int Code, Guid Device)
{
    public const int MaxJoystickButton = 127;

    // VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2
    internal static bool IsMouseVk(int vk) => vk is 0x04 or 0x05 or 0x06;

    /// <summary>Keys that can be assigned: 0x03–0xFE without the left/right mouse button.</summary>
    internal static bool IsAssignableVk(int vk) => vk is >= 0x03 and <= 0xFE;

    public static bool TryParse(string? text, out PttBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var p = text.Split(':');
        if (p.Length == 2 && (p[0] == "key" || p[0] == "mouse")
            && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var vk)
            && IsAssignableVk(vk) && IsMouseVk(vk) == (p[0] == "mouse"))
        {
            binding = new(p[0] == "mouse" ? PttKind.Mouse : PttKind.Key, vk, Guid.Empty);
            return true;
        }
        if (p.Length == 3 && p[0] == "joy" && Guid.TryParse(p[1], out var dev) && dev != Guid.Empty
            && int.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var btn)
            && btn is >= 0 and <= MaxJoystickButton)
        {
            binding = new(PttKind.Joystick, btn, dev);
            return true;
        }
        return false;
    }

    public static PttBinding ForKey(int vk) => new(IsMouseVk(vk) ? PttKind.Mouse : PttKind.Key, vk, Guid.Empty);

    public override string ToString() => Kind switch
    {
        PttKind.Key => "key:" + Code.ToString(CultureInfo.InvariantCulture),
        PttKind.Mouse => "mouse:" + Code.ToString(CultureInfo.InvariantCulture),
        _ => "joy:" + Device.ToString("D") + ":" + Code.ToString(CultureInfo.InvariantCulture),
    };
}
