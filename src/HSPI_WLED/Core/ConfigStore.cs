using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace HSPI_WLED.Core
{
    /// <summary>Thread-safe JSON store for devices and HomeSeer-side presets.</summary>
    public class ConfigStore
    {
        private readonly string _path;
        private readonly object _lock = new object();
        public PluginData Data { get; private set; } = new PluginData();

        public ConfigStore(string path)
        {
            _path = path;
        }

        public object SyncRoot => _lock;

        public void Load()
        {
            lock (_lock)
            {
                if (!File.Exists(_path))
                {
                    Data = new PluginData();
                    return;
                }
                Data = JsonConvert.DeserializeObject<PluginData>(File.ReadAllText(_path)) ?? new PluginData();
                if (Data.Presets.Count > 0)
                    Data.NextPresetId = Math.Max(Data.NextPresetId, Data.Presets.Max(p => p.Id) + 1);
            }
        }

        public void Save()
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(Data, Formatting.Indented));
                if (File.Exists(_path)) File.Delete(_path);
                File.Move(tmp, _path);
            }
        }
    }
}
