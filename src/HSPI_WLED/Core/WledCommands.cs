using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED.Core
{
    /// <summary>Builds WLED JSON API request bodies. Pure functions, no I/O.</summary>
    public static class WledCommands
    {
        /// <summary>Read-only or volatile segment keys that should not be stored in a preset.</summary>
        private static readonly HashSet<string> SegmentKeysToDrop = new HashSet<string> { "len", "lc", "frz" };

        /// <summary>Segment keys the plugin lets users edit from HomeSeer.</summary>
        public static readonly string[] EditableSegmentKeys = { "start", "stop", "n", "grp", "spc", "of", "on", "bri", "rev", "mi", "fx", "sx", "ix", "pal", "col" };

        // ------------------------------------------------------------- dimming

        /// <summary>WLED 0-255 brightness to a HomeSeer 1-100 percentage.</summary>
        public static int BriToPercent(int bri)
        {
            if (bri <= 0) return 0;
            return Math.Max(1, Math.Min(100, (int)Math.Round(bri * 100.0 / 255.0, MidpointRounding.AwayFromZero)));
        }

        public static int PercentToBri(double pct)
        {
            if (pct <= 0) return 0;
            return Math.Max(1, Math.Min(255, (int)Math.Round(pct * 255.0 / 100.0, MidpointRounding.AwayFromZero)));
        }

        /// <summary>HomeSeer value shown on the master feature: 0 when off, else brightness %.</summary>
        public static int MasterValue(JObject state)
        {
            if (state == null) return 0;
            var on = (bool?)state["on"] ?? false;
            return on ? Math.Max(1, BriToPercent((int?)state["bri"] ?? 0)) : 0;
        }

        public static int SegmentValue(JObject seg)
        {
            var on = (bool?)seg["on"] ?? true;
            return on ? Math.Max(1, BriToPercent((int?)seg["bri"] ?? 255)) : 0;
        }

        /// <summary>
        /// HomeSeer value convention for dimmable features: 0 = Off, 1-100 = brightness %, 255 = On (last level).
        /// </summary>
        public static JObject MasterControl(double value)
        {
            if (value <= 0) return new JObject { ["on"] = false };
            if (value >= 255) return new JObject { ["on"] = true };
            return new JObject { ["on"] = true, ["bri"] = PercentToBri(value) };
        }

        public static JObject SegmentControl(int segId, double value)
        {
            var seg = new JObject { ["id"] = segId };
            JObject body = new JObject();
            if (value <= 0) seg["on"] = false;
            else
            {
                seg["on"] = true;
                if (value < 255) seg["bri"] = PercentToBri(value);
                // Turning a segment on is pointless while the whole strip is off. GUESS: also switch the master on.
                body["on"] = true;
            }
            body["seg"] = new JArray(seg);
            return body;
        }

        // ------------------------------------------------------------- presets

        /// <summary>Captures the parts of a WLED state that make up a HomeSeer preset.</summary>
        public static JObject CaptureState(JObject state)
        {
            if (state == null) throw new InvalidOperationException("No state received from the controller yet.");
            var result = new JObject();
            foreach (var key in new[] { "on", "bri", "mainseg" })
                if (state[key] != null) result[key] = state[key].DeepClone();
            var segs = new JArray();
            foreach (var seg in (state["seg"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var stop = (int?)seg["stop"] ?? 0;
                if (stop <= 0) continue; // inactive slot
                var copy = new JObject();
                foreach (var p in seg.Properties())
                    if (!SegmentKeysToDrop.Contains(p.Name)) copy[p.Name] = p.Value.DeepClone();
                segs.Add(copy);
            }
            result["seg"] = segs;
            return result;
        }

        /// <summary>
        /// Body that makes the controller match a stored preset: the stored segments, plus
        /// a delete (stop:0) for each segment that exists now but isn't in the preset.
        /// Sent straight to /json/state, so nothing is written to the controller's flash.
        /// </summary>
        public static JObject ApplyBody(HsPreset preset, IEnumerable<int> currentSegmentIds)
        {
            var body = new JObject();
            var st = preset.State ?? new JObject();
            if (preset.IncludeOnOff && st["on"] != null) body["on"] = st["on"].DeepClone();
            if (preset.IncludeBrightness && st["bri"] != null) body["bri"] = st["bri"].DeepClone();
            if (st["mainseg"] != null) body["mainseg"] = st["mainseg"].DeepClone();

            var segs = new JArray();
            var keep = new HashSet<int>();
            foreach (var seg in (st["seg"] as JArray ?? new JArray()).OfType<JObject>())
            {
                keep.Add((int?)seg["id"] ?? -1);
                segs.Add(seg.DeepClone());
            }
            foreach (var id in currentSegmentIds.Where(i => !keep.Contains(i)).OrderBy(i => i))
                segs.Add(new JObject { ["id"] = id, ["stop"] = 0 });
            body["seg"] = segs;
            return body;
        }

        /// <summary>
        /// Apply body plus psave: WLED applies the layout then saves it into slot <paramref name="slot"/>,
        /// overwriting whatever was there, so flash use does not grow.
        /// </summary>
        public static JObject PushBody(HsPreset preset, int slot, IEnumerable<int> currentSegmentIds)
        {
            ValidateSlot(slot);
            var body = ApplyBody(preset, currentSegmentIds);
            body["psave"] = slot;
            body["n"] = preset.Name ?? ("HomeSeer " + slot);
            body["ib"] = preset.IncludeBrightness;
            body["sb"] = true; // include segment bounds, which is the whole point of these presets
            return body;
        }

        /// <summary>Body that puts back a state captured before a push.</summary>
        public static JObject RestoreBody(JObject previousState, IEnumerable<int> currentSegmentIds)
        {
            var tmp = new HsPreset { State = CaptureState(previousState), IncludeBrightness = true, IncludeOnOff = true };
            return ApplyBody(tmp, currentSegmentIds);
        }

        public static void ValidateSlot(int slot)
        {
            if (slot < 1 || slot > 250) throw new ArgumentOutOfRangeException(nameof(slot), "WLED preset ID must be 1-250.");
        }

        // ------------------------------------------------------------- segments

        /// <summary>Only passes through the editable keys, with basic range checks.</summary>
        public static JObject SegmentEdit(JObject input, JObject info)
        {
            var seg = new JObject();
            var id = (int?)input["id"] ?? throw new ArgumentException("Segment id is required.");
            seg["id"] = id;
            foreach (var key in EditableSegmentKeys)
                if (input[key] != null && input[key].Type != JTokenType.Null) seg[key] = input[key].DeepClone();

            var ledCount = (int?)info?["leds"]?["count"];
            if (seg["start"] != null && seg["stop"] != null)
            {
                var start = (int)seg["start"];
                var stop = (int)seg["stop"];
                if (start < 0 || stop <= start) throw new ArgumentException("Stop must be greater than start.");
                if (ledCount.HasValue && stop > ledCount.Value) throw new ArgumentException($"Stop can't be past the LED count ({ledCount}).");
            }
            foreach (var k in new[] { "bri", "sx", "ix", "pal" })
                if (seg[k] != null) seg[k] = Clamp255((int)seg[k]);
            if (seg["fx"] != null && (int)seg["fx"] < 0) throw new ArgumentException("Unknown effect.");
            if (seg["col"] != null) seg["col"] = NormalizeColors(seg["col"]);
            return new JObject { ["seg"] = new JArray(seg) };
        }

        /// <summary>First unused segment id, or -1 when the controller is full.</summary>
        public static int NextFreeSegmentId(IEnumerable<int> used, int maxSeg)
        {
            var set = new HashSet<int>(used);
            for (var i = 0; i < Math.Max(1, maxSeg); i++)
                if (!set.Contains(i)) return i;
            return -1;
        }

        private static int Clamp255(int v) => Math.Max(0, Math.Min(255, v));

        // ------------------------------------------------------------- colors

        /// <summary>Accepts up to 3 colors as "#rrggbb"/"rrggbb" strings or [r,g,b(,w)] arrays; returns WLED's array form.</summary>
        public static JArray NormalizeColors(JToken col)
        {
            var arr = col as JArray ?? new JArray(col);
            var result = new JArray();
            foreach (var c in arr.Take(3)) result.Add(ToRgbArray(c));
            return result;
        }

        public static JArray ToRgbArray(JToken c)
        {
            if (c is JArray a) return new JArray(a.Take(4).Select(v => (JToken)Clamp255((int)v)));
            var hex = ((string)c ?? "").Trim().TrimStart('#');
            if ((hex.Length != 6 && hex.Length != 8) || !hex.All(Uri.IsHexDigit)) throw new ArgumentException("Colors must be hex like #FF8800.");
            var parts = new JArray();
            for (var i = 0; i < hex.Length; i += 2) parts.Add(Convert.ToInt32(hex.Substring(i, 2), 16));
            return parts;
        }

        /// <summary>[r,g,b(,w)] or hex string to "rrggbb" (white channel dropped).</summary>
        public static string ToHex(JToken c)
        {
            if (c == null) return "000000";
            if (c.Type == JTokenType.String) { var h = ((string)c).TrimStart('#'); return (h.Length >= 6 ? h.Substring(0, 6) : h).ToLowerInvariant(); }
            if (!(c is JArray a)) return "000000";
            int Ch(int i) => a.Count > i ? Clamp255((int)a[i]) : 0;
            return $"{Ch(0):x2}{Ch(1):x2}{Ch(2):x2}";
        }

        /// <summary>Primary color of a segment as "rrggbb".</summary>
        public static string PrimaryHex(JObject seg) => ToHex((seg["col"] as JArray)?.FirstOrDefault());

        /// <summary>Sets only the primary color of one segment, keeping the other two.</summary>
        public static JObject SegmentColor(int segId, string hex)
        {
            var col = new JArray();
            col.Add(ToRgbArray(hex)); // Add, not the JArray(...) constructor, which would flatten the inner array
            return new JObject { ["seg"] = new JArray(new JObject { ["id"] = segId, ["col"] = col }) };
        }

        public static JObject SegmentValue(int segId, string key, int value) =>
            new JObject { ["seg"] = new JArray(new JObject { ["id"] = segId, [key] = Clamp255(value) }) };

        // ------------------------------------------------------------- timed light (WLED "nightlight")

        public static readonly string[] TimerModes = { "Instant", "Fade", "Color fade", "Sunrise" };

        /// <summary>Builds {"nl":{...}} with only the given fields. Starting the timer also turns the light on, as WLED's own button does.</summary>
        public static JObject TimerBody(bool? on = null, int? durationMinutes = null, int? mode = null, int? targetBri = null)
        {
            var nl = new JObject();
            if (durationMinutes.HasValue)
            {
                if (durationMinutes < 1 || durationMinutes > 255) throw new ArgumentException("Timer duration must be 1-255 minutes.");
                nl["dur"] = durationMinutes.Value;
            }
            if (mode.HasValue)
            {
                if (mode < 0 || mode > 3) throw new ArgumentException("Unknown timer mode.");
                nl["mode"] = mode.Value;
            }
            if (targetBri.HasValue) nl["tbri"] = Clamp255(targetBri.Value);
            if (on.HasValue) nl["on"] = on.Value;
            var body = new JObject { ["nl"] = nl };
            if (on == true) body["on"] = true;
            return body;
        }

        /// <summary>Status text for a running timer, e.g. "On, 12 min left".</summary>
        public static string TimerStatus(JObject nl)
        {
            if (nl == null || !((bool?)nl["on"] ?? false)) return "";
            var rem = (int?)nl["rem"] ?? -1;
            if (rem < 0) return "On";
            if (rem < 60) return $"On, {rem} s left";
            return $"On, {(rem + 59) / 60} min left";
        }

        // ------------------------------------------------------------- sensors

        public class SensorReading
        {
            public string Name;
            public double? Number;
            public string Text;
        }

        /// <summary>
        /// Usermod readings from info.u, e.g. "u":{"Temperature":[21.5,"°C"],"PIR":["motion"]}.
        /// Each entry becomes one reading; numbers keep their unit in Text.
        /// </summary>
        public static List<SensorReading> Sensors(JObject info)
        {
            var list = new List<SensorReading>();
            if (!(info?["u"] is JObject u)) return list;
            foreach (var p in u.Properties())
            {
                var r = new SensorReading { Name = p.Name.Trim() };
                if (r.Name.Length == 0) continue;
                var parts = p.Value is JArray a ? a.ToList() : new List<JToken> { p.Value };
                var texts = new List<string>();
                foreach (var part in parts)
                {
                    if ((part.Type == JTokenType.Float || part.Type == JTokenType.Integer) && !r.Number.HasValue)
                    {
                        r.Number = (double)part;
                        texts.Add(((double)part).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else if (part.Type == JTokenType.String || part.Type == JTokenType.Boolean)
                    {
                        // Usermods often put HTML into labels (buttons, spans); keep the text only.
                        var t = System.Text.RegularExpressions.Regex.Replace(part.ToString(), "<[^>]*>", "").Trim();
                        if (t.Length > 0) texts.Add(t);
                    }
                }
                r.Text = string.Join(" ", texts).Replace(" °", "°").Trim();
                list.Add(r);
            }
            return list;
        }

        /// <summary>Address-safe id for a sensor name.</summary>
        public static string Slug(string name)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var ch in name.ToLowerInvariant())
                sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            return sb.ToString().Trim('_');
        }

        public static JObject DeleteSegment(int id) => new JObject { ["seg"] = new JArray(new JObject { ["id"] = id, ["stop"] = 0 }) };
    }
}
