using System;
using System.Linq;
using System.Net;
using System.Threading;
using HomeSeer.PluginSdk.Logging;
using HSPI_WLED.Core;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED
{
    /// <summary>Backend for html/WLED/wled.html (the "WLED Manager" page) and the preset operations.</summary>
    public partial class HSPI
    {
        public override string PostBackProc(string page, string data, string user, int userRights)
        {
            JObject req;
            try
            {
                req = ParseRequest(data);
            }
            catch (Exception ex)
            {
                return Error("Bad request: " + ex.Message);
            }

            try
            {
                var action = (string)req["action"];
                LogDbg($"Page action {action} from {user}");
                switch (action)
                {
                    case "list": return Ok(ListAll());
                    case "addDevice": return Ok(AddDevice((string)req["host"]));
                    case "updateDevice": return Ok(UpdateDevice((string)req["key"], (string)req["host"], (string)req["name"], req["defaultSlot"]));
                    case "removeDevice": return Ok(RemoveDevice((string)req["key"]));
                    case "getDevice": return Ok(DeviceDetails((string)req["key"]));
                    case "setSegment": return Ok(SetSegment((string)req["key"], (JObject)req["seg"]));
                    case "addSegment": return Ok(AddSegment((string)req["key"], (JObject)req["seg"]));
                    case "setTimer": return Ok(SetTimer(req));
                    case "deleteSegment": return Ok(DeleteSegment((string)req["key"], (int)req["id"]));
                    case "savePreset": return Ok(SavePreset(req));
                    case "recapturePreset": return Ok(RecapturePreset((int)req["id"]));
                    case "applyPreset": ApplyHsPreset((int)req["id"]); return Ok(new JObject());
                    case "pushPreset": return Ok(PushHsPreset((int)req["id"]));
                    case "deletePreset": return Ok(DeletePreset((int)req["id"], (bool?)req["deleteFromWled"] ?? false));
                    default: return Error("Unknown action: " + action);
                }
            }
            catch (Exception ex)
            {
                var msg = ex.GetBaseException().Message;
                Log(ELogType.Warning, "WLED Manager: " + msg);
                return Error(msg);
            }
        }

        /// <summary>Accepts a raw JSON body, or form data with the JSON in a "json" field.</summary>
        private static JObject ParseRequest(string data)
        {
            data = (data ?? "").Trim();
            if (data.StartsWith("{")) return JObject.Parse(data);
            foreach (var pair in data.Split('&'))
            {
                var kv = pair.Split(new[] { '=' }, 2);
                if (kv.Length == 2 && kv[0] == "json") return JObject.Parse(WebUtility.UrlDecode(kv[1]));
            }
            var decoded = WebUtility.UrlDecode(data);
            if (decoded.StartsWith("{")) return JObject.Parse(decoded);
            throw new ArgumentException("expected JSON");
        }

        private static string Ok(JToken result) => new JObject { ["ok"] = true, ["result"] = result }.ToString(Newtonsoft.Json.Formatting.None);
        private static string Error(string msg) => new JObject { ["ok"] = false, ["error"] = msg }.ToString(Newtonsoft.Json.Formatting.None);

        // ---------------------------------------------------------------- devices

        private JObject ListAll()
        {
            var devices = new JArray();
            var presets = new JArray();
            lock (_store.SyncRoot)
            {
                foreach (var d in _store.Data.Devices)
                {
                    _connections.TryGetValue(d.Key, out var c);
                    devices.Add(new JObject
                    {
                        ["key"] = d.Key,
                        ["name"] = d.Name,
                        ["host"] = d.Host,
                        ["defaultSlot"] = d.DefaultPresetSlot,
                        ["ref"] = d.DeviceRef,
                        ["online"] = c?.Online ?? false,
                        ["live"] = c?.WebSocketConnected ?? false,
                    });
                }
                foreach (var p in _store.Data.Presets.OrderBy(p => p.Name))
                    presets.Add(PresetJson(p));
            }
            return new JObject { ["devices"] = devices, ["presets"] = presets };
        }

        private static JObject PresetJson(HsPreset p) => new JObject
        {
            ["id"] = p.Id,
            ["name"] = p.Name,
            ["deviceKey"] = p.DeviceKey,
            ["wledPresetId"] = p.WledPresetId,
            ["includeBrightness"] = p.IncludeBrightness,
            ["includeOnOff"] = p.IncludeOnOff,
            ["autoPush"] = p.AutoPush,
            ["segmentCount"] = (p.State?["seg"] as JArray)?.Count ?? 0,
            ["segments"] = new JArray(((p.State?["seg"] as JArray) ?? new JArray()).OfType<JObject>()
                .Select(s => new JObject { ["id"] = s["id"], ["n"] = s["n"], ["start"] = s["start"], ["stop"] = s["stop"] })),
            ["savedUtc"] = p.SavedUtc,
            ["pushedUtc"] = p.PushedUtc,
        };

        private JObject AddDevice(string host)
        {
            host = NormalizeHost(host);
            var info = WledConnection.GetInfoAsync(host).GetAwaiter().GetResult();
            var mac = ((string)info["mac"] ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(mac)) throw new InvalidOperationException("That address answered, but not like a WLED controller.");
            WledDeviceConfig dev;
            lock (_store.SyncRoot)
            {
                dev = _store.Data.Devices.FirstOrDefault(d => d.Key == mac);
                if (dev != null)
                {
                    dev.Host = host; // same controller, new address
                }
                else
                {
                    dev = new WledDeviceConfig { Key = mac, Host = host, Name = (string)info["name"] ?? ("WLED " + mac) };
                    _store.Data.Devices.Add(dev);
                }
                _store.Save();
            }
            StartConnection(dev);
            return new JObject { ["key"] = dev.Key, ["name"] = dev.Name };
        }

        private JObject UpdateDevice(string key, string host, string name, JToken defaultSlot)
        {
            WledDeviceConfig dev;
            lock (_store.SyncRoot)
            {
                dev = FindDevice(key);
                if (defaultSlot != null) dev.DefaultPresetSlot = ParseSlot(defaultSlot);
                if (!string.IsNullOrWhiteSpace(host)) dev.Host = NormalizeHost(host);
                if (!string.IsNullOrWhiteSpace(name)) dev.Name = name.Trim();
                _store.Save();
            }
            if (!string.IsNullOrWhiteSpace(name) && dev.DeviceRef != 0)
                HomeSeerSystem.UpdatePropertyByRef(dev.DeviceRef, HomeSeer.PluginSdk.Devices.EProperty.Name, dev.Name);
            StartConnection(dev);
            return new JObject();
        }

        private JObject RemoveDevice(string key)
        {
            WledDeviceConfig dev;
            lock (_store.SyncRoot)
            {
                dev = FindDevice(key);
                _store.Data.Devices.Remove(dev);
                _store.Data.Presets.RemoveAll(p => p.DeviceKey == key);
                _store.Save();
            }
            StopConnection(key);
            DeleteHsDevice(dev);
            return new JObject();
        }

        private JObject DeviceDetails(string key)
        {
            var conn = Conn(key);
            if (conn.State == null) conn.RefreshAsync().GetAwaiter().GetResult();
            var segs = new JArray();
            foreach (var s in (conn.State["seg"] as JArray ?? new JArray()).OfType<JObject>())
            {
                if (((int?)s["stop"] ?? 0) <= 0) continue;
                var o = new JObject();
                foreach (var k in WledCommands.EditableSegmentKeys.Concat(new[] { "id", "len" }))
                    if (s[k] != null) o[k] = s[k];
                segs.Add(o);
            }
            var wledPresets = new JObject();
            foreach (var kv in conn.WledPresets.OrderBy(k => k.Key)) wledPresets[kv.Key.ToString()] = kv.Value;
            JArray NameArray(System.Collections.Generic.Dictionary<int, string> d) =>
                new JArray(d.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase).Select(k => new JObject { ["id"] = k.Key, ["name"] = k.Value }));
            var sensors = new JArray(WledCommands.Sensors(conn.Info).Select(r => new JObject { ["name"] = r.Name, ["text"] = r.Text }));
            return new JObject
            {
                ["online"] = conn.Online,
                ["live"] = conn.WebSocketConnected,
                ["on"] = conn.State["on"],
                ["bri"] = conn.State["bri"],
                ["ps"] = conn.State["ps"],
                ["ledCount"] = conn.Info?["leds"]?["count"],
                ["maxSeg"] = conn.Info?["leds"]?["maxseg"] ?? conn.Info?["maxseg"],
                ["version"] = conn.Info?["ver"],
                ["segments"] = segs,
                ["wledPresets"] = wledPresets,
                ["effects"] = NameArray(conn.Effects),
                ["palettes"] = NameArray(conn.Palettes),
                ["timer"] = conn.State["nl"],
                ["sensors"] = sensors,
            };
        }

        // ---------------------------------------------------------------- segments

        private JObject SetSegment(string key, JObject seg)
        {
            var conn = Conn(key);
            conn.PostStateAsync(WledCommands.SegmentEdit(seg, conn.Info)).GetAwaiter().GetResult();
            return DeviceDetails(key);
        }

        private JObject SetTimer(JObject req)
        {
            var key = (string)req["key"];
            var conn = Conn(key);
            int? tbriPct = (int?)req["tbri"];
            var body = WledCommands.TimerBody(
                on: (bool?)req["on"],
                durationMinutes: (int?)req["dur"],
                mode: (int?)req["mode"],
                targetBri: tbriPct.HasValue ? WledCommands.PercentToBri(tbriPct.Value) : (int?)null);
            conn.PostStateAsync(body).GetAwaiter().GetResult();
            return DeviceDetails(key);
        }

        private JObject AddSegment(string key, JObject seg)
        {
            var conn = Conn(key);
            var maxSeg = (int?)(conn.Info?["leds"]?["maxseg"] ?? conn.Info?["maxseg"]) ?? 16;
            var id = WledCommands.NextFreeSegmentId(conn.CurrentSegmentIds(), maxSeg);
            if (id < 0) throw new InvalidOperationException($"This controller already has the maximum of {maxSeg} segments.");
            seg["id"] = id;
            if (seg["on"] == null) seg["on"] = true;
            conn.PostStateAsync(WledCommands.SegmentEdit(seg, conn.Info)).GetAwaiter().GetResult();
            return DeviceDetails(key);
        }

        private JObject DeleteSegment(string key, int id)
        {
            var conn = Conn(key);
            if (conn.CurrentSegmentIds().Count <= 1) throw new InvalidOperationException("WLED needs at least one segment.");
            conn.PostStateAsync(WledCommands.DeleteSegment(id)).GetAwaiter().GetResult();
            return DeviceDetails(key);
        }

        // ---------------------------------------------------------------- HomeSeer presets

        private JObject SavePreset(JObject req)
        {
            var key = (string)req["key"];
            var conn = Conn(key);
            conn.RefreshAsync().GetAwaiter().GetResult(); // capture exactly what is showing now
            var name = ((string)req["name"] ?? "").Trim();
            if (name.Length == 0) throw new ArgumentException("Give the preset a name.");
            var slot = ParseSlot(req["wledPresetId"]);

            HsPreset preset;
            lock (_store.SyncRoot)
            {
                var existingId = (int?)req["id"];
                preset = existingId.HasValue ? FindPreset(existingId.Value) : null;
                if (preset == null)
                {
                    preset = new HsPreset { Id = _store.Data.NextPresetId++, DeviceKey = key };
                    _store.Data.Presets.Add(preset);
                }
                preset.Name = name;
                preset.WledPresetId = slot;
                preset.IncludeBrightness = (bool?)req["includeBrightness"] ?? true;
                preset.IncludeOnOff = (bool?)req["includeOnOff"] ?? true;
                preset.AutoPush = (bool?)req["autoPush"] ?? false;
                if ((bool?)req["capture"] ?? !existingId.HasValue)
                {
                    preset.State = WledCommands.CaptureState(conn.State);
                    preset.SavedUtc = DateTime.UtcNow;
                }
                _store.Save();
            }
            RefreshHsPresetOptions(key);
            if ((preset.AutoPush && SlotFor(preset).HasValue) || ((bool?)req["pushNow"] ?? false)) PushHsPreset(preset.Id);
            return PresetJson(preset);
        }

        private JObject RecapturePreset(int id)
        {
            HsPreset preset;
            lock (_store.SyncRoot) preset = FindPreset(id);
            var conn = Conn(preset.DeviceKey);
            conn.RefreshAsync().GetAwaiter().GetResult();
            lock (_store.SyncRoot)
            {
                preset.State = WledCommands.CaptureState(conn.State);
                preset.SavedUtc = DateTime.UtcNow;
                _store.Save();
            }
            if (preset.AutoPush && SlotFor(preset).HasValue) PushHsPreset(id);
            return PresetJson(preset);
        }

        /// <summary>
        /// Sends the stored layout to the controller and saves it into the WLED preset ID set in
        /// HomeSeer (the preset's own ID, else the controller's default ID), replacing that slot.
        /// The controller then reports that preset ID as active. With no ID set anywhere, the
        /// layout is only sent and nothing is written to the controller's flash.
        /// </summary>
        private void ApplyHsPreset(int id)
        {
            HsPreset preset;
            lock (_store.SyncRoot) preset = FindPreset(id);
            var slot = SlotFor(preset);
            var conn = Conn(preset.DeviceKey);
            if (conn.State == null) conn.RefreshAsync().GetAwaiter().GetResult();
            if (slot.HasValue)
            {
                conn.PostStateAsync(WledCommands.PushBody(preset, slot.Value, conn.CurrentSegmentIds())).GetAwaiter().GetResult();
                lock (_store.SyncRoot)
                {
                    preset.PushedUtc = DateTime.UtcNow;
                    _store.Save();
                }
            }
            else
            {
                conn.PostStateAsync(WledCommands.ApplyBody(preset, conn.CurrentSegmentIds())).GetAwaiter().GetResult();
            }
            SetFeatureValue(preset.DeviceKey, Addr.HsPreset, preset.Id);
            Log(ELogType.Info, slot.HasValue
                ? $"Applied HomeSeer preset '{preset.Name}' to {conn.Host} as WLED preset {slot}"
                : $"Applied HomeSeer preset '{preset.Name}' to {conn.Host}");
        }

        /// <summary>
        /// Writes a HomeSeer preset into its WLED slot (psave), replacing whatever that slot held.
        /// WLED can only save what it is showing, so the layout is shown briefly and, if the setting
        /// is on, the previous state is put back afterwards.
        /// </summary>
        private JObject PushHsPreset(int id)
        {
            HsPreset preset;
            lock (_store.SyncRoot) preset = FindPreset(id);
            var slot = SlotFor(preset);
            if (!slot.HasValue) throw new InvalidOperationException("Set a WLED preset ID on this preset or a default ID on the controller first.");
            var conn = Conn(preset.DeviceKey);
            conn.RefreshAsync().GetAwaiter().GetResult();
            var before = (JObject)conn.State.DeepClone();

            conn.PostStateAsync(WledCommands.PushBody(preset, slot.Value, conn.CurrentSegmentIds())).GetAwaiter().GetResult();
            if (_restoreAfterPush)
            {
                Thread.Sleep(750); // let WLED finish writing presets.json before changing state again
                conn.PostStateAsync(WledCommands.RestoreBody(before, conn.CurrentSegmentIds())).GetAwaiter().GetResult();
            }
            lock (_store.SyncRoot)
            {
                preset.PushedUtc = DateTime.UtcNow;
                _store.Save();
            }
            Log(ELogType.Info, $"Saved HomeSeer preset '{preset.Name}' to WLED preset {slot} on {conn.Host}");
            return PresetJson(preset);
        }

        private JObject DeletePreset(int id, bool deleteFromWled)
        {
            HsPreset preset;
            lock (_store.SyncRoot)
            {
                preset = FindPreset(id);
                _store.Data.Presets.Remove(preset);
                _store.Save();
            }
            if (deleteFromWled && preset.WledPresetId.HasValue && _connections.TryGetValue(preset.DeviceKey, out var conn))
                conn.PostStateAsync(new JObject { ["pdel"] = preset.WledPresetId.Value }).GetAwaiter().GetResult();
            RefreshHsPresetOptions(preset.DeviceKey);
            return new JObject();
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>The preset's own WLED preset ID, else its controller's default ID.</summary>
        private int? SlotFor(HsPreset preset)
        {
            lock (_store.SyncRoot)
                return preset.WledPresetId ?? _store.Data.Devices.FirstOrDefault(d => d.Key == preset.DeviceKey)?.DefaultPresetSlot;
        }

        private static int? ParseSlot(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            var s = t.ToString().Trim();
            if (s.Length == 0) return null;
            if (!int.TryParse(s, out var slot)) throw new ArgumentException("WLED preset ID must be a number from 1 to 250.");
            WledCommands.ValidateSlot(slot);
            return slot;
        }

        private static string NormalizeHost(string host)
        {
            host = (host ?? "").Trim();
            if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(7);
            host = host.TrimEnd('/');
            if (host.Length == 0) throw new ArgumentException("Enter the controller's IP address or host name.");
            return host;
        }

        private WledDeviceConfig FindDevice(string key) =>
            _store.Data.Devices.FirstOrDefault(d => d.Key == key) ?? throw new ArgumentException("Unknown controller.");

        private HsPreset FindPreset(int id) =>
            _store.Data.Presets.FirstOrDefault(p => p.Id == id) ?? throw new ArgumentException("Unknown preset " + id);

        private WledConnection Conn(string key) =>
            _connections.TryGetValue(key ?? "", out var c) ? c : throw new InvalidOperationException("Controller is not connected.");
    }
}
