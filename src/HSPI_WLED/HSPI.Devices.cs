using System;
using System.Collections.Generic;
using System.Linq;
using HomeSeer.PluginSdk.Devices;
using HomeSeer.PluginSdk.Devices.Controls;
using HomeSeer.PluginSdk.Devices.Identification;
using HomeSeer.PluginSdk.Logging;
using HSPI_WLED.Core;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED
{
    /// <summary>Feature addresses: "WLED:&lt;mac&gt;" for the device, "WLED:&lt;mac&gt;:&lt;kind&gt;[:&lt;seg&gt;]" for features.</summary>
    internal class Addr
    {
        public const string Master = "light";
        public const string Segment = "seg";
        public const string WledPreset = "wpreset";
        public const string HsPreset = "hspreset";
        public const string Online = "online";

        public string Key;
        public string Kind;
        public int SegmentId = -1;

        public static Addr Parse(string address)
        {
            if (string.IsNullOrEmpty(address) || !address.StartsWith("WLED:")) return null;
            var p = address.Split(':');
            if (p.Length < 2) return null;
            var a = new Addr { Key = p[1], Kind = p.Length > 2 ? p[2] : null };
            if (a.Kind == Segment && p.Length > 3 && int.TryParse(p[3], out var id)) a.SegmentId = id;
            return a;
        }
    }

    public partial class HSPI
    {
        private static string DeviceAddress(string key) => "WLED:" + key;
        private static string FeatureAddress(string key, string kind) => DeviceAddress(key) + ":" + kind;
        private static string SegmentAddress(string key, int id) => DeviceAddress(key) + ":" + Addr.Segment + ":" + id;

        private void RebuildRefCache()
        {
            var refs = HomeSeerSystem.GetRefsByInterface(Id, false) ?? new List<int>();
            _refByAddress.Clear();
            _addressByRef.Clear();
            foreach (var r in refs)
            {
                var address = HomeSeerSystem.GetPropertyByRef(r, EProperty.Address) as string;
                if (string.IsNullOrEmpty(address)) continue;
                _refByAddress[address] = r;
                _addressByRef[r] = address;
            }
        }

        private string KeyForRef(int devOrFeatRef)
        {
            return _addressByRef.TryGetValue(devOrFeatRef, out var a) ? Addr.Parse(a)?.Key : null;
        }

        private int RefFor(string address) => _refByAddress.TryGetValue(address, out var r) ? r : 0;

        // ---------------------------------------------------------------- creation

        private void EnsureDevice(WledDeviceConfig dev)
        {
            lock (_deviceLock)
            {
                var devAddr = DeviceAddress(dev.Key);
                var devRef = RefFor(devAddr);
                if (devRef == 0 || !HomeSeerSystem.DoesRefExist(devRef))
                {
                    var df = DeviceFactory.CreateDevice(Id)
                        .WithName(dev.Name)
                        .WithAddress(devAddr)
                        .WithLocation("WLED")
                        .WithLocation2(dev.Name)
                        .AsType(EDeviceType.Light, 0);
                    devRef = HomeSeerSystem.CreateDevice(df.PrepareForHs());
                    Remember(devAddr, devRef);
                    Log(ELogType.Info, $"Created HomeSeer device '{dev.Name}' (ref {devRef}) for {dev.Host}");
                }
                if (dev.DeviceRef != devRef)
                {
                    dev.DeviceRef = devRef;
                    _store.Save();
                }

                EnsureFeature(devRef, FeatureAddress(dev.Key, Addr.Master), () => DimmerFeature("Light", FeatureAddress(dev.Key, Addr.Master)));
                EnsureFeature(devRef, FeatureAddress(dev.Key, Addr.WledPreset), () => DropDownFeature("WLED Preset", FeatureAddress(dev.Key, Addr.WledPreset)));
                EnsureFeature(devRef, FeatureAddress(dev.Key, Addr.HsPreset), () => DropDownFeature("HomeSeer Preset", FeatureAddress(dev.Key, Addr.HsPreset)));
                EnsureFeature(devRef, FeatureAddress(dev.Key, Addr.Online), () => OnlineFeature(FeatureAddress(dev.Key, Addr.Online)));
            }
        }

        private int EnsureFeature(int devRef, string address, Func<FeatureFactory> build)
        {
            var r = RefFor(address);
            if (r != 0 && HomeSeerSystem.DoesRefExist(r)) return r;
            r = HomeSeerSystem.CreateFeatureForDevice(build().PrepareForHsDevice(devRef));
            Remember(address, r);
            return r;
        }

        private void Remember(string address, int r)
        {
            _refByAddress[address] = r;
            _addressByRef[r] = address;
        }

        private FeatureFactory DimmerFeature(string name, string address)
        {
            return FeatureFactory.CreateFeature(Id)
                .WithName(name)
                .WithAddress(address)
                .AsType(EFeatureType.Generic, 0)
                .WithMiscFlags(EMiscFlag.SetDoesNotChangeLastChange)
                .AddButton(0, "Off", new ControlLocation(1, 1, 1), EControlUse.Off)
                .AddButton(255, "On", new ControlLocation(1, 2, 1), EControlUse.On)
                .AddSlider(new ValueRange(1, 100) { Prefix = "Dim ", Suffix = "%" }, new ControlLocation(2, 1, 3), EControlUse.Dim);
        }

        private FeatureFactory DropDownFeature(string name, string address)
        {
            return FeatureFactory.CreateFeature(Id)
                .WithName(name)
                .WithAddress(address)
                .AsType(EFeatureType.Generic, 0)
                .AddTextDropDown(new SortedDictionary<string, double> { ["None"] = 0 }, new ControlLocation(1, 1, 2), EControlUse.NotSpecified);
        }

        private FeatureFactory OnlineFeature(string address)
        {
            return FeatureFactory.CreateFeature(Id)
                .WithName("Connection")
                .WithAddress(address)
                .AsType(EFeatureType.Generic, (int)EGenericFeatureSubType.BinarySensor)
                .AddGraphicForValue("/images/HomeSeer/status/off.gif", 0, "Offline")
                .AddGraphicForValue("/images/HomeSeer/status/on.gif", 1, "Online");
        }

        // ---------------------------------------------------------------- values

        private void SetFeatureValue(string key, string kind, double value)
        {
            var r = RefFor(FeatureAddress(key, kind));
            if (r != 0) SetValue(r, value);
        }

        private void SetValue(int featRef, double value, bool force = false)
        {
            if (!force && _lastValue.TryGetValue(featRef, out var last) && Math.Abs(last - value) < 0.001) return;
            _lastValue[featRef] = value;
            HomeSeerSystem.UpdateFeatureValueByRef(featRef, value);
        }

        /// <summary>Replaces the options of a drop-down feature, skipping the call when nothing changed.</summary>
        private void SetDropDownOptions(string address, SortedDictionary<double, string> options)
        {
            var r = RefFor(address);
            if (r == 0) return;
            var hash = string.Join("|", options.Select(o => o.Key + "=" + o.Value));
            if (_lastOptionsHash.TryGetValue(address, out var h) && h == hash) return;
            lock (_deviceLock)
            {
                HomeSeerSystem.ClearStatusControlsByRef(r);
                foreach (var o in options)
                {
                    HomeSeerSystem.AddStatusControlToFeature(r, new StatusControl(EControlType.TextSelectList)
                    {
                        TargetValue = o.Key,
                        Label = o.Value,
                        Location = new ControlLocation(1, 1, 2),
                    });
                }
                _lastOptionsHash[address] = hash;
            }
        }

        /// <summary>
        /// Creates a feature for each segment WLED reports, renames features when segment names
        /// change, and marks features of removed segments "Not present" (they are kept so events
        /// that use them don't break when a preset brings the segment back).
        /// </summary>
        private void SyncSegments(WledConnection conn)
        {
            WledDeviceConfig dev;
            lock (_store.SyncRoot) dev = _store.Data.Devices.FirstOrDefault(d => d.Key == conn.Key);
            if (dev == null || dev.DeviceRef == 0) return;

            var present = new HashSet<int>();
            foreach (var seg in (conn.State["seg"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var id = (int?)seg["id"] ?? -1;
                if (id < 0 || ((int?)seg["stop"] ?? 0) <= 0) continue;
                present.Add(id);
                var address = SegmentAddress(conn.Key, id);
                var name = SegmentFeatureName(id, (string)seg["n"]);
                var existed = RefFor(address) != 0;
                var r = EnsureFeature(dev.DeviceRef, address, () => DimmerFeature(name, address));
                if (existed && _lastOptionsHash.TryGetValue(address + "#name", out var oldName) && oldName != name)
                    HomeSeerSystem.UpdatePropertyByRef(r, EProperty.Name, name);
                _lastOptionsHash[address + "#name"] = name;
                if (_lastOptionsHash.TryRemove(address + "#gone", out _))
                {
                    // Segment is back: clear the "Not present" text and force a fresh value.
                    HomeSeerSystem.UpdateFeatureValueStringByRef(r, "");
                    _lastValue.TryRemove(r, out _);
                }
                SetValue(r, WledCommands.SegmentValue(seg));
            }

            var prefix = DeviceAddress(conn.Key) + ":" + Addr.Segment + ":";
            foreach (var kv in _refByAddress.Where(k => k.Key.StartsWith(prefix)).ToList())
            {
                var a = Addr.Parse(kv.Key);
                if (a == null || present.Contains(a.SegmentId)) continue;
                if (_lastOptionsHash.TryAdd(kv.Key + "#gone", "1"))
                {
                    _lastValue[kv.Value] = -1;
                    HomeSeerSystem.UpdateFeatureValueByRef(kv.Value, 0);
                    HomeSeerSystem.UpdateFeatureValueStringByRef(kv.Value, "Not present");
                }
            }
        }

        private static string SegmentFeatureName(int id, string wledName)
        {
            return string.IsNullOrWhiteSpace(wledName) ? $"Segment {id}" : $"Segment {id} - {wledName}";
        }

        private void DeleteHsDevice(WledDeviceConfig dev)
        {
            if (dev.DeviceRef != 0 && HomeSeerSystem.DoesRefExist(dev.DeviceRef))
                HomeSeerSystem.DeleteDevice(dev.DeviceRef);
            var prefix = DeviceAddress(dev.Key);
            foreach (var kv in _refByAddress.Where(k => k.Key == prefix || k.Key.StartsWith(prefix + ":")).ToList())
            {
                _refByAddress.TryRemove(kv.Key, out _);
                _addressByRef.TryRemove(kv.Value, out _);
                _lastValue.TryRemove(kv.Value, out _);
            }
            foreach (var k in _lastOptionsHash.Keys.Where(k => k.StartsWith(prefix)).ToList())
                _lastOptionsHash.TryRemove(k, out _);
        }
    }
}
