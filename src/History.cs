using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace BatteryInfo
{
    /// <summary>Що відомо про пристрій від останньої зарядки.</summary>
    public class ChargeState
    {
        public DateTime? LastCharge;    // UTC; null = зарядки ще не бачили
        public bool Approx;             // визначено за стрибком відсотка, а не за ознакою зарядки
        public int StartPercent;        // відсоток на кінець зарядки
        public int Percent = -1;        // останнє значення
        public int Low;                 // мінімум від останньої зарядки — від нього міряємо стрибок
        public bool Rising;             // стрибок уже зафіксовано, відсоток ще може рости
        public bool Charging;
        public double ActiveSec;        // скільки пристрій був на зв'язку після зарядки

        public string Serialize()
        {
            return string.Join("|", new[]
            {
                "1", LastCharge == null ? "" : LastCharge.Value.Ticks.ToString(CultureInfo.InvariantCulture),
                Approx ? "1" : "0", StartPercent.ToString(), Percent.ToString(), Low.ToString(),
                Rising ? "1" : "0", Charging ? "1" : "0", ((long)ActiveSec).ToString()
            });
        }

        public static ChargeState Parse(string v)
        {
            try
            {
                string[] p = v.Split('|');
                if (p.Length != 9 || p[0] != "1") return null;
                var s = new ChargeState();
                if (p[1].Length > 0) s.LastCharge = new DateTime(long.Parse(p[1]), DateTimeKind.Utc);
                s.Approx = p[2] == "1";
                s.StartPercent = int.Parse(p[3]);
                s.Percent = int.Parse(p[4]);
                s.Low = int.Parse(p[5]);
                s.Rising = p[6] == "1";
                s.Charging = p[7] == "1";
                s.ActiveSec = long.Parse(p[8]);
                return s;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Рахує час від останньої зарядки і пише історію змін у CSV.
    /// Поточний стан лежить у реєстрі, тому CSV можна відкривати, чистити чи видаляти без наслідків для лічильника.
    /// Усі методи викликаються з UI-потоку.
    /// </summary>
    public class BatteryHistory
    {
        const int JumpPercent = 5;
        const int CoarseJumpPercent = 20;
        // довша пауза між опитуваннями означає, що комп'ютер спав: цей час не рахуємо
        const double MaxGapSec = 300;
        const int MaxPending = 10000;
        const string Header = "time,device,id,event,percent,charging,active_min_since_charge";

        readonly string csvPath, regKey;
        readonly Dictionary<string, ChargeState> states = new Dictionary<string, ChargeState>();
        readonly Dictionary<string, DeviceBattery> present = new Dictionary<string, DeviceBattery>();
        readonly Dictionary<string, DateTime> lastFresh = new Dictionary<string, DateTime>();
        readonly List<string> pending = new List<string>();
        bool closed;

        public BatteryHistory(string csvPath, string regKey)
        {
            this.csvPath = csvPath;
            this.regKey = regKey;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(regKey))
                    if (k != null)
                        foreach (string name in k.GetValueNames())
                        {
                            ChargeState s = ChargeState.Parse(k.GetValue(name) as string ?? "");
                            if (s != null) states[name] = s;
                        }
            }
            catch { }
        }

        public ChargeState Get(string key)
        {
            ChargeState s;
            return states.TryGetValue(key, out s) ? s : null;
        }

        /// <summary>Врахувати результат чергового опитування.</summary>
        public void Observe(List<DeviceBattery> devices, DateTime utcNow)
        {
            if (closed) return;
            var alive = new HashSet<string>();
            foreach (DeviceBattery d in devices)
            {
                alive.Add(d.Key);
                if (d.Stale) { lastFresh.Remove(d.Key); continue; } // спить: пам'ятаємо, але час не рахуємо
                if (d.Percent < 0 || d.Percent > 100) continue;
                ObserveOne(d, utcNow);
            }

            foreach (string key in new List<string>(present.Keys))
                if (!alive.Contains(key))
                {
                    AddRow(present[key], "disconnected", utcNow);
                    present.Remove(key);
                    lastFresh.Remove(key);
                }
            Flush();
        }

        void ObserveOne(DeviceBattery d, DateTime now)
        {
            ChargeState s = Get(d.Key);
            if (s == null)
            {
                s = new ChargeState { StartPercent = d.Percent, Low = d.Percent };
                states[d.Key] = s;
            }

            DateTime prev;
            if (lastFresh.TryGetValue(d.Key, out prev))
            {
                double gap = (now - prev).TotalSeconds;
                if (gap > 0 && gap <= MaxGapSec) s.ActiveSec += gap;
            }
            lastFresh[d.Key] = now;

            bool isNew = !present.ContainsKey(d.Key);
            if (isNew) AddRow(d, "connected", now);

            string ev = null;
            if (d.Charging)
            {
                if (!s.Charging)
                {
                    ev = "charging_start";
                    AddRow(d, ev, now); // до обнулення: рядок підсумовує цикл, що закінчився
                }
                MarkCharged(s, d.Percent, now, false);
                s.Rising = false;
            }
            else if (s.Charging)
            {
                ev = "charging_end";
                // якщо відсоток не виріс більше, ніж бачили, кінець зарядки — останній момент, коли вона йшла
                if (d.Percent > s.Percent) MarkCharged(s, d.Percent, now, false);
                AddRow(d, ev, now);
            }
            else if (s.Rising && d.Percent > s.Percent)
            {
                MarkCharged(s, d.Percent, now, true); // Bluetooth: зарядка ще триває
            }
            else if (IsJump(s.Low, d.Percent))
            {
                ev = "charge_detected";
                AddRow(d, ev, now);
                MarkCharged(s, d.Percent, now, true);
                s.Rising = true;
            }
            else
            {
                if (d.Percent < s.Percent) s.Rising = false;
                if (d.Percent < s.Low) s.Low = d.Percent;
            }

            if (!isNew && ev == null && d.Percent != s.Percent) AddRow(d, "level", now);

            s.Charging = d.Charging;
            s.Percent = d.Percent;
            present[d.Key] = d;
            Save(d.Key, s);
        }

        static void MarkCharged(ChargeState s, int percent, DateTime now, bool approx)
        {
            s.LastCharge = now;
            s.Approx = approx;
            s.StartPercent = percent;
            s.Low = percent;
            s.ActiveSec = 0;
        }

        /// <summary>
        /// Чи схоже зростання на зарядку. Багато навушників віддають заряд кроками по 10%
        /// і можуть "тремтіти" на межі (60-70-60), тому для круглих значень поріг вищий.
        /// </summary>
        static bool IsJump(int low, int percent)
        {
            int diff = percent - low;
            if (diff < JumpPercent) return false;
            bool coarse = low % 10 == 0 && percent % 10 == 0 && percent != 100;
            return !coarse || diff >= CoarseJumpPercent;
        }

        /// <summary>Завершення програми або Windows: закриваємо сеанси пристроїв.</summary>
        public void Close(DateTime utcNow)
        {
            if (closed) return;
            foreach (DeviceBattery d in present.Values) AddRow(d, "disconnected", utcNow);
            present.Clear();
            Flush();
            closed = true;
        }

        void AddRow(DeviceBattery d, string ev, DateTime utcNow)
        {
            ChargeState s = Get(d.Key);
            // до першої побаченої зарядки відлік активного часу нічого не означає
            string active = s == null || s.LastCharge == null ? "" : ((long)(s.ActiveSec / 60)).ToString();
            pending.Add(string.Join(",", new[]
            {
                utcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Quote(d.Name), Quote(d.Key), ev, d.Percent.ToString(), d.Charging ? "1" : "0", active
            }));
        }

        static string Quote(string v)
        {
            return "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";
        }

        /// <summary>Якщо файл зайнятий (відкритий в Excel), рядки чекають наступного разу.</summary>
        void Flush()
        {
            if (pending.Count == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(csvPath));
                using (var fs = new FileStream(csvPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    var sb = new StringBuilder();
                    if (fs.Length == 0) sb.Append('\uFEFF').Append(Header).Append("\r\n"); // BOM — щоб Excel бачив UTF-8
                    foreach (string line in pending) sb.Append(line).Append("\r\n");
                    byte[] b = new UTF8Encoding(false).GetBytes(sb.ToString());
                    fs.Write(b, 0, b.Length);
                }
                pending.Clear();
            }
            catch
            {
                if (pending.Count > MaxPending) pending.RemoveRange(0, pending.Count - MaxPending);
            }
        }

        void Save(string key, ChargeState s)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(regKey)) k.SetValue(key, s.Serialize());
            }
            catch { }
        }

        /// <summary>"3 д 4 год", "4 год 12 хв", "12 хв".</summary>
        public static string FormatSpan(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            if (t.Days > 0) return t.Days + " д " + t.Hours + " год";
            if (t.Hours > 0) return t.Hours + " год " + t.Minutes + " хв";
            return t.Minutes + " хв";
        }

        /// <summary>"~3 д 4 год" або "ще невідомо".</summary>
        public string SinceCharge(string key, DateTime utcNow)
        {
            ChargeState s = Get(key);
            if (s == null || s.LastCharge == null) return "ще невідомо";
            return (s.Approx ? "~" : "") + FormatSpan(utcNow - s.LastCharge.Value);
        }

        /// <summary>Те саме плюс активний час і витрачені відсотки — для меню.</summary>
        public string Details(string key, DateTime utcNow)
        {
            string text = SinceCharge(key, utcNow);
            ChargeState s = Get(key);
            if (s == null || s.LastCharge == null) return text;
            text += " · на зв'язку " + FormatSpan(TimeSpan.FromSeconds(s.ActiveSec));
            int used = s.StartPercent - s.Percent;
            if (used > 0) text += " · витрачено " + used + "%";
            return text;
        }
    }
}
