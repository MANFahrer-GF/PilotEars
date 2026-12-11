using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PilotEars.Control;

/// <summary>
/// Remote control over the named pipe <c>\\.\pipe\PilotEars.v1</c>: one JSON
/// message per line (UTF-8, \n). Only the current Windows user can connect,
/// never from the network. Several clients at once; all of them see the same
/// controller and get every status change as an event.
/// </summary>
public sealed class PipeServer : IDisposable
{
    public const string DefaultPipeName = "PilotEars.v1";
    public const int MaxClients = 8;
    public const int MaxLineBytes = 1 << 20;          // a request longer than 1 MiB is refused
    private const int BufferBytes = 64 * 1024;         // replies never wait for the client to read
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    private readonly PilotEarsController _ctl;
    private readonly string _pipeName;
    private readonly string _appVersion;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Client> _clients = new();
    private Task? _acceptLoop;
    private bool _ownsName;   // our first instance was created with FirstPipeInstance

    /// <summary>A client sent <c>showWindow</c> (or a second app start asked for the window).</summary>
    public event Action? ShowWindowRequested;
    /// <summary>A client sent <c>shutdown</c>; raised after the answer went out.</summary>
    public event Action? ShutdownRequested;
    /// <summary>
    /// A client sent <c>showWindow</c> with <c>update: true</c> while an update was
    /// ready; raised after the answer went out (the app installs it and restarts).
    /// </summary>
    public event Action? ApplyUpdateRequested;
    /// <summary>Version of the update that is downloaded and ready to install, else null (set by the app).</summary>
    public Func<string?>? PendingUpdateVersion { get; set; }

    public PipeServer(PilotEarsController controller, string appVersion, string pipeName = DefaultPipeName)
    {
        _ctl = controller;
        _appVersion = appVersion;
        _pipeName = pipeName;
    }

    public string PipeName => _pipeName;
    public int ClientCount { get { lock (_clients) return _clients.Count; } }

