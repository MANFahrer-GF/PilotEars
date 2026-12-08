// PipeProbe — checks the PilotEars remote-control pipe without AeroACARS.
//
//   PipeProbe                 hello, getStatus, start, 3 s of meters, stop
//   PipeProbe --no-start      hello, getStatus, getDevices, listPresets only
//   PipeProbe --pipe NAME     another pipe name (tests)
//   PipeProbe <cmd> [args]    one command; args as JSON or key=value pairs, e.g.
//                             PipeProbe applyPreset name=VATSIM
//                             PipeProbe setConfig normalizerTargetDb=-16 duckEnabled=false
//
// Every line sent (>) and received (<) is printed. Exit code 0 = all answers ok.

using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

var argsList = args.ToList();
string pipeName = "PilotEars.v1";
int pi = argsList.IndexOf("--pipe");
if (pi >= 0 && pi + 1 < argsList.Count) { pipeName = argsList[pi + 1]; argsList.RemoveRange(pi, 2); }
bool noStart = argsList.Remove("--no-start");

using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
try { await pipe.ConnectAsync(3000); }
catch (TimeoutException)
{
    Console.Error.WriteLine($"No PilotEars listening on \\\\.\\pipe\\{pipeName}. Start PilotEars (or PilotEars.exe --headless) first.");
    return 2;
}

var utf8 = new UTF8Encoding(false);
var reader = new StreamReader(pipe, utf8);
var writeLock = new SemaphoreSlim(1, 1);
var pending = new Dictionary<int, TaskCompletionSource<JsonObject>>();
int nextId = 1, failures = 0, meterEvents = 0;

// reader: answers go to their request, events are printed
var readLoop = Task.Run(async () =>
{
    try
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            var msg = JsonNode.Parse(line)!.AsObject();
            if (msg["event"]?.GetValue<string>() is { } ev)
            {
                if (ev == "meters") meterEvents++;
                Console.WriteLine($"< event {ev}: {msg["data"]?.ToJsonString()}");
                continue;
            }
            Console.WriteLine($"< {line}");
            TaskCompletionSource<JsonObject>? tcs = null;
            if (msg["id"]?.GetValue<int>() is { } id) lock (pending) pending.Remove(id, out tcs);
            tcs?.SetResult(msg);
        }
    }
    catch (Exception ex) { Console.Error.WriteLine("read: " + ex.Message); }
});

async Task<JsonObject> Call(string cmd, JsonObject? a = null)
{
    int id = nextId++;
    var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
    lock (pending) pending[id] = tcs;
    var req = new JsonObject { ["id"] = id, ["cmd"] = cmd };
    if (a is not null) req["args"] = a;
    var text = req.ToJsonString();
    Console.WriteLine($"> {text}");
    await writeLock.WaitAsync();
    try { await pipe.WriteAsync(utf8.GetBytes(text + "\n")); await pipe.FlushAsync(); }
    finally { writeLock.Release(); }
    var done = await Task.WhenAny(tcs.Task, Task.Delay(10000));
    if (done != tcs.Task) { failures++; Console.Error.WriteLine($"  !! no answer to {cmd} within 10 s"); return new JsonObject(); }
    var reply = tcs.Task.Result;
    if (reply["ok"]?.GetValue<bool>() != true) failures++;
    return reply;
}

if (argsList.Count > 0)
{
    // single command mode
    var a = argsList.Count > 1 ? ParseArgs(argsList.Skip(1).ToList()) : null;
    await Call(argsList[0], a);
    return failures == 0 ? 0 : 1;
}

var hello = await Call("hello", new JsonObject { ["client"] = "PipeProbe", ["clientVersion"] = "1" });
Console.WriteLine($"  api {hello["result"]?["api"]}, PilotEars {hello["result"]?["appVersion"]}");
await Call("getStatus");

if (noStart)
{
    await Call("getDevices");
    await Call("listPresets");
}
else
{
    var started = await Call("start");
    bool weStarted = started["ok"]?.GetValue<bool>() == true;
    if (!weStarted && started["error"]?["code"]?.GetValue<string>() == "already_running") { failures--; Console.WriteLine("  (was already running — leaving it on)"); }
    await Call("subscribeMeters", new JsonObject { ["hz"] = 10 });
    await Task.Delay(3000);
    await Call("subscribeMeters", new JsonObject { ["hz"] = 0 });
    Console.WriteLine($"  {meterEvents} meter events in 3 s");
    if (weStarted) await Call("stop");
}

Console.WriteLine(failures == 0 ? "OK" : $"{failures} request(s) failed");
return failures == 0 ? 0 : 1;

// JSON object, or key=value pairs (values that parse as JSON stay numbers/bools/null)
static JsonObject ParseArgs(List<string> parts)
{
    var joined = string.Join(' ', parts);
    if (joined.TrimStart().StartsWith('{')) return JsonNode.Parse(joined)!.AsObject();
    var obj = new JsonObject();
    foreach (var p in parts)
    {
        int eq = p.IndexOf('=');
        if (eq <= 0) throw new ArgumentException($"expected key=value, got '{p}'");
        var raw = p[(eq + 1)..];
        JsonNode? value;
        try { value = JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { value = JsonValue.Create(raw); }
        obj[p[..eq]] = value;
    }
    return obj;
}
