using Microsoft.Win32;

namespace PilotEars;

/// <summary>"Start with Windows" switch. Replaceable so tests never touch the real registry.</summary>
public interface IAutoStart
{
    bool IsEnabled { get; }
    /// <summary>Returns false when Windows refused the change (policy, antivirus).</summary>
    bool SetEnabled(bool enable);
}

/// <summary>
/// A user-level autostart entry in the standard Run key (HKCU: no admin, only
/// this user). PilotEars writes and removes only its own value "PilotEars".
/// </summary>
public sealed class RegistryAutoStart : IAutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PilotEars";

    public bool IsEnabled
    {
        get
        {
            try
            {
                // on only if it starts this exe: an entry left by an old copy elsewhere
                // shows as off, and ticking the box points it here
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                if (key?.GetValue(ValueName) is not string value) return false;
                var exe = Environment.ProcessPath;
                return exe is null || string.Equals(value.Trim().Trim('"'), exe, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    public bool SetEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return false;
                key.SetValue(ValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch { /* registry write can fail (policies, AV) */ }
        return IsEnabled == enable;
    }
}
