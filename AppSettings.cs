using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace TouShangLaiAirPlay
{
    /// <summary>Persisted user preferences (per-device rotation, stretch mode).</summary>
    public sealed class AppSettings
    {
        public Dictionary<string, int> DeviceRotations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool StretchFill { get; set; }

        private static readonly object Lock = new();
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TouShangLaiAirPlay", "settings.json");

        public static AppSettings Current { get; } = Load();

        private static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                    if (s != null)
                    {
                        s.DeviceRotations = new Dictionary<string, int>(s.DeviceRotations ?? new(), StringComparer.OrdinalIgnoreCase);
                        return s;
                    }
                }
            }
            catch { }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                lock (Lock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch { }
        }

        public int GetRotation(string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName)) return 0;
            return DeviceRotations.TryGetValue(deviceName, out var r) ? r : 0;
        }

        public void SetRotation(string deviceName, int degrees)
        {
            if (string.IsNullOrWhiteSpace(deviceName)) return;
            if (degrees == 0) DeviceRotations.Remove(deviceName);
            else DeviceRotations[deviceName] = degrees;
            Save();
        }
    }
}
