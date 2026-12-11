using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.DirectInput;

namespace PilotEars.Input;

/// <summary>A joystick as the watcher needs it.</summary>
internal interface IPad : IDisposable
{
    /// <summary>Polls and returns the buttons; throws when the device is gone.</summary>
    bool[] Buttons();
}

/// <summary>Where joysticks come from (DirectInput, or a fake in tests).</summary>
internal interface IPadSource : IDisposable
{
    IReadOnlyList<(Guid Guid, string Name)> Attached();
    bool IsAttached(Guid guid);
    IPad Open(Guid guid);
}

/// <summary>
/// Reads whether the assigned push-to-talk key is held, from any window, and
/// catches the next key for "assign". Keyboard and mouse go through
/// GetAsyncKeyState (never blocks). Joysticks go through DirectInput, and ALL
/// DirectInput work runs on one background thread per watcher, one call at a
/// time in the whole process: on the Sim-PC (11.12.2026) a DirectInput Acquire
/// hung while another thread used DirectInput too. Callers (the ducker's 20 ms
/// tick, getStatus, the AeroACARS pipe) only read the thread's last result, so
/// a hanging joystick driver can never stall ducking or the status. If the
/// thread stops answering, a new one takes over (at most every 10 s, at most
/// three times); until then the joystick counts as not pressed.
/// </summary>
public sealed class PttWatcher : IDisposable
{
    internal const int PollMs = 15, StaleMs = 500, HungMs = 1500, RetryMs = 2000;
    internal const int SettleRounds = 5, SettleStepMs = 40;
    private const int MaxRestarts = 3, RestartGapMs = 10_000;

    // One DirectInput call at a time in this process, whichever watcher asks.
    private static readonly object DirectInputLock = new();

    private readonly Func<IPadSource> _sourceFactory;
    private readonly Func<int, bool> _keyDown;
    private readonly object _gate = new();
    private Thread? _thread;
    private int _generation, _restarts;
    private long _lastRestart = long.MinValue / 2;
    private volatile bool _disposed;

    // what the thread should watch, and what it saw (written by the thread)
    private volatile StrongBox<PttBinding>? _want;
    private sealed record Seen(PttBinding For, bool Pressed, long Stamp);
    private volatile Seen? _seen;
    private long _heartbeat;

    // a running capture's joystick half
    private sealed class PadCapture
    {
        public volatile bool Stop;
        public volatile StrongBox<(PttBinding Binding, string? Name)>? Found;
    }
    private volatile PadCapture? _capture;

    public PttWatcher() : this(() => new DirectInputPads(), KeyDownWin) { }

