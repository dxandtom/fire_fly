using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace FireflyPet
{
    public partial class PetWindow
    {
        int statsBackoff = 1;
        DateTime retryStatsAt = DateTime.MinValue;
        Dictionary<string, object> configSnapshot;

        static Dictionary<string, object> ConfigMap(Config config)
        {
            return (Dictionary<string, object>)Json.S.DeserializeObject(Json.S.Serialize(config));
        }

        // 用户可能刚在外部保存了设置，而文件通知仍在消抖。只覆盖本次界面操作改过的键。
        bool WriteConfigChanges()
        {
            try
            {
                var local = ConfigMap(cfg);
                var merged = new Dictionary<string, object>(local, StringComparer.OrdinalIgnoreCase);
                bool reload = false;
                if (File.Exists(configFile))
                {
                    if (!IsSafeFileUnderDir(configFile, Program.DataDir)) return false;
                    DateTime before = File.GetLastWriteTimeUtc(configFile);
                    byte[] bytes;
                    using (var file = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        if (!TryReadBoundedBytes(file, MaxConfigBytes, out bytes)) return false;
                    string raw = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                    var disk = Json.S.DeserializeObject(raw) as Dictionary<string, object>;
                    if (disk == null || before != File.GetLastWriteTimeUtc(configFile)) return false;
                    foreach (var pair in disk)
                    {
                        object oldValue, newValue;
                        if (!configSnapshot.TryGetValue(pair.Key, out oldValue) || !local.TryGetValue(pair.Key, out newValue))
                        {
                            if (!merged.ContainsKey(pair.Key)) merged[pair.Key] = pair.Value;
                            continue;
                        }
                        if (Json.S.Serialize(oldValue) != Json.S.Serialize(newValue)) continue;
                        merged[pair.Key] = pair.Value;
                        if (Json.S.Serialize(newValue) != Json.S.Serialize(pair.Value)) reload = true;
                    }
                    if (reload)
                    {
                        // 保留用户刚写入但尚未修正的设置，不以默认值覆盖。
                        if (Json.S.Deserialize<Config>(raw) == null) return false;
                    }
                }
                if (!Json.Save(configFile, merged)) return false;
                configSnapshot = local;
                if (reload) Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { if (!isClosed) TryReloadConfig(); }));
                return true;
            }
            catch (Exception e)
            {
                Program.Log("保留磁盘上的设置，未合并本次更改：" + e.Message);
                return false;
            }
        }

        void PrepareJournal()
        {
            if (stats.MilestoneDates == null) stats.MilestoneDates = new Dictionary<string, string>();
            if (stats.Accessories == null) stats.Accessories = new List<string>();
            if (stats.RecentTurns == null) stats.RecentTurns = new List<string>();
            if (stats.History == null) stats.History = new List<DayStat>();
            if (string.IsNullOrEmpty(stats.HistoryFrom))
            {
                // 老版本只留活动日。首条历史之前是否有任务无法判断。
                stats.HistoryFrom = stats.History.Where(x => x != null && !string.IsNullOrEmpty(x.Day))
                    .Select(x => x.Day).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault() ?? stats.Today;
            }
        }

        void TrimJournal()
        {
            // 两个完整自然年（含闰日）加少量余量。
            if (stats.History.Count <= 740) return;
            stats.History.Sort((a, b) => String.CompareOrdinal(a.Day, b.Day));
            stats.History.RemoveRange(0, stats.History.Count - 740);
            stats.HistoryFrom = stats.History[0].Day;
        }

        void MarkMilestone(string key)
        {
            if (!stats.MilestoneDates.ContainsKey(key))
                stats.MilestoneDates[key] = Program.Today.ToString("yyyy-MM-dd");
        }

        static string TurnDigest(string app, string sid, string turn)
        {
            // 只在本地保留不可逆指纹，不保存提示文本和会话路径。
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Stats.NormalizeAppKey(app) + "\0" + sid + "\0" + turn));
                return BitConverter.ToString(hash, 0, 16).Replace("-", "");
            }
        }

        bool AcceptTurn(Session s, string ev, string sid, string app, string turn, long ts)
        {
            if (ev == "SessionStart" || ev == "UserPromptSubmit")
            {
                if (ev == "UserPromptSubmit" && turn.Length > 0 &&
                    ((turn == s.CurrentTurn && s.PromptAt.HasValue) ||
                     stats.RecentTurns.Contains(TurnDigest(app, sid, turn)))) return false;
                if (ts >= s.TurnStartTs && ts >= s.StateTs)
                {
                    s.TurnStartTs = ts;
                    s.TurnClosed = false;
                    s.CurrentTurn = turn;
                }
                return true;
            }
            if (ev != "Stop" && ev != "StopFailure" && ev != "TaskCanceled") return true;
            string id = turn.Length > 0 ? turn : s.CurrentTurn;
            bool same = turn.Length == 0 || s.CurrentTurn.Length == 0 || s.CurrentTurn == turn;
            if (ts < s.TurnStartTs && turn.Length == 0) return false;
            if (same && s.TurnClosed && sid.Length > 0) return false;
            if (id.Length > 0)
            {
                string key = TurnDigest(app, sid, id);
                if (stats.RecentTurns.Contains(key)) return false;
                if (stats.RecentTurns.Count >= 256) stats.RecentTurns.RemoveRange(0, stats.RecentTurns.Count - 255);
                stats.RecentTurns.Add(key);
            }
            if (ts >= s.TurnStartTs && (same || s.TurnClosed))
            {
                s.TurnClosed = true;
                s.CurrentTurn = id;
            }
            return true;
        }
    }
}
