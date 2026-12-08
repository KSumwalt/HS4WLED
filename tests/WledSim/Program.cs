using HSPI_WLED.Core;
using Newtonsoft.Json.Linq;

int failures = 0;
void Check(bool cond, string what) { Console.WriteLine((cond ? "PASS " : "FAIL ") + what); if (!cond) failures++; }
async Task<bool> WaitFor(Func<bool> cond, int ms = 4000) { var end = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < end) { if (cond()) return true; await Task.Delay(50); } return cond(); }

// ---- pure command tests
Check(WledCommands.BriToPercent(255) == 100 && WledCommands.BriToPercent(1) == 1 && WledCommands.BriToPercent(0) == 0, "brightness 0-255 -> percent");
Check(WledCommands.PercentToBri(50) == 128 && WledCommands.PercentToBri(100) == 255, "percent -> brightness");
Check((bool)WledCommands.MasterControl(0)["on"] == false, "HS 0 -> off");
Check(WledCommands.MasterControl(255)["bri"] == null, "HS 255 -> on at last level");
Check(WledCommands.NextFreeSegmentId(new[] { 0, 1, 3 }, 16) == 2, "next free segment id");
try { WledCommands.ValidateSlot(251); Check(false, "slot 251 rejected"); } catch (ArgumentOutOfRangeException) { Check(true, "slot 251 rejected"); }

// ---- live tests against simulated controller
var sim = new FakeWled();
var app = sim.Build(18080);
await app.StartAsync();
var host = "127.0.0.1:18080";

var info = await WledConnection.GetInfoAsync(host);
Check((string)info["mac"] == "AABBCCDDEEFF", "add-by-IP reads MAC from /json/info");

var conn = new WledConnection("aabbccddeeff", host) { PollSeconds = 2 };
int stateEvents = 0; int presetEvents = 0;
conn.StateChanged += _ => Interlocked.Increment(ref stateEvents);
conn.PresetsChanged += _ => Interlocked.Increment(ref presetEvents);
conn.Log += m => Console.WriteLine("   log: " + m);
conn.Start();
Check(await WaitFor(() => conn.WebSocketConnected && conn.State != null), "WebSocket connects and receives state");
Check(WledCommands.MasterValue(conn.State) == 50, "initial HS light value = 50%");

// Bi-directional: someone else (Node-RED / WLED app) changes the controller
sim.Apply(JObject.Parse(@"{""bri"":255}"));
Check(await WaitFor(() => WledCommands.MasterValue(conn.State) == 100), "external brightness change arrives via WebSocket");
sim.Apply(JObject.Parse(@"{""on"":false}"));
Check(await WaitFor(() => WledCommands.MasterValue(conn.State) == 0), "external off arrives via WebSocket");

// HomeSeer controls
await conn.PostStateAsync(WledCommands.MasterControl(30));
Check((bool)sim.State["on"] && (int)sim.State["bri"] == 77, "HS dim to 30% -> WLED on, bri 77");

// Segments: create two, rename, delete
await conn.PostStateAsync(WledCommands.SegmentEdit(JObject.Parse(@"{""id"":0,""start"":0,""stop"":20,""n"":""Left""}"), conn.Info));
var newId = WledCommands.NextFreeSegmentId(conn.CurrentSegmentIds(), 16);
await conn.PostStateAsync(WledCommands.SegmentEdit(JObject.Parse(@"{""id"":" + newId + @",""start"":20,""stop"":40,""n"":""Middle"",""on"":true}"), conn.Info));
await conn.PostStateAsync(WledCommands.SegmentEdit(JObject.Parse(@"{""id"":2,""start"":40,""stop"":60,""n"":""Right"",""on"":true}"), conn.Info));
Check(conn.CurrentSegmentIds().SequenceEqual(new[] { 0, 1, 2 }), "three segments created");
try { WledCommands.SegmentEdit(JObject.Parse(@"{""id"":3,""start"":50,""stop"":70}"), conn.Info); Check(false, "stop past LED count rejected"); }
catch (ArgumentException) { Check(true, "stop past LED count rejected"); }
await conn.PostStateAsync(WledCommands.SegmentControl(1, 0));
Check((bool)((JArray)sim.State["seg"])[1]["on"] == false, "HS segment feature off -> that segment off");

// Capture an HS preset (3 segments)
var p3 = new HsPreset { Id = 1, Name = "Three zones", State = WledCommands.CaptureState(conn.State), IncludeBrightness = true, IncludeOnOff = true };
Check(((JArray)p3.State["seg"]).Count == 3 && ((JArray)p3.State["seg"])[0]["len"] == null, "preset captures 3 segments, drops read-only keys");

