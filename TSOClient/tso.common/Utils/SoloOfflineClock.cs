using Newtonsoft.Json;
using System;
using System.IO;

namespace FSO.Common.Utils
{
    /// <summary>
    /// Thread-safe, per-archive persistent clock for Solo Offline mode.
    /// Advances strictly while a single human player is inside a lot and the simulation
    /// is not paused (SpeedMultiplier > 0). Remains frozen on the City Map, during the
    /// 20-second residual lot shutdown window, and while the application is closed.
    /// </summary>
    public static class SoloOfflineClock
    {
        public const string CLOCK_FILENAME = "solo_clock.json";

        private sealed class SoloClockSaveData
        {
            [JsonProperty("hours")]
            public int Hours { get; set; }

            [JsonProperty("minutes")]
            public int Minutes { get; set; }

            [JsonProperty("seconds")]
            public int Seconds { get; set; }

            [JsonProperty("dayOfMonth")]
            public int DayOfMonth { get; set; } = 1;

            [JsonProperty("month")]
            public int Month { get; set; } = 6;

            [JsonProperty("year")]
            public int Year { get; set; } = 1997;

            [JsonProperty("lastSavedUtcTicks")]
            public long LastSavedUtcTicks { get; set; }
        }

        private static readonly object _lock = new();
        private static readonly object _fileLock = new();

        private static bool _initialized;
        private static bool _dirty;
        private static string _filePath;
        private static int _hours;
        private static int _minutes;
        private static int _seconds;
        private static int _dayOfMonth = 1;
        private static int _month = 6;
        private static int _year = 1997;

        public static bool IsInitialized
        {
            get
            {
                lock (_lock) return _initialized;
            }
        }

        public static void Initialize(string archiveDataDirectory)
        {
            if (string.IsNullOrWhiteSpace(archiveDataDirectory))
                return;

            string filePath = Path.Combine(archiveDataDirectory, CLOCK_FILENAME);
            bool needInitialSave = false;
            SoloClockSaveData loaded = null;

            if (File.Exists(filePath))
            {
                try
                {
                    string json = File.ReadAllText(filePath);
                    var parsed = JsonConvert.DeserializeObject<SoloClockSaveData>(json);
                    if (parsed != null)
                        loaded = parsed;
                }
                catch
                {
                    loaded = null;
                }
            }

            if (loaded != null)
            {
                lock (_lock)
                {
                    _filePath = filePath;
                    _hours = Math.Clamp(loaded.Hours, 0, 23);
                    _minutes = Math.Clamp(loaded.Minutes, 0, 59);
                    _seconds = Math.Clamp(loaded.Seconds, 0, 59);
                    _dayOfMonth = Math.Clamp(loaded.DayOfMonth, 1, 30);
                    _month = Math.Clamp(loaded.Month, 1, 12);
                    _year = loaded.Year >= 1997 ? loaded.Year : 1997;
                    _dirty = false;
                    _initialized = true;
                }
            }
            else
            {
                var tsoTime = TSOTime.FromUTC(DateTime.UtcNow);
                lock (_lock)
                {
                    _filePath = filePath;
                    _hours = Math.Clamp(tsoTime.Item1, 0, 23);
                    _minutes = Math.Clamp(tsoTime.Item2, 0, 59);
                    _seconds = Math.Clamp(tsoTime.Item3, 0, 59);
                    _dayOfMonth = 1;
                    _month = 6;
                    _year = 1997;
                    _dirty = true;
                    _initialized = true;
                }
                needInitialSave = true;
            }

            if (needInitialSave)
            {
                Save(force: true);
            }
        }

        public static Tuple<int, int, int> GetTsoTime()
        {
            lock (_lock)
            {
                if (!_initialized)
                    return TSOTime.FromUTC(DateTime.UtcNow);
                return new Tuple<int, int, int>(_hours, _minutes, _seconds);
            }
        }

        /// <summary>
        /// Computes a UTC timestamp whose TSOTime.FromUTC(...) matches the given TSO clock
        /// (hours, minutes, seconds), keeping VMClock.UTCNow and VMVariableScope.TSOStandardTime
        /// synchronized with SoloOfflineClock across Pause / 1x / 2x / 3x speeds.
        /// </summary>
        public static long ComputeAlignedUtcStartTicks(int hours, int minutes, int seconds, DateTime? referenceUtcDate = null)
        {
            int cHours = Math.Clamp(hours, 0, 23);
            int cMinutes = Math.Clamp(minutes, 0, 59);
            int cSeconds = Math.Clamp(seconds, 0, 59);

            int cycleSeconds = (cHours * 300) + (cMinutes * 5) + (cSeconds / 12);
            int remainderMs = ((cSeconds % 12) * 1000) / 12;

            DateTime baseUtcMidnight = DateTime.SpecifyKind((referenceUtcDate ?? DateTime.UtcNow).Date, DateTimeKind.Utc);
            return baseUtcMidnight.AddSeconds(cycleSeconds).AddMilliseconds(remainderMs).Ticks;
        }

        public static (int Hours, int Minutes, int Seconds, int DayOfMonth, int Month, int Year) GetFullState()
        {
            lock (_lock)
            {
                if (!_initialized)
                {
                    var now = TSOTime.FromUTC(DateTime.UtcNow);
                    return (now.Item1, now.Item2, now.Item3, 1, 6, 1997);
                }
                return (_hours, _minutes, _seconds, _dayOfMonth, _month, _year);
            }
        }

        public static void UpdateFromLot(int hours, int minutes, int seconds, int dayOfMonth, int month, int year)
        {
            int cHours = Math.Clamp(hours, 0, 23);
            int cMinutes = Math.Clamp(minutes, 0, 59);
            int cSeconds = Math.Clamp(seconds, 0, 59);
            int cDay = Math.Clamp(dayOfMonth, 1, 30);
            int cMonth = Math.Clamp(month, 1, 12);
            int cYear = year >= 1997 ? year : 1997;

            lock (_lock)
            {
                if (!_initialized)
                    return;

                if (_hours != cHours
                    || _minutes != cMinutes
                    || _seconds != cSeconds
                    || _dayOfMonth != cDay
                    || _month != cMonth
                    || _year != cYear)
                {
                    _hours = cHours;
                    _minutes = cMinutes;
                    _seconds = cSeconds;
                    _dayOfMonth = cDay;
                    _month = cMonth;
                    _year = cYear;
                    _dirty = true;
                }
            }
        }

        public static void Save(bool force = false)
        {
            string filePath;
            SoloClockSaveData snapshot;

            lock (_lock)
            {
                if (!_initialized || string.IsNullOrWhiteSpace(_filePath))
                    return;
                if (!force && !_dirty)
                    return;

                filePath = _filePath;
                snapshot = new SoloClockSaveData
                {
                    Hours = _hours,
                    Minutes = _minutes,
                    Seconds = _seconds,
                    DayOfMonth = _dayOfMonth,
                    Month = _month,
                    Year = _year,
                    LastSavedUtcTicks = DateTime.UtcNow.Ticks
                };
                _dirty = false;
            }

            lock (_fileLock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    string json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
                    string tmpPath = filePath + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, filePath, overwrite: true);
                }
                catch
                {
                    lock (_lock)
                    {
                        if (_initialized && string.Equals(_filePath, filePath, StringComparison.Ordinal))
                            _dirty = true;
                    }
                }
            }
        }

        public static void SaveAndReset()
        {
            Save(force: true);
            lock (_lock)
            {
                _initialized = false;
                _dirty = false;
                _filePath = null;
            }
        }
    }
}