    public void Start() => _acceptLoop ??= Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                // The very first instance must be new: if someone else (another user
                // session, or a squatter) already holds the name, we never join their
                // pipe under their ACL — we stay without remote control and retry.
                pipe = CreatePipe(first: !_ownsName);
                _ownsName = true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // all instances busy (MaxClients) or the name is held by someone else
                try { await Task.Delay(_ownsName ? 500 : 2000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                pipe.Dispose();
                continue;
            }
            var client = new Client(this, pipe);
            lock (_clients) _clients.Add(client);
            _ = client.RunAsync(ct).ContinueWith(_ => { lock (_clients) _clients.Remove(client); }, TaskScheduler.Default);
        }
    }

    // Current user only (full access), network logons explicitly denied.
    private NamedPipeServerStream CreatePipe(bool first)
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var me = identity.User ?? throw new InvalidOperationException("no user SID");
        security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                                                  PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, MaxClients, PipeTransmissionMode.Byte,
                                               PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0),
                                               BufferBytes, BufferBytes, security);
    }

    public void Dispose()
    {
        _cts.Cancel();
        Client[] clients;
        lock (_clients) clients = _clients.ToArray();
        foreach (var c in clients) c.Close();
        try { _acceptLoop?.Wait(2000); } catch { }
    }

    // ═══════════════════════════ commands ═══════════════════════════

    private async Task<JsonNode?> ExecuteAsync(string cmd, JsonObject args, Client client)
    {
        switch (cmd)
        {
            case "hello":
                return new JsonObject { ["api"] = PilotEarsController.ApiVersion, ["appVersion"] = _appVersion };
            case "getStatus":
            {
                // details only on request (they change all the time), never in status events
                var o = StatusJson(_ctl.Status);
                var details = DetailsJson(_ctl.GetDetails());
                // 2.0.6: AeroACARS offers "update now" when this is set
                details["update"] = PendingUpdateVersion?.Invoke() is { } v ? new JsonObject { ["version"] = v } : null;
                o["details"] = details;
                return o;
            }
            case "getDevices":
                return new JsonObject
                {
                    ["render"] = new JsonArray(_ctl.GetDevices().Select(d => (JsonNode)new JsonObject
                    {
                        ["id"] = d.Id, ["name"] = d.Name, ["isDefault"] = d.IsDefault,
                    }).ToArray()),
                };
            case "start":
                return StatusJson(await Task.Run(_ctl.Start).ConfigureAwait(false));
            case "stop":
                return StatusJson(await Task.Run(_ctl.Stop).ConfigureAwait(false));
            case "getConfig":
                return ConfigJson(_ctl.Config);
            case "setConfig":
                return ConfigJson(await Task.Run(() => _ctl.SetConfig(args, client)).ConfigureAwait(false));
            case "setBypass":
            {
                bool on = args["on"]?.GetValueKind() switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new ControllerException(ErrorCodes.InvalidValue, "on must be true or false"),
                };
                // hold-to-compare: a client that vanishes while holding must not
                // leave the user listening to the unprocessed signal
                client.HoldsBypass = on;
                await Task.Run(() => _ctl.Bypass = on).ConfigureAwait(false);
                // the connection broke meanwhile: Close() may have released before we switched on
                if (on && client.IsClosed) _ctl.ReleaseBypass();
                return StatusJson(_ctl.Status);
            }
            case "playTestTone":
            {
                var deviceId = await _ctl.PlayTestToneAsync().ConfigureAwait(false);
                return new JsonObject { ["ok"] = true, ["deviceId"] = deviceId };
            }
            case "listPresets":
                return new JsonArray(_ctl.ListPresets().Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Name, ["builtIn"] = p.BuiltIn,
                }).ToArray());
            case "applyPreset":
            {
                var name = args["name"]?.GetValueKind() == JsonValueKind.String ? args["name"]!.GetValue<string>() : null;
                if (string.IsNullOrEmpty(name)) throw new ControllerException(ErrorCodes.InvalidValue, "name is required");
                bool? custom = args["custom"]?.GetValueKind() switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
                return ConfigJson(await Task.Run(() => _ctl.ApplyPreset(name, custom, client)).ConfigureAwait(false));
            }
            case "autoDetectDiscord":
            {
                var d = await _ctl.AutoDetectDiscordAsync().ConfigureAwait(false);
                return new JsonObject { ["deviceId"] = d.DeviceId, ["deviceName"] = d.DeviceNames, ["mechanism"] = d.Mechanism };
            }
            case "testDucking":
            {
                int sessions = await _ctl.TestDuckingAsync().ConfigureAwait(false);
                if (sessions == 0) throw new ControllerException(ErrorCodes.DiscordNotFound, "no Discord session reacted");
                return new JsonObject { ["ok"] = true, ["sessions"] = sessions };
            }
            case "subscribeMeters":
            {
                int hz;
                try { hz = args["hz"]?.GetValue<int>() ?? 15; }
                catch (Exception) { throw new ControllerException(ErrorCodes.InvalidValue, "hz must be a whole number"); }
                if (hz is < 0 or > 30) throw new ControllerException(ErrorCodes.InvalidValue, "hz must be between 0 and 30");
                client.SubscribeMeters(hz);
                return new JsonObject { ["ok"] = true };
            }
            case "showWindow":
            {
                // 2.0.6: update:true installs a ready update (Pilot Ears restarts);
                // without one ready it just shows the window. Older versions ignore
                // the argument and show the window with its update button.
                bool update = args["update"]?.GetValueKind() == JsonValueKind.True;
                if (update && PendingUpdateVersion?.Invoke() is not null)
                {
                    client.AfterReply = () => ApplyUpdateRequested?.Invoke();
                    return new JsonObject { ["ok"] = true, ["updating"] = true };
                }
                ShowWindowRequested?.Invoke();
                return new JsonObject { ["ok"] = true, ["updating"] = false };
            }
            case "shutdown":
                client.AfterReply = () => ShutdownRequested?.Invoke();
                return new JsonObject { ["ok"] = true };
            default:
                throw new ControllerException(ErrorCodes.UnknownCommand, $"unknown command '{cmd}'");
        }
    }

    /// <summary>settings.json fields plus startWithWindows (kept in Windows' Run key).</summary>
    private JsonObject ConfigJson(Settings s)
    {
        var o = ConfigRules.ToJson(s);
        foreach (var f in ConfigRules.InternalFields) o.Remove(f);
        o[ConfigRules.StartWithWindows] = _ctl.StartWithWindows;
        return o;
    }

    public static JsonObject StatusJson(ControllerStatus s) => new()
    {
        ["running"] = s.Running,
        ["state"] = s.State switch { EngineState.Running => "running", EngineState.Reconnecting => "reconnecting", _ => "off" },
        ["bypass"] = s.Bypass,
        ["inputDeviceId"] = s.InputDeviceId,
        ["outputDeviceId"] = s.OutputDeviceId,
        ["vpilotDetected"] = s.VPilotDetected,
        ["duckingActive"] = s.DuckingActive,
        ["preset"] = s.ActivePreset,
        ["presetIsCustom"] = s.ActivePresetIsCustom,
        ["latencyMs"] = s.LatencyMs,
        ["reconnectAttempts"] = s.ReconnectAttempts,
        ["lastError"] = s.LastError is { } e ? new JsonObject { ["code"] = e.Code, ["message"] = e.Message } : null,
    };

    public static JsonObject DetailsJson(ControllerDetails d) => new()
    {
        ["discord"] = new JsonObject
        {
            ["found"] = d.Discord.Found, ["deviceNames"] = d.Discord.DeviceNames, ["sessions"] = d.Discord.Sessions,
            ["ducking"] = d.Discord.Ducking, ["seenApps"] = d.Discord.SeenApps,
        },
        ["sourceSignal"] = d.SourceSignal,
        ["sourcePeakDb"] = R(d.SourcePeakDb, 1),
        ["engine"] = d.Engine is { } e ? new JsonObject
        {
            ["inputFormat"] = e.InputFormat, ["outputFormat"] = e.OutputFormat, ["bufferedMs"] = R(e.BufferedMs, 1),
            ["targetMs"] = R(e.TargetMs, 1), ["driftPpm"] = R(e.DriftPpm, 1), ["underruns"] = e.Underruns,
        } : null,
        ["ptt"] = new JsonObject
        {
            ["binding"] = d.Ptt.Binding, ["kind"] = d.Ptt.Kind, ["code"] = d.Ptt.Code, ["keyName"] = d.Ptt.KeyName,
            ["device"] = d.Ptt.Device, ["button"] = d.Ptt.Button, ["pressed"] = d.Ptt.Pressed, ["capturing"] = d.Ptt.Capturing,
        },
    };

    public static JsonObject MetersJson(in MeterSnapshot m) => new()
    {
        ["inPeak"] = R(m.InPeakDb, 1),
        ["inEnv"] = R(m.InEnvDb, 1),
        ["agcGainDb"] = R(m.AgcGainDb, 1),
        ["limiterReductionDb"] = R(m.LimiterReductionDb, 1),
        ["outPeak"] = R(m.OutPeakDb, 1),
        ["discordLevel"] = R(m.DiscordLevel, 3),
    };

    // + 0.0 turns −0 into 0 (JSON readers dislike "-0")
    private static double R(double v, int digits) => Math.Round(v, digits) + 0.0;

    // ═══════════════════════════ one connection ═══════════════════════════

    private sealed class Client
    {
        private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
        private readonly PipeServer _server;
        private readonly NamedPipeServerStream _pipe;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly object _meterLock = new();
        private CancellationTokenSource? _meterCts;
        private MeterTap? _tap;
        private volatile bool _closed;

        public Action? AfterReply;
        /// <summary>This client switched bypass on and has not switched it off.</summary>
        public volatile bool HoldsBypass;
        public bool IsClosed => _closed;

        public Client(PipeServer server, NamedPipeServerStream pipe)
        {
            _server = server;
            _pipe = pipe;
        }

        public async Task RunAsync(CancellationToken ct)
        {
            var ctl = _server._ctl;
            Action<ControllerStatus> onStatus = s => _ = SendAsync(new JsonObject { ["event"] = "status", ["data"] = StatusJson(s) });
            Action<ControllerError> onError = e => _ = SendAsync(new JsonObject
            {
                ["event"] = "error", ["data"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message },
            });
            ctl.StatusChanged += onStatus;
            ctl.Error += onError;
            try
            {
                var reader = new LineReader(_pipe);
                while (!ct.IsCancellationRequested && !_closed)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;   // client hung up
                    if (line == LineReader.TooLong)
                    {
                        await SendAsync(ErrorReply(null, ErrorCodes.BadRequest, $"request longer than {MaxLineBytes} bytes")).ConfigureAwait(false);
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    // One request after the other, in the order sent: "start" then
                    // "stop" never swap, and getConfig after setConfig sees the change.
                    await HandleLineAsync(line).ConfigureAwait(false);
                }
            }
            catch { /* broken pipe / cancelled */ }
            finally
            {
                ctl.StatusChanged -= onStatus;
                ctl.Error -= onError;
                Close();
            }
        }

        private async Task HandleLineAsync(string line)
        {
            JsonNode? id = null;
            JsonObject reply;
            try
            {
                JsonObject req;
                try { req = JsonNode.Parse(line)?.AsObject() ?? throw new FormatException(); }
                catch (Exception) { throw new ControllerException(ErrorCodes.BadRequest, "not a JSON object"); }
                id = req["id"]?.DeepClone();
                var cmd = req["cmd"]?.GetValueKind() == JsonValueKind.String ? req["cmd"]!.GetValue<string>() : null;
                if (string.IsNullOrEmpty(cmd)) throw new ControllerException(ErrorCodes.BadRequest, "cmd is missing");
                var args = req["args"] switch
                {
                    null => new JsonObject(),
                    JsonObject o => (JsonObject)o.DeepClone(),
                    _ => throw new ControllerException(ErrorCodes.BadRequest, "args must be an object"),
                };
                var result = await _server.ExecuteAsync(cmd, args, this).ConfigureAwait(false);
                reply = new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result };
            }
            catch (ControllerException ex)
            {
                reply = ErrorReply(id, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                reply = ErrorReply(id, ErrorCodes.Internal, ex.Message);
            }
            await SendAsync(reply).ConfigureAwait(false);
            var after = AfterReply;
            AfterReply = null;
            after?.Invoke();
        }

        private static JsonObject ErrorReply(JsonNode? id, string code, string message) => new()
        {
            ["id"] = id?.DeepClone(), ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };

        public void SubscribeMeters(int hz)
        {
            lock (_meterLock)
            {
                _meterCts?.Cancel();
                _meterCts = null;
                _tap?.Dispose();
                _tap = null;
                if (hz == 0 || _closed) return;
                var cts = _meterCts = new CancellationTokenSource();
                var tap = _tap = _server._ctl.CreateMeterTap();
                _ = Task.Run(() => MeterLoopAsync(tap, TimeSpan.FromMilliseconds(1000.0 / hz), cts.Token));
            }
        }

        private async Task MeterLoopAsync(MeterTap tap, TimeSpan period, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(period);
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (tap.Take() is not { } m) continue;   // not running: nothing to send
                    // a client that stops reading must not pile up meter frames
                    if (_writeLock.CurrentCount == 0) continue;
                    await SendAsync(new JsonObject { ["event"] = "meters", ["data"] = MetersJson(m) }).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task SendAsync(JsonObject message)
        {
            if (_closed) return;
            var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");
            // A client that stops reading gets dropped after 5 s instead of
            // piling up events (and memory) forever.
            if (!await _writeLock.WaitAsync(WriteTimeout).ConfigureAwait(false)) { Close(); return; }
            try
            {
                if (_closed) return;
                using var timeout = new CancellationTokenSource(WriteTimeout);
                await _pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                await _pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch { Close(); }
            finally { _writeLock.Release(); }
        }

        public void Close()
        {
            if (_closed) return;
            _closed = true;
            SubscribeMeters(0);
            if (HoldsBypass)
            {
                HoldsBypass = false;
                _server._ctl.ReleaseBypass();   // never blocks: Close() also runs at shutdown
            }
            try { _pipe.Dispose(); } catch { }
        }
    }

    /// <summary>UTF-8 lines with a size limit (StreamReader would buffer any amount).</summary>
    private sealed class LineReader(Stream stream)
    {
        public const string TooLong = "\u0000too long";
        private readonly byte[] _buffer = new byte[8192];
        private readonly MemoryStream _line = new();
        private int _pos, _len;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            _line.SetLength(0);
            while (true)
            {
                if (_pos == _len)
                {
                    _len = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    _pos = 0;
                    if (_len == 0) return _line.Length > 0 ? Decode() : null;
                }
                int nl = Array.IndexOf(_buffer, (byte)'\n', _pos, _len - _pos);
                int end = nl < 0 ? _len : nl;
                _line.Write(_buffer, _pos, end - _pos);
                _pos = nl < 0 ? _len : nl + 1;
                if (_line.Length > MaxLineBytes) return TooLong;
                if (nl >= 0) return Decode();
            }
        }

        private string Decode() => Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).TrimEnd('\r');
    }
}