    internal PttWatcher(Func<IPadSource> sourceFactory, Func<int, bool> keyDown)
    {
        _sourceFactory = sourceFactory;
        _keyDown = keyDown;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetKeyNameTextW(int lParam, StringBuilder lpString, int cchSize);

    private static bool KeyDownWin(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>Never blocks: keys are read directly, joysticks from the watcher thread's last poll.</summary>
    public bool IsPressed(PttBinding b)
    {
        if (b.Kind != PttKind.Joystick) return _keyDown(b.Code);
        if (_disposed) return false;
        if (_want?.Value != b) _want = new StrongBox<PttBinding>(b);
        EnsureThread();
        return _seen is { Pressed: true } seen && seen.For == b && Environment.TickCount64 - seen.Stamp <= StaleMs;
    }

    /// <summary>True while the watcher thread is answering (for tests and diagnostics).</summary>
    internal bool ThreadAlive => Environment.TickCount64 - Volatile.Read(ref _heartbeat) <= HungMs;
    internal int Restarts => _restarts;

    private void EnsureThread()
    {
        lock (_gate)
        {
            if (_disposed) return;
            long now = Environment.TickCount64;
            if (_thread is null)
            {
                StartLocked(now);
                return;
            }
            if (now - Volatile.Read(ref _heartbeat) > HungMs && _restarts < MaxRestarts && now - _lastRestart >= RestartGapMs)
            {
                _restarts++;
                _lastRestart = now;      // the gap counts between restarts, not from the first start
                StartLocked(now);   // the hung thread notices the new generation and ends if it ever returns
            }
        }
    }

    private void StartLocked(long now)
    {
        int gen = ++_generation;
        Volatile.Write(ref _heartbeat, now);
        _thread = new Thread(() => Run(gen)) { IsBackground = true, Name = "PilotEars PTT input" };
        _thread.Start();
    }

    private bool Current(int gen) => !_disposed && Volatile.Read(ref _generation) == gen;

    private void Run(int gen)
    {
        IPadSource? src = null;
        IPad? pad = null;
        Guid padGuid = Guid.Empty;
        long retryAt = 0;

        T? Di<T>(Func<T> f) { lock (DirectInputLock) return Current(gen) ? f() : default; }
        void Drop()
        {
            var p = pad; pad = null; padGuid = Guid.Empty;
            if (p is not null) try { Di(() => { p.Dispose(); return 0; }); } catch { }
        }

        try
        {
            while (Current(gen))
            {
                Volatile.Write(ref _heartbeat, Environment.TickCount64);
                if (_capture is { Stop: false } job)
                {
                    try { src ??= Di(_sourceFactory); if (src is not null) CaptureOnThread(gen, src, job); }
                    catch { }
                    if (ReferenceEquals(_capture, job)) Thread.Sleep(PollMs);   // no joysticks: wait for the caller to end it
                    continue;
                }

                if (_want?.Value is { Kind: PttKind.Joystick } want)
                {
                    try
                    {
                        if (pad is not null && padGuid != want.Device) Drop();
                        if (pad is null && Environment.TickCount64 >= retryAt)
                        {
                            src ??= Di(_sourceFactory);
                            var g = want.Device;
                            if (src is not null && Di(() => src.IsAttached(g))) { pad = Di(() => src.Open(g)); padGuid = g; }
                            else retryAt = Environment.TickCount64 + RetryMs;
                        }
                        if (pad is not null)
                        {
                            var p = pad;
                            var buttons = Di(() => p.Buttons()) ?? Array.Empty<bool>();
                            if (!Current(gen)) break;
                            _seen = new Seen(want, want.Code < buttons.Length && buttons[want.Code], Environment.TickCount64);
                        }
                    }
                    catch
                    {
                        Drop();
                        _seen = null;
                        retryAt = Environment.TickCount64 + RetryMs;
                    }
                }
                Thread.Sleep(PollMs);
            }
        }
        finally
        {
            Drop();
            if (src is not null) try { lock (DirectInputLock) src.Dispose(); } catch { }
        }
    }

    private void CaptureOnThread(int gen, IPadSource src, PadCapture job)
    {
        T? Di<T>(Func<T> f) { lock (DirectInputLock) return Current(gen) ? f() : default; }
        var pads = new List<(IPad Pad, Guid Guid, string Name, bool[] Held)>();
        try
        {
            foreach (var (guid, name) in Di(() => src.Attached()) ?? Array.Empty<(Guid, string)>())
            {
                if (job.Stop || !Current(gen)) return;
                try
                {
                    var p = Di(() => src.Open(guid));
                    if (p is null) continue;
                    pads.Add((p, guid, name, (bool[])(Di(() => p.Buttons()) ?? Array.Empty<bool>()).Clone()));
                }
                catch { }
                Volatile.Write(ref _heartbeat, Environment.TickCount64);
            }

            // Right after opening, DirectInput often reports every button as up.
            // A latched switch (e.g. a panel toggle left ON) would then look like
            // a fresh press and be taken at once (Sim-PC 11.12.2026). So settle
            // first and count every button seen held in that time as held.
            for (int r = 0; r < SettleRounds && !job.Stop && Current(gen); r++)
            {
                Thread.Sleep(SettleStepMs);
                Volatile.Write(ref _heartbeat, Environment.TickCount64);
                foreach (var (p, _, _, held) in pads)
                    try { MarkHeld(held, Di(() => p.Buttons()) ?? Array.Empty<bool>()); } catch { }
            }

            while (!job.Stop && Current(gen))
            {
                Volatile.Write(ref _heartbeat, Environment.TickCount64);
                foreach (var (p, guid, name, held) in pads)
                {
                    bool[] now;
                    try { now = Di(() => p.Buttons()) ?? Array.Empty<bool>(); }
                    catch { continue; }
                    for (int i = 0; i < now.Length && i < held.Length && i <= PttBinding.MaxJoystickButton; i++)
                    {
                        if (now[i] && !held[i]) { job.Found = new((new PttBinding(PttKind.Joystick, i, guid), name)); job.Stop = true; return; }
                        if (!now[i]) held[i] = false;
                    }
                }
                Thread.Sleep(PollMs);
            }
        }
        finally
        {
            foreach (var (p, _, _, _) in pads) try { lock (DirectInputLock) p.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Waits for the next key, mouse button (not left/right) or joystick button
    /// that goes down; keys and buttons already held when it starts are ignored.
    /// null after the timeout or when cancelled. Keys are watched here, so they
    /// work even when the joystick side hangs.
    /// </summary>
    public async Task<(PttBinding Binding, string? DeviceName)?> CaptureAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed) return null;
        var job = new PadCapture();
        if (Interlocked.Exchange(ref _capture, job) is { } older) older.Stop = true;
        EnsureThread();
        try
        {
            var heldKeys = new bool[256];
            for (int vk = 0; vk < 256; vk++) heldKeys[vk] = PttBinding.IsAssignableVk(vk) && _keyDown(vk);

            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until && !ct.IsCancellationRequested && !_disposed)
            {
                for (int vk = 0x03; vk <= 0xFE; vk++)
                {
                    bool down = _keyDown(vk);
                    if (down && !heldKeys[vk]) return (PttBinding.ForKey(vk), null);
                    if (!down) heldKeys[vk] = false;
                }
                if (job.Found is { } r) return r.Value;
                EnsureThread();
                try { await Task.Delay(20, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            return job.Found?.Value;
        }
        finally
        {
            job.Stop = true;
            Interlocked.CompareExchange(ref _capture, null, job);
        }
    }

    /// <summary>Adds every button held in <paramref name="now"/> to <paramref name="held"/>.</summary>
    internal static void MarkHeld(bool[] held, bool[] now)
    {
        for (int i = 0; i < held.Length && i < now.Length; i++) held[i] |= now[i];
    }

    /// <summary>The key's name as Windows shows it (in the system language), or null.</summary>
    public static string? KeyName(int vk)
    {
        if (PttBinding.IsMouseVk(vk)) return null;
        uint scan = MapVirtualKeyW((uint)vk, 0 /* MAPVK_VK_TO_VSC */);
        if (scan == 0) return FallbackName(vk);
        int lParam = (int)(scan << 16);
        // navigation keys, right Ctrl/Alt, numpad divide etc. are "extended"
        if (vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E
            or 0x6F or 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D or 0x90)
            lParam |= 1 << 24;
        var sb = new StringBuilder(64);
        return GetKeyNameTextW(lParam, sb, sb.Capacity) > 0 ? sb.ToString() : FallbackName(vk);
    }

    /// <summary>
    /// Name for keys Windows has no text for. F13–F24 (often sent by joystick
    /// software and macro keys) would otherwise show as "VK 124" (Sim-PC 11.12.2026).
    /// </summary>
    internal static string? FallbackName(int vk) => vk is >= 0x70 and <= 0x87 ? $"F{vk - 0x6F}" : null;

    public void Dispose()
    {
        _disposed = true;
        if (_capture is { } c) c.Stop = true;
    }
}

/// <summary>Joysticks through DirectInput: non-exclusive, background (the default cooperative level).</summary>
internal sealed class DirectInputPads : IPadSource
{
    private readonly IDirectInput8 _di = DInput.DirectInput8Create();

    public IReadOnlyList<(Guid Guid, string Name)> Attached() =>
        _di.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
           .Select(i => (i.InstanceGuid, i.InstanceName ?? i.ProductName ?? "")).ToList();

    public bool IsAttached(Guid guid) => _di.IsDeviceAttached(guid);

    public IPad Open(Guid guid)
    {
        var dev = _di.CreateDevice(guid);
        try
        {
            dev.SetDataFormat<RawJoystickState>();
            dev.Acquire();
            return new Pad(dev);
        }
        catch { dev.Dispose(); throw; }
    }

    public void Dispose() => _di.Dispose();

    private sealed class Pad(IDirectInputDevice8 dev) : IPad
    {
        public bool[] Buttons() { dev.Poll(); return dev.GetCurrentJoystickState().Buttons; }
        public void Dispose() { try { dev.Unacquire(); } catch { } dev.Dispose(); }
    }
}
