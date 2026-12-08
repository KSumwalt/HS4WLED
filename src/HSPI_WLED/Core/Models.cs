using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED.Core
{
    /// <summary>One WLED controller known to the plugin.</summary>
    public class WledDeviceConfig
    {
        /// <summary>Stable key, the controller's MAC address (survives IP changes).</summary>
        public string Key { get; set; }
        /// <summary>IP address or host name, optionally with :port.</summary>
        public string Host { get; set; }
        public string Name { get; set; }
        /// <summary>HomeSeer device ref, 0 until the device is created.</summary>
        public int DeviceRef { get; set; }
        public bool Enabled { get; set; } = true;
        /// <summary>
        /// WLED preset ID that applied HomeSeer presets are saved into when the preset has no ID of
        /// its own. E.g. 1 means every HomeSeer preset loaded on this controller ends up in WLED preset 1.
        /// </summary>
        public int? DefaultPresetSlot { get; set; }
    }

    /// <summary>
    /// A segment layout captured from a WLED unit and stored in HomeSeer.
    /// It can be applied directly (no flash write on the controller) or pushed
    /// into a fixed WLED preset slot so repeated pushes overwrite the same slot.
    /// </summary>
    public class HsPreset
    {
        /// <summary>Plugin-assigned id; also the value used by the "HomeSeer Preset" feature.</summary>
        public int Id { get; set; }
        public string Name { get; set; }
        public string DeviceKey { get; set; }
        /// <summary>WLED preset ID (1-250) this preset is saved into when applied. Null = use the controller's default ID; if that is also empty, the layout is sent without saving.</summary>
        public int? WledPresetId { get; set; }
        public bool IncludeBrightness { get; set; } = true;
        public bool IncludeOnOff { get; set; } = true;
        /// <summary>Write to the WLED slot automatically whenever the preset is saved or re-captured.</summary>
        public bool AutoPush { get; set; }
        /// <summary>WLED state captured at save time: on, bri, mainseg and the seg array.</summary>
        public JObject State { get; set; }
        public DateTime SavedUtc { get; set; }
        public DateTime? PushedUtc { get; set; }
    }

    public class PluginData
    {
        public List<WledDeviceConfig> Devices { get; set; } = new List<WledDeviceConfig>();
        public List<HsPreset> Presets { get; set; } = new List<HsPreset>();
        public int NextPresetId { get; set; } = 1;
    }
}