// Change to a single segment, capture second preset
await conn.PostStateAsync(WledCommands.DeleteSegment(2));
await conn.PostStateAsync(WledCommands.DeleteSegment(1));
await conn.PostStateAsync(WledCommands.SegmentEdit(JObject.Parse(@"{""id"":0,""start"":0,""stop"":60,""n"":""All""}"), conn.Info));
var p1 = new HsPreset { Id = 2, Name = "One zone", State = WledCommands.CaptureState(conn.State), IncludeBrightness = false, IncludeOnOff = true };
Check(conn.CurrentSegmentIds().Count == 1, "segments deleted back to one");

// Apply HS preset: no flash writes, layout restored exactly
var writesBefore = sim.FlashWrites;
await conn.PostStateAsync(WledCommands.ApplyBody(p3, conn.CurrentSegmentIds()));
var names = ((JArray)sim.State["seg"]).Select(s => (string)s["n"]).ToArray();
Check(names.SequenceEqual(new[] { "Left", "Middle", "Right" }), "apply restores the 3-segment layout");
Check(sim.FlashWrites == writesBefore, "apply writes nothing to WLED flash");
sim.Apply(JObject.Parse(@"{""bri"":10}"));
await WaitFor(() => (int?)conn.State["bri"] == 10);
await conn.PostStateAsync(WledCommands.ApplyBody(p1, conn.CurrentSegmentIds()));
Check(((JArray)sim.State["seg"]).Count == 1, "apply removes segments not in the preset");
Check((int)sim.State["bri"] == 10, "preset without brightness leaves brightness alone");

// Push both presets to the SAME slot: slot overwritten, presets.json doesn't grow
await conn.PostStateAsync(WledCommands.PushBody(p3, 5, conn.CurrentSegmentIds()));
var countAfterFirst = sim.Presets.Count;
await conn.PostStateAsync(WledCommands.PushBody(p1, 5, conn.CurrentSegmentIds()));
Check(sim.Presets.Count == countAfterFirst, "second push to slot 5 overwrites, preset count unchanged");
Check((string)sim.Presets["5"]["n"] == "One zone", "slot 5 now holds the latest HS preset");
Check(await WaitFor(() => conn.WledPresets.TryGetValue(5, out var n) && n == "One zone"), "WLED preset list refreshes after presets.json changes");

// Apply with a HomeSeer-defined preset ID (Karl: e.g. always 1): layout shown, saved into slot 1, slot 1 reported active
var countBefore = sim.Presets.Count;
await conn.PostStateAsync(WledCommands.PushBody(p3, 1, conn.CurrentSegmentIds()));
Check(((JArray)sim.State["seg"]).Count == 3 && (int)sim.State["ps"] == 1, "apply with ID 1 shows the layout and WLED reports preset 1 active");
await conn.PostStateAsync(WledCommands.PushBody(p1, 1, conn.CurrentSegmentIds()));
Check(((JArray)sim.State["seg"]).Count == 1 && (int)sim.State["ps"] == 1 && (string)sim.Presets["1"]["n"] == "One zone", "applying another preset with ID 1 replaces slot 1");
Check(sim.Presets.Count == countBefore + 1, "repeated applies to ID 1 use only one slot");
Check(await WaitFor(() => (int?)conn.State["ps"] == 1), "HomeSeer sees preset 1 as active via WebSocket");

// Segment on while strip is off turns the strip on (Karl confirmed)
await conn.PostStateAsync(WledCommands.MasterControl(0));
await conn.PostStateAsync(WledCommands.SegmentControl(0, 255));
Check((bool)sim.State["on"], "turning a segment on turns the whole strip on");

