using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json.Linq;

/// <summary>Minimal WLED controller simulation: /json/state, /json/si, /json/info, /presets.json, /ws.</summary>
public class FakeWled
{
    public readonly object Lock = new();
    public JObject State = JObject.Parse(@"{""on"":true,""bri"":128,""ps"":-1,""mainseg"":0,
        ""nl"":{""on"":false,""dur"":60,""mode"":1,""tbri"":0,""rem"":-1},
        ""seg"":[{""id"":0,""start"":0,""stop"":60,""len"":60,""grp"":1,""spc"":0,""of"":0,""on"":true,""frz"":false,""bri"":255,""n"":"""",""col"":[[255,160,0],[0,0,0],[0,0,0]],""fx"":0,""sx"":128,""ix"":128,""pal"":0,""sel"":true,""rev"":false,""mi"":false}]}");
    public JObject Presets = JObject.Parse(@"{""0"":{}}");
    public long Pmt = 1000;
    public bool WsEnabled = true;
    public int FlashWrites;
    readonly List<WebSocket> _clients = new();

    public JObject Info() => new JObject {
        ["ver"] = "0.15.0", ["name"] = "Test Strip", ["mac"] = "AABBCCDDEEFF",
        ["leds"] = new JObject { ["count"] = 60, ["maxseg"] = 16 },
        ["fs"] = new JObject { ["pmt"] = Pmt },
        ["u"] = new JObject { ["Temperature"] = new JArray(21.5, "°C"), ["PIR sensor"] = new JArray("<i>motion</i>") } };
    public static readonly string[] EffectNames = { "Solid", "Blink", "Breathe", "Wipe", "RSVD", "Rainbow", "-" };
    public static readonly string[] PaletteNames = { "Default", "* Random Cycle", "Party", "Ocean" };

    public void Apply(JObject body)
    {
        lock (Lock)
        {
            if (body["ps"] != null && (int)body["ps"] > 0)
            {
                var p = Presets[((int)body["ps"]).ToString()] as JObject;
                if (p != null) { var copy = (JObject)p.DeepClone(); copy.Remove("n"); copy.Remove("ib"); copy.Remove("sb"); Apply(copy); State["ps"] = (int)body["ps"]; }
            }
            if (body["on"] != null) State["on"] = body["on"];
            if (body["nl"] is JObject nl)
            {
                var cur = (JObject)State["nl"];
                foreach (var p in nl.Properties()) cur[p.Name] = p.Value.DeepClone();
                cur["rem"] = (bool)cur["on"] ? (int)cur["dur"] * 60 : -1;
            }
            if (body["bri"] != null) State["bri"] = body["bri"];
            if (body["mainseg"] != null) State["mainseg"] = body["mainseg"];
            if (body["seg"] is JArray segs)
            {
                var list = (JArray)State["seg"];
                foreach (JObject s in segs)
                {
                    var id = (int)s["id"];
                    var existing = list.OfType<JObject>().FirstOrDefault(x => (int)x["id"] == id);
                    if (s["stop"] != null && (int)s["stop"] == 0) { existing?.Remove(); continue; }
                    if (existing == null) { existing = new JObject { ["id"] = id, ["start"] = 0, ["stop"] = 0, ["on"] = true, ["bri"] = 255, ["n"] = "", ["grp"] = 1, ["spc"] = 0, ["of"] = 0 }; list.Add(existing); }
                    foreach (var p in s.Properties())
                    {
                        if (p.Name == "col" && existing["col"] is JArray curCol && p.Value is JArray newCol)
                        {
                            // WLED updates colors by position: a 1-entry col only changes the primary color.
                            for (var i = 0; i < newCol.Count; i++)
                                if (i < curCol.Count) curCol[i] = newCol[i].DeepClone(); else curCol.Add(newCol[i].DeepClone());
                            continue;
                        }
                        existing[p.Name] = p.Value.DeepClone();
                    }
                    existing["len"] = (int)existing["stop"] - (int)existing["start"];
                }
                State["seg"] = new JArray(list.OfType<JObject>().OrderBy(x => (int)x["id"]));
                if (body["ps"] == null) State["ps"] = -1;
            }
            if (body["psave"] != null)
            {
                var slot = (int)body["psave"];
                var snap = (JObject)State.DeepClone(); snap.Remove("ps");
                foreach (JObject s in (JArray)snap["seg"]) s.Remove("len");
                // Real WLED (sb:true) stores {"stop":0} for unused slots so loading the preset removes extra segments.
                var used = ((JArray)snap["seg"]).Select(x => (int)x["id"]).ToHashSet();
                for (var i = 0; i < 16; i++) if (!used.Contains(i)) ((JArray)snap["seg"]).Add(new JObject { ["id"] = i, ["stop"] = 0 });
                snap["n"] = body["n"];
                Presets[slot.ToString()] = snap;
                Pmt++; FlashWrites++;
                State["ps"] = slot;
            }
            if (body["pdel"] != null) { Presets.Remove(((int)body["pdel"]).ToString()); Pmt++; FlashWrites++; }
        }
        Broadcast();
    }

    public string Full() { lock (Lock) return new JObject { ["state"] = State.DeepClone(), ["info"] = Info() }.ToString(); }

    public void Broadcast()
    {
        var bytes = Encoding.UTF8.GetBytes(Full());
        lock (_clients)
            foreach (var c in _clients.Where(c => c.State == WebSocketState.Open).ToList())
                c.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).Wait();
    }

    public int WsClientCount { get { lock (_clients) return _clients.Count(c => c.State == WebSocketState.Open); } }

    public WebApplication Build(int port)
    {
        var b = WebApplication.CreateBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = b.Build();
        app.UseWebSockets();
        app.MapGet("/json/info", () => Results.Text(Info().ToString(), "application/json"));
        app.MapGet("/json/eff", () => Results.Text(new JArray(EffectNames).ToString(), "application/json"));
        app.MapGet("/json/pal", () => Results.Text(new JArray(PaletteNames).ToString(), "application/json"));
        app.MapGet("/json/si", () => Results.Text(Full(), "application/json"));
        app.MapGet("/json/state", () => { lock (Lock) return Results.Text(State.ToString(), "application/json"); });
        app.MapGet("/presets.json", () => { lock (Lock) return Results.Text(Presets.ToString(), "application/json"); });
        app.MapPost("/json/state", async (HttpRequest req) =>
        {
            var body = JObject.Parse(await new StreamReader(req.Body).ReadToEndAsync());
            Apply(body);
            lock (Lock) return Results.Text((bool?)body["v"] == true ? State.ToString() : "{\"success\":true}", "application/json");
        });
        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!WsEnabled || !ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 404; return; }
            var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            lock (_clients) _clients.Add(ws);
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult r;
                try { r = await ws.ReceiveAsync(buf, CancellationToken.None); } catch { break; }
                if (r.MessageType == WebSocketMessageType.Close) break;
                var msg = JObject.Parse(Encoding.UTF8.GetString(buf, 0, r.Count));
                if ((bool?)msg["v"] == true) await ws.SendAsync(Encoding.UTF8.GetBytes(Full()), WebSocketMessageType.Text, true, CancellationToken.None);
                else Apply(msg);
            }
            lock (_clients) _clients.Remove(ws);
        });
        return app;
    }
}
