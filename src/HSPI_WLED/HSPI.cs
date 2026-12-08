using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HomeSeer.Jui.Types;
using HomeSeer.Jui.Views;
using HomeSeer.PluginSdk;
using HomeSeer.PluginSdk.Devices;
using HomeSeer.PluginSdk.Devices.Controls;
using HomeSeer.PluginSdk.Devices.Identification;
using HomeSeer.PluginSdk.Logging;
using HSPI_WLED.Core;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED
{
    /// <summary>
    /// HomeSeer 4 plugin for WLED controllers.
    ///
    /// Per controller it creates one HomeSeer device with these features:
    ///   Light          0 = off, 1-100 = brightness %, 255 = on at last level
    ///   Segment N      same scheme, one per WLED segment
    ///   WLED Preset    the controller's own presets (shows the active one, select to load)
    ///   HS Preset      segment layouts stored in HomeSeer (select to apply)
    ///   Connection     Online / Offline
    /// </summary>
    public partial class HSPI : AbstractPlugin
    {
        public const string PluginId = "WLED";
        private const string SettingsPageId = "wled-settings";
        private const string PollSettingId = "wled-poll-seconds";
        private const string DebugSettingId = "wled-debug";
        private const string RestoreSettingId = "wled-restore-after-push";

        public override string Id => PluginId;
        public override string Name => "WLED";
        protected override string SettingsFileName => "WLED.ini";
        public override bool HasSettings => true;

        private ConfigStore _store;
        private readonly ConcurrentDictionary<string, WledConnection> _connections = new ConcurrentDictionary<string, WledConnection>();
        private readonly ConcurrentDictionary<string, int> _refByAddress = new ConcurrentDictionary<string, int>();
        private readonly ConcurrentDictionary<int, string> _addressByRef = new ConcurrentDictionary<int, string>();
        private readonly ConcurrentDictionary<int, double> _lastValue = new ConcurrentDictionary<int, double>();
        private readonly ConcurrentDictionary<string, string> _lastOptionsHash = new ConcurrentDictionary<string, string>();
        private readonly object _deviceLock = new object();

        private int _pollSeconds = 10;
        private bool _restoreAfterPush = true;

        // ================================================================ lifecycle

        protected override void Initialize()
        {
            var settings = PageFactory.CreateSettingsPage(SettingsPageId, "WLED")
                .WithInput(PollSettingId, "Polling interval in seconds (used only when the WebSocket is unavailable)", "10", EInputType.Number)
                .WithToggle(RestoreSettingId, "After pushing a HomeSeer preset to a WLED slot, restore what the lights showed before", true)
                .WithToggle(DebugSettingId, "Debug logging", false);
            Settings.Add(settings.Page);

            var dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "WLED");
            _store = new ConfigStore(Path.Combine(dataDir, "wled.json"));
            _store.Load();

            HomeSeerSystem.RegisterFeaturePage(Id, "wled.html", "WLED Manager");

            RebuildRefCache();
            foreach (var dev in _store.Data.Devices.Where(d => d.Enabled))
                StartConnection(dev);

            Status = PluginStatus.Ok();
            Log(ELogType.Info, $"Started with {_store.Data.Devices.Count} controller(s) and {_store.Data.Presets.Count} HomeSeer preset(s).");
        }

        protected override void OnSettingsLoad()
        {
            ReadSettings();
        }

        protected override bool OnSettingChange(string pageId, AbstractView currentView, AbstractView changedView)
        {
            switch (changedView.Id)
            {
                case PollSettingId:
                    if (!int.TryParse(changedView.GetStringValue(), out var secs) || secs < 2 || secs > 3600)
                        throw new ArgumentException("Polling interval must be 2-3600 seconds.");
                    _pollSeconds = secs;
                    foreach (var c in _connections.Values) c.PollSeconds = secs;
                    return true;
                case DebugSettingId:
                    LogDebug = changedView.GetStringValue() == "True" || changedView.GetStringValue() == "1";
                    return true;
                case RestoreSettingId:
                    _restoreAfterPush = changedView.GetStringValue() == "True" || changedView.GetStringValue() == "1";
                    return true;
            }
            return true;
        }

        private void ReadSettings()
        {
            try
            {
                var page = Settings.Pages.FirstOrDefault(p => p.Id == SettingsPageId);
                if (page == null) return;
                if (int.TryParse(page.GetViewById(PollSettingId).GetStringValue(), out var secs) && secs >= 2) _pollSeconds = secs;
                LogDebug = page.GetViewById<ToggleView>(DebugSettingId).IsEnabled;
                _restoreAfterPush = page.GetViewById<ToggleView>(RestoreSettingId).IsEnabled;
                foreach (var c in _connections.Values) c.PollSeconds = _pollSeconds;
            }
            catch (Exception ex)
            {
                Log(ELogType.Warning, "Could not read settings: " + ex.Message);
            }
        }

        protected override void BeforeReturnStatus()
        {
            var total = _connections.Count;
            var offline = _connections.Values.Count(c => !c.Online);
            if (total == 0) Status = PluginStatus.Info("No WLED controllers added yet. Open Plugins > WLED > WLED Manager.");
            else if (offline == 0) Status = PluginStatus.Ok();
            else Status = PluginStatus.Warning($"{offline} of {total} WLED controller(s) offline");
        }

        protected override void OnShutdown()
        {
            foreach (var c in _connections.Values) c.Dispose();
            _connections.Clear();
        }

        public override EPollResponse UpdateStatusNow(int devOrFeatRef)
        {
            var key = KeyForRef(devOrFeatRef);
            if (key == null || !_connections.TryGetValue(key, out var conn)) return EPollResponse.NotFound;
            try
            {
                conn.RefreshAsync().GetAwaiter().GetResult();
                return EPollResponse.Ok;
            }
            catch
            {
                return EPollResponse.ErrorGettingStatus;
            }
        }

        // ================================================================ control from HomeSeer

        public override void SetIOMulti(List<ControlEvent> colSend)
        {
            foreach (var ce in colSend)
            {
                try
                {
                    HandleControl(ce);
                }
                catch (Exception ex)
                {
                    Log(ELogType.Error, $"Control of {ce.TargetRef} failed: {ex.GetBaseException().Message}");
                }
            }
        }

        private void HandleControl(ControlEvent ce)
        {
            if (!_addressByRef.TryGetValue(ce.TargetRef, out var address))
            {
                RebuildRefCache();
                if (!_addressByRef.TryGetValue(ce.TargetRef, out address)) throw new InvalidOperationException("Unknown feature");
            }
            var parts = Addr.Parse(address);
            if (parts == null || !_connections.TryGetValue(parts.Key, out var conn))
                throw new InvalidOperationException("Controller is not connected: " + address);

            LogDbg($"Control {address} = {ce.ControlValue}");
            switch (parts.Kind)
            {
                case Addr.Master:
                    conn.PostStateAsync(WledCommands.MasterControl(ce.ControlValue)).GetAwaiter().GetResult();
                    break;
                case Addr.Segment:
                    JObject body;
                    switch (parts.Sub)
                    {
                        case null: body = WledCommands.SegmentControl(parts.SegmentId, ce.ControlValue); break;
                        case Addr.SegEffect: body = WledCommands.SegmentValue(parts.SegmentId, "fx", (int)ce.ControlValue); break;
                        case Addr.SegSpeed: body = WledCommands.SegmentValue(parts.SegmentId, "sx", (int)ce.ControlValue); break;
                        case Addr.SegIntensity: body = WledCommands.SegmentValue(parts.SegmentId, "ix", (int)ce.ControlValue); break;
                        case Addr.SegColor:
                            // The color picker sends its color in ControlString (hex); the value is not used.
                            var hex = string.IsNullOrWhiteSpace(ce.ControlString)
                                ? ((int)ce.ControlValue & 0xFFFFFF).ToString("x6") // fallback: value as 0xRRGGBB
                                : ce.ControlString;
                            body = WledCommands.SegmentColor(parts.SegmentId, hex);
                            break;
                        default: throw new InvalidOperationException("Unknown segment feature " + address);
                    }
                    conn.PostStateAsync(body).GetAwaiter().GetResult();
                    break;
                case Addr.Timer:
                    conn.PostStateAsync(WledCommands.TimerBody(on: ce.ControlValue >= 1)).GetAwaiter().GetResult();
                    break;
                case Addr.TimerDuration:
                    conn.PostStateAsync(WledCommands.TimerBody(durationMinutes: (int)ce.ControlValue)).GetAwaiter().GetResult();
                    break;
                case Addr.TimerMode:
                    conn.PostStateAsync(WledCommands.TimerBody(mode: (int)ce.ControlValue)).GetAwaiter().GetResult();
                    break;
                case Addr.TimerBrightness:
                    conn.PostStateAsync(WledCommands.TimerBody(targetBri: WledCommands.PercentToBri(ce.ControlValue))).GetAwaiter().GetResult();
                    break;
                case Addr.WledPreset:
                    if (ce.ControlValue >= 1)
                        conn.PostStateAsync(new JObject { ["ps"] = (int)ce.ControlValue }).GetAwaiter().GetResult();
                    break;
                case Addr.HsPreset:
                    if (ce.ControlValue >= 1)
                    {
                        ApplyHsPreset((int)ce.ControlValue);
                        SetValue(ce.TargetRef, ce.ControlValue, force: true);
                    }
                    break;
            }
        }

        // ================================================================ connections

        private void StartConnection(WledDeviceConfig dev)
        {
            var conn = new WledConnection(dev.Key, dev.Host) { PollSeconds = _pollSeconds };
            conn.Log += msg => Log(ELogType.Info, msg);
            conn.StateChanged += OnStateChanged;
            conn.PresetsChanged += OnWledPresetsChanged;
            conn.MetaChanged += OnMetaChanged;
            conn.OnlineChanged += (c, online) => SetFeatureValue(c.Key, Addr.Online, online ? 1 : 0);
            if (_connections.TryRemove(dev.Key, out var old)) old.Dispose();
            _connections[dev.Key] = conn;
            EnsureDevice(dev);
            RefreshHsPresetOptions(dev.Key);
            conn.Start();
        }

        private void StopConnection(string key)
        {
            if (_connections.TryRemove(key, out var c)) c.Dispose();
        }

        private void OnStateChanged(WledConnection conn)
        {
            try
            {
                var state = conn.State;
                SetFeatureValue(conn.Key, Addr.Master, WledCommands.MasterValue(state));
                var ps = (int?)state["ps"] ?? -1;
                SetFeatureValue(conn.Key, Addr.WledPreset, ps > 0 ? ps : 0);
                SyncSegments(conn);
                SyncTimer(conn);
                SyncSensors(conn);
            }
            catch (Exception ex)
            {
                Log(ELogType.Warning, $"Updating HomeSeer from {conn.Host} failed: {ex.Message}");
            }
        }

        private void OnWledPresetsChanged(WledConnection conn)
        {
            var options = new SortedDictionary<double, string> { [0] = "None" };
            foreach (var kv in conn.WledPresets) options[kv.Key] = $"{kv.Key}: {kv.Value}";
            SetDropDownOptions(FeatureAddress(conn.Key, Addr.WledPreset), options);
        }

        private void RefreshHsPresetOptions(string deviceKey)
        {
            var options = new SortedDictionary<double, string> { [0] = "None" };
            lock (_store.SyncRoot)
                foreach (var p in _store.Data.Presets.Where(p => p.DeviceKey == deviceKey))
                    options[p.Id] = p.Name;
            SetDropDownOptions(FeatureAddress(deviceKey, Addr.HsPreset), options);
        }

        // ================================================================ logging

        private void Log(ELogType type, string msg)
        {
            try { HomeSeerSystem?.WriteLog(type, msg, Name, null); }
            catch { Console.WriteLine(msg); }
        }

        private void LogDbg(string msg)
        {
            if (LogDebug) Log(ELogType.Debug, msg);
        }
    }
}