// ---- effects, colors, speed, intensity, mirror
Check(await WaitFor(() => conn.Effects.Count > 0 && conn.Palettes.Count > 0), "effect and palette lists loaded from the controller");
Check(!conn.Effects.ContainsKey(4) && !conn.Effects.ContainsKey(6) && conn.Effects[5] == "Rainbow", "reserved effect ids left out, ids kept");
await conn.PostStateAsync(WledCommands.SegmentEdit(JObject.Parse(@"{""id"":0,""fx"":5,""sx"":200,""ix"":30,""pal"":3,""mi"":true,""rev"":true,""col"":[""#FF0000"",""00ff00"",[0,0,255]]}"), conn.Info));
var s0 = (JObject)((JArray)sim.State["seg"])[0];
Check((int)s0["fx"] == 5 && (int)s0["sx"] == 200 && (int)s0["ix"] == 30 && (int)s0["pal"] == 3, "segment effect, speed, intensity and palette set");
Check((bool)s0["mi"] && (bool)s0["rev"], "segment mirror and reverse set");
Check(WledCommands.PrimaryHex(s0) == "ff0000" && WledCommands.ToHex(((JArray)s0["col"])[1]) == "00ff00" && WledCommands.ToHex(((JArray)s0["col"])[2]) == "0000ff", "three segment colors set from hex and arrays");
await conn.PostStateAsync(WledCommands.SegmentColor(0, "#336699"));
s0 = (JObject)((JArray)sim.State["seg"])[0];
Check(WledCommands.PrimaryHex(s0) == "336699" && WledCommands.ToHex(((JArray)s0["col"])[1]) == "00ff00", "HS color picker changes primary color only");
await conn.PostStateAsync(WledCommands.SegmentValue(0, "sx", 999));
Check((int)((JArray)sim.State["seg"])[0]["sx"] == 255, "speed clamped to 255");
try { WledCommands.SegmentEdit(JObject.Parse(@"{""id"":0,""col"":[""nothex""]}"), conn.Info); Check(false, "bad color rejected"); }
catch (ArgumentException) { Check(true, "bad color rejected"); }

// ---- timed light
await conn.PostStateAsync(WledCommands.TimerBody(durationMinutes: 15, mode: 3, targetBri: WledCommands.PercentToBri(40)));
var nlState = (JObject)sim.State["nl"];
Check((int)nlState["dur"] == 15 && (int)nlState["mode"] == 3 && (int)nlState["tbri"] == 102 && !(bool)nlState["on"], "timer settings saved without starting");
await conn.PostStateAsync(WledCommands.MasterControl(0));
await conn.PostStateAsync(WledCommands.TimerBody(on: true));
Check((bool)sim.State["nl"]["on"] && (bool)sim.State["on"], "starting the timer turns the light on");
Check(await WaitFor(() => WledCommands.TimerStatus(conn.State["nl"] as JObject) == "On, 15 min left"), "timer status reaches HomeSeer: " + WledCommands.TimerStatus(conn.State["nl"] as JObject));
await conn.PostStateAsync(WledCommands.TimerBody(on: false));
Check(!(bool)sim.State["nl"]["on"] && WledCommands.TimerStatus(conn.State["nl"] as JObject) == "", "timer stopped");
try { WledCommands.TimerBody(durationMinutes: 0); Check(false, "timer duration 0 rejected"); } catch (ArgumentException) { Check(true, "timer duration 0 rejected"); }

// ---- sensors
var sensors = WledCommands.Sensors(conn.Info);
Check(sensors.Count == 2, "two usermod sensors found");
Check(sensors[0].Name == "Temperature" && sensors[0].Number == 21.5 && sensors[0].Text == "21.5°C", "temperature reading: " + sensors[0].Text);
Check(sensors[1].Number == null && sensors[1].Text == "motion", "text sensor with HTML stripped: " + sensors[1].Text);
Check(WledCommands.Slug("PIR sensor") == "pir_sensor", "sensor address slug");

// Push with restore: lights return to what they showed before
await conn.PostStateAsync(WledCommands.ApplyBody(p3, conn.CurrentSegmentIds()));
var before = (JObject)conn.State.DeepClone();
await conn.PostStateAsync(WledCommands.PushBody(p1, 7, conn.CurrentSegmentIds()));
await conn.PostStateAsync(WledCommands.RestoreBody(before, conn.CurrentSegmentIds()));
Check(((JArray)sim.State["seg"]).Count == 3 && ((JArray)sim.Presets["7"]["seg"]).Count(s => (int)s["stop"] > 0) == 1, "push to slot 7 then restore previous layout");

// Loading the WLED slot reproduces the pushed layout
await conn.PostStateAsync(new JObject { ["ps"] = 5 });
Check(((JArray)sim.State["seg"]).Count == 1 && (int)sim.State["ps"] == 5, "loading WLED preset 5 shows the pushed layout");

// Fallback: WebSocket goes away, polling keeps HS in sync
conn.Dispose();
sim.WsEnabled = false;
var conn2 = new WledConnection("aabbccddeeff", host) { PollSeconds = 2 };
conn2.Start();
Check(await WaitFor(() => conn2.Online && !conn2.WebSocketConnected), "without WebSocket, polling marks controller online");
sim.Apply(JObject.Parse(@"{""bri"":200,""on"":true}"));
Check(await WaitFor(() => WledCommands.MasterValue(conn2.State) == 78, 5000), "polling picks up external change");
await app.StopAsync();
Check(await WaitFor(() => !conn2.Online, 8000), "controller marked offline when unreachable");
conn2.Dispose();

Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
return failures;
