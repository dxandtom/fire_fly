using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
                    using (var file = CheckedFile.OpenForRead(configFile))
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
                        // 保存其他设置时也迁移磁盘上的旧皮肤名，保留外部刚改过的自定义文件名。
                        object diskValue = pair.Value;
                        if (pair.Key == "Spritesheet" && diskValue is string)
                            diskValue = Program.ResolveSkinName((string)diskValue) ?? diskValue;
                        merged[pair.Key] = diskValue;
                        if (Json.S.Serialize(newValue) != Json.S.Serialize(diskValue)) reload = true;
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
            var receipts = stats.EventReceipts;
            var original = stats.EventCursor;
            if (replayFiles == null && !stats.LoadPending)
            {
                try
                {
                    receipts = BoundedReceipts(receipts);
                    restartCursor = stats.EventCursor;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    // Never evict a possibly live offset to promote a fallback.
                    // Reload the intact file on the next poll after the obstacle clears.
                    receipts = null;
                    stats.LoadPending = true;
                    Program.Log("暂缓恢复事件收据: " + ex.Message);
                }
                if (receipts != null)
                    foreach (var receipt in receipts) RememberReceipt(receipt);
                if (!stats.LoadPending) RememberReceipt(restartCursor);
                // .bak/.tmp 可以恢复进度，但先补写主档才能据此删除事件。
                if (!stats.LoadPending && stats.FromFallback && restoreStatsSeq == 0)
                {
                    MarkStatsDirty();
                    statsUrgent = true;
                    restoreStatsSeq = statsMutationSeq;
                }
            }
            if (!stats.LoadPending)
            {
                // A retired or displaced cursor can still carry legacy closures.
                // Migrate those facts without putting the cursor back in the list.
                if (original != null && original != stats.EventCursor && original.ClosedTurns != null)
                    RebuildTurnStates(eventReceipts.Values.Concat(new[] { original }));
                else PrepareTurnStates();
                stats.EventReceipts = receipts;
            }
            if (stats.MilestoneDates == null) stats.MilestoneDates = new Dictionary<string, string>();
            if (stats.Accessories == null) stats.Accessories = new List<string>();
            if (stats.RecentTurns == null) stats.RecentTurns = new List<string>();
            TrimRecentTurns();
            if (stats.History == null) stats.History = new List<DayStat>();
            else stats.History.RemoveAll(x => x == null);
            if (string.IsNullOrEmpty(stats.HistoryFrom))
            {
                // 老版本只留活动日。首条历史之前是否有任务无法判断。
                stats.HistoryFrom = stats.History.Where(x => !string.IsNullOrEmpty(x.Day))
                    .Select(x => x.Day).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault() ?? stats.Today;
            }
        }

        void TrimJournal()
        {
            if (stats.History == null) return;
            stats.History.RemoveAll(x => x == null);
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
            return HashTurn(Stats.NormalizeAppKey(app), sid, turn);
        }

        // 空域只用于缺省来源标记。原 TurnDigest("", ...) 仍按 claude 计算，兼容已有收据。
        static string HashTurn(string domain, string sid, string turn)
        {
            return TurnFingerprints.ForDomain(domain, sid, turn);
        }

        const int MaxTurnStates = 1024;
        readonly LinkedList<string> turnRecency = new LinkedList<string>();
        readonly Dictionary<string, string> turnAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, string> turnDefaults = new Dictionary<string, string>(StringComparer.Ordinal);

        static void ReleaseTurnIndex(Dictionary<string, string> index, string hash, string key)
        {
            string owner;
            if (!string.IsNullOrEmpty(hash) && index.TryGetValue(hash, out owner) && owner == key)
                index.Remove(hash);
        }

        void ClaimTurnIndex(Dictionary<string, string> index, string hash, string key)
        {
            if (string.IsNullOrEmpty(hash)) return;
            string owner;
            TurnCheckpoint old;
            if (index.TryGetValue(hash, out owner) && owner != key && stats.TurnStates.TryGetValue(owner, out old))
            {
                // 换槽及旧档冲突都在同一入口转移所有权，不能只覆盖反向索引。
                if (index == turnAliases) old.AliasApp = old.AliasHash = "";
                else
                {
                    // 旧版可能把同一缺省回合按两个 app 落盘。转移标记时也继承已提交、已关闭的事实。
                    var current = stats.TurnStates[key];
                    MergeTurnProgress(current, old);
                    if (string.IsNullOrEmpty(current.AliasHash) && !string.IsNullOrEmpty(old.AliasHash))
                    {
                        current.AliasHash = old.AliasHash;
                        current.AliasApp = old.AliasApp;
                    }
                    old.DefaultHash = "";
                }
            }
            index[hash] = key;
        }

        void RemoveTurnState(string key, TurnCheckpoint state)
        {
            ReleaseTurnIndex(turnAliases, state.AliasHash, key);
            ReleaseTurnIndex(turnDefaults, state.DefaultHash, key);
            stats.TurnStates.Remove(key);
            turnRecency.Remove(state.Recency);
        }

        static void MergeTurnProgress(TurnCheckpoint state, TurnCheckpoint prior)
        {
            if (prior.PromptTs > state.PromptTs) state.StartTs = prior.StartTs > 0 ? prior.StartTs : prior.PromptTs;
            else if (state.StartTs <= 0) state.StartTs = prior.StartTs;
            state.PromptTs = Math.Max(state.PromptTs, prior.PromptTs);
            state.Closed |= prior.Closed;
            state.StateTs = Math.Max(state.StateTs, prior.StateTs);
        }

        static void MergeTurnState(TurnCheckpoint state, TurnCheckpoint prior)
        {
            // 主槽和来源槽可反复换轮，只有同一非空指纹的提交和关闭事实才不可回退。
            if (string.IsNullOrEmpty(state.TurnHash) || state.TurnHash != prior.TurnHash) return;
            if (!state.ExplicitApp && prior.ExplicitApp) state.App = prior.App;
            state.ExplicitApp |= prior.ExplicitApp;
            if (!string.IsNullOrEmpty(prior.AliasHash) &&
                (string.IsNullOrEmpty(state.AliasHash) || state.StateTs < prior.StateTs))
            {
                state.AliasHash = prior.AliasHash;
                state.AliasApp = prior.AliasApp;
            }
            if (string.IsNullOrEmpty(state.DefaultHash)) state.DefaultHash = prior.DefaultHash;
            if (!string.IsNullOrEmpty(state.DefaultHash)) state.ExplicitApp = false;
            MergeTurnProgress(state, prior);
        }

        void StoreTurnState(string key, TurnCheckpoint state)
        {
            if (state.Recency != null && state.Recency.List == turnRecency && state.Recency.Value != key)
                RemoveTurnState(state.Recency.Value, state);
            TurnCheckpoint prior;
            if (stats.TurnStates.TryGetValue(key, out prior))
            {
                MergeTurnState(state, prior);
                RemoveTurnState(key, prior);
            }
            else if (turnRecency.Count >= MaxTurnStates)
            {
                string oldest = turnRecency.First.Value;
                RemoveTurnState(oldest, stats.TurnStates[oldest]);
            }
            state.Recency = turnRecency.AddLast(key);
            stats.TurnStates[key] = state;
            ClaimTurnIndex(turnDefaults, state.DefaultHash, key);
            ClaimTurnIndex(turnAliases, state.AliasHash, key);
        }

        static bool MatchesTurn(TurnCheckpoint state, string hash)
        {
            return state != null && hash.Length > 0 && (state.TurnHash == hash || state.AliasHash == hash);
        }

        // 返回真实存储键，别名命中也只更新原检查点。来源槽须精确匹配，不能借用另一轮的编号。
        bool TryFindTurnState(string hash, string slot, out string storedKey, out TurnCheckpoint state)
        {
            storedKey = hash;
            if (stats.TurnStates.TryGetValue(hash, out state) && MatchesTurn(state, hash)) return true;
            if (turnAliases.TryGetValue(hash, out storedKey) && stats.TurnStates.TryGetValue(storedKey, out state) &&
                state.AliasHash == hash) return true;
            if (slot != null && stats.TurnStates.TryGetValue(slot, out state) && MatchesTurn(state, hash))
            {
                storedKey = slot;
                return true;
            }
            storedKey = null;
            state = null;
            return false;
        }

        // 仅缺省来源的检查点才有这个标记。显式来源仍优先精确匹配，两个显式 app 可以使用相同编号。
        bool FindTurnIdentity(string hash, string slot, string sid, string turn, bool implicitApp,
            out string storedKey, out TurnCheckpoint state)
        {
            bool exact = TryFindTurnState(hash, slot, out storedKey, out state);
            if (turnDefaults.Count == 0 || turn.Length == 0 || (exact && !implicitApp && state.ExplicitApp)) return exact;
            string marker = HashTurn("", sid, turn);
            string owner;
            TurnCheckpoint canonical;
            if (!turnDefaults.TryGetValue(marker, out owner) || !stats.TurnStates.TryGetValue(owner, out canonical) ||
                canonical.DefaultHash != marker) return exact;
            storedKey = owner;
            state = canonical;
            return true;
        }

        static bool ValidTurnDigest(string value)
        {
            return value != null && value.Length == 32 && value.All(Uri.IsHexDigit);
        }

        void PrepareTurnStates()
        {
            RebuildTurnStates(eventReceipts.Values);
        }

        void RebuildTurnStates(IEnumerable<EventCheckpoint> legacy)
        {
            var saved = stats.TurnStates;
            stats.TurnStates = new Dictionary<string, TurnCheckpoint>(StringComparer.Ordinal);
            turnRecency.Clear();
            turnAliases.Clear();
            turnDefaults.Clear();
            // Even a pruned receipt can contain the only legacy closure record.
            if (stats.EventReceipts != null)
                legacy = legacy.Concat(stats.EventReceipts.Where(x => x != null && x.ClosedTurns != null && PrepareReceipt(x)));
            foreach (var receipt in legacy.OrderBy(x => x.BatchEpoch.Length)
                .ThenBy(x => x.BatchEpoch, StringComparer.Ordinal).ThenBy(x => x.Batch))
            {
                if (receipt.ClosedTurns == null) continue;
                foreach (var item in receipt.ClosedTurns)
                    if (ValidTurnDigest(item.Key))
                        StoreTurnState(item.Key, new TurnCheckpoint { Closed = true, StateTs = item.Value, TurnHash = "" });
                receipt.ClosedTurns = null;
            }
            if (saved == null) return;
            // 从最新的槽开始保留。即使旧槽超出容量，也先把它的提交/关闭事实并入已保留的同编号回合。
            var retained = new List<KeyValuePair<string, TurnCheckpoint>>();
            var strongest = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in saved.Where(x => x.Value != null).OrderByDescending(x => x.Value.StateTs)
                .ThenBy(x => x.Key, StringComparer.Ordinal))
            {
                var state = item.Value;
                if (!ValidTurnDigest(item.Key) || (!string.IsNullOrEmpty(state.TurnHash) && !ValidTurnDigest(state.TurnHash))) continue;
                state.App = Stats.NormalizeAppKey(state.App);
                state.TurnHash = state.TurnHash ?? "";
                if (state.PromptTs < 0 || state.PromptTs >= 253402300800000L) state.PromptTs = 0;
                if (state.EndedTs < 0 || state.EndedTs >= 253402300800000L) state.EndedTs = 0;
                if (state.StartTs <= 0 && state.PromptTs > 0) state.StartTs = state.PromptTs;
                if (state.TurnHash.Length == 0 || !ValidTurnDigest(state.DefaultHash)) state.DefaultHash = "";
                if (state.DefaultHash.Length > 0) state.ExplicitApp = false;
                if (state.TurnHash.Length == 0 || !ValidTurnDigest(state.AliasHash)) state.AliasHash = "";
                state.AliasApp = state.AliasHash.Length == 0 ? "" : Stats.NormalizeAppKey(state.AliasApp);
                string hash = state.TurnHash;
                int index;
                if (hash.Length > 0 && strongest.TryGetValue(hash, out index))
                {
                    var best = retained[index];
                    MergeTurnState(best.Value, state);
                    // 主槽和来源槽均可接收无编号回调。只去掉多余的独立历史键。
                    if (item.Key == hash) continue;
                    if (best.Key == hash)
                    {
                        retained[index] = new KeyValuePair<string, TurnCheckpoint>(item.Key, best.Value);
                        continue;
                    }
                }
                else if (hash.Length > 0 && retained.Count < MaxTurnStates) strongest.Add(hash, retained.Count);
                if (retained.Count < MaxTurnStates) retained.Add(item);
            }
            // 先同步事实，再由最新的槽取得唯一的别名和缺省指纹。不要在汇总期间改写索引。
            for (int i = retained.Count - 1; i >= 0; --i)
            {
                var item = retained[i];
                if (item.Value.TurnHash.Length > 0)
                {
                    var best = retained[strongest[item.Value.TurnHash]].Value;
                    if (best != item.Value)
                    {
                        MergeTurnProgress(item.Value, best);
                        item.Value.StartTs = best.StartTs;
                        item.Value.App = best.App;
                        item.Value.ExplicitApp = best.ExplicitApp;
                        item.Value.AliasHash = item.Value.AliasApp = item.Value.DefaultHash = "";
                    }
                }
                StoreTurnState(item.Key, item.Value);
            }
        }

        static void RestoreTurnIdentity(Session s, TurnCheckpoint state)
        {
            s.App = state.App ?? "";
            s.TurnApp = state.ExplicitApp || state.TurnHash.Length > 0 ? s.App : "";
            s.CurrentTurnHash = state.TurnHash;
            s.DefaultTurnHash = state.DefaultHash ?? "";
            s.TurnAliasHash = state.AliasHash ?? "";
            s.TurnAliasApp = state.AliasApp ?? "";
            if (s.TurnAliasApp.Length > 0) s.App = s.TurnAliasApp;
        }

        void RestoreTurnState(Session s, string sid)
        {
            if (sid.Length == 0 || stats.TurnStates == null) return;
            s.TurnKey = TurnDigest("", sid, "");
            TurnCheckpoint state;
            if (!stats.TurnStates.TryGetValue(s.TurnKey, out state)) return;
            s.EndedTs = state.EndedTs;
            // SessionEnd may arrive before the very first prompt. Its display
            // app and timestamp must not supply a turn identity or submission time.
            if (s.EndedTs > 0 && state.StartTs == 0 && state.TurnHash.Length == 0 && !state.Closed) return;
            TurnCheckpoint source;
            if (state.TurnHash.Length > 0 && stats.TurnStates.TryGetValue(HashTurn("@" + state.App, sid, ""), out source) &&
                source.TurnHash == state.TurnHash && (!string.IsNullOrEmpty(source.DefaultHash) || !string.IsNullOrEmpty(source.AliasHash)))
                state = source;
            RestoreTurnIdentity(s, state);
            s.TurnClosed = state.Closed;
            s.StateTs = state.StateTs;
            s.TurnStartTs = state.StartTs;
            s.PromptTs = state.PromptTs;
            if (s.EndedTs == 0 && !state.Closed && s.PromptTs > 0 && s.PromptTs < 253402300800000L)
            {
                var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                s.PromptAt = epoch.AddMilliseconds(s.PromptTs).ToLocalTime();
                // 触发恢复的可能是旧轮回调，不能用它的时间初始化当前任务的 Last。
                s.Last = s.StateTs > s.PromptTs && s.StateTs < 253402300800000L
                    ? epoch.AddMilliseconds(s.StateTs).ToLocalTime() : s.PromptAt.Value;
            }
        }

        static void RememberTurnAlias(Session s, string sid, string source)
        {
            string app = Stats.NormalizeAppKey(source);
            if (s.DefaultTurnHash.Length > 0 && s.CurrentTurn.Length > 0 &&
                app != s.TurnAliasApp && app != Stats.NormalizeAppKey(s.TurnApp))
            {
                s.TurnAliasApp = app;
                s.TurnAliasHash = TurnDigest(app, sid, s.CurrentTurn);
            }
        }

        static TurnCheckpoint CaptureTurnState(Session s)
        {
            return new TurnCheckpoint {
                App = Stats.NormalizeAppKey(s.CurrentTurnHash.Length == 0 && s.TurnApp.Length == 0 ? s.App : s.TurnApp),
                ExplicitApp = s.TurnApp.Length > 0 && s.DefaultTurnHash.Length == 0,
                TurnHash = s.CurrentTurnHash, DefaultHash = s.DefaultTurnHash,
                AliasHash = s.TurnAliasHash, AliasApp = s.TurnAliasApp,
                Closed = s.TurnClosed,
                StateTs = s.StateTs, StartTs = s.TurnStartTs, PromptTs = s.PromptTs
            };
        }

        void RememberTurnState(Session s, string sid)
        {
            if (sid.Length == 0 || stats.TurnStates == null) return;
            if (s.TurnKey.Length == 0) s.TurnKey = TurnDigest("", sid, "");
            // 缓存当前回调可用的来源指纹，重启后仍可结算无 turn 的结束事件。
            RememberTurnAlias(s, sid, s.App);
            var main = CaptureTurnState(s);
            main.EndedTs = s.EndedTs;
            StoreTurnState(s.TurnKey, main);
        }

        void StoreSourceState(string slot, TurnCheckpoint state)
        {
            TurnCheckpoint previous;
            stats.TurnStates.TryGetValue(slot, out previous);
            StoreTurnState(slot, state);
            // 新轮接管无 turn 槽位后，旧提交仍按指纹去重，保留其原有的开放或关闭状态。
            if (previous != null && previous.TurnHash.Length > 0 && previous.TurnHash != state.TurnHash)
                StoreTurnState(previous.TurnHash, previous);
        }

        static string PromptFactKey(string sid, string app, long ts)
        {
            return HashTurn("#prompt-" + app, sid, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        void StorePromptFact(string key, string app, long ts)
        {
            StoreTurnState(key, new TurnCheckpoint { App = app, TurnHash = "",
                Closed = true, StateTs = ts, StartTs = ts, PromptTs = ts });
        }

        // 主槽尚在时 PromptTs 就是提交凭据。结束或让出主槽前，按提交来源保留精确时间，
        // 不借用后续工具回调更新的显示来源，也不占用有编号轮次的 RecentTurns。
        void RememberUnnumberedPrompt(Session s, string sid)
        {
            if (sid.Length == 0 || s.PromptTs <= 0 || s.CurrentTurnHash.Length != 0) return;
            string app = Stats.NormalizeAppKey(s.TurnApp);
            string key = PromptFactKey(sid, app, s.PromptTs);
            if (!stats.TurnStates.ContainsKey(key)) StorePromptFact(key, app, s.PromptTs);
        }

        // 跨来源时保留可匹配无 turn 结束事件的来源槽。同来源推进时，旧轮只允许按原指纹结算。
        void RememberDepartingSource(Session s, string sid, string source)
        {
            if (sid.Length == 0) return;
            RememberUnnumberedPrompt(s, sid);
            if (DifferentSource(s, source))
                StoreSourceState(HashTurn("@" + s.TurnApp, sid, ""), CaptureTurnState(s));
            else if (s.CurrentTurnHash.Length > 0)
            {
                var departing = CaptureTurnState(s);
                string slot = HashTurn("@" + departing.App, sid, "");
                TurnCheckpoint prior;
                if (stats.TurnStates.TryGetValue(slot, out prior) && prior.TurnHash == departing.TurnHash)
                {
                    MergeTurnState(departing, prior);
                    RemoveTurnState(slot, prior);
                }
                StoreTurnState(departing.TurnHash, departing);
            }
        }

        static bool TurnMismatch(Session s, string sid, string turn)
        {
            if (turn.Length == 0 || s.CurrentTurn == turn) return false;
            // 旧版明文行和新版指纹行可以交错到达。始终按原来源的指纹比较。
            if (s.CurrentTurnHash.Length > 0) return s.CurrentTurnHash != TurnDigest(s.TurnApp, sid, turn);
            return s.CurrentTurn.Length > 0;
        }

        static bool DifferentSource(Session s, string app)
        {
            if (s.TurnApp.Length == 0 || s.DefaultTurnHash.Length > 0 || app.Length == 0) return false;
            string source = Stats.NormalizeAppKey(app);
            return source != Stats.NormalizeAppKey(s.TurnApp) && source != s.TurnAliasApp;
        }

        static bool DifferentTurn(Session s, string app, string sid, string turn)
        {
            return DifferentSource(s, app) || TurnMismatch(s, sid, turn);
        }

        bool HasRecentTurn(Session s, string source, string sid, string turn)
        {
            if (turn.Length == 0 || (stats.RecentTurns.Count == 0 && !s.TurnClosed)) return false;
            string key = TurnDigest(source.Length == 0 ? s.App : source, sid, turn);
            if (stats.RecentTurns.Contains(key)) return true;
            string marker = HashTurn("", sid, turn);
            if (!stats.RecentTurns.Contains(marker) && !(s.TurnClosed && s.DefaultTurnHash == marker)) return false;
            // B 已开始也能补记 A。直接收到重复结束时同样持久化新指纹，不重开或改写会话。
            if (source.Length > 0)
            {
                RememberRecentTurn(key);
                MarkStatsDirty();
                statsUrgent = true;
            }
            return true;
        }

        bool OutsideCurrentTurn(Session s, string app, string sid, string turn)
        {
            if (DifferentSource(s, app)) return true;
            if (turn.Length == 0) return false;
            if (s.CurrentTurn.Length > 0 || s.CurrentTurnHash.Length > 0) return TurnMismatch(s, sid, turn);
            if (stats.RecentTurns.Count == 0 && stats.TurnStates.Count == 0) return false;
            string source = app.Length == 0 ? s.App : app;
            string hash = TurnDigest(source, sid, turn);
            if (stats.RecentTurns.Count > 0 &&
                (stats.RecentTurns.Contains(hash) || stats.RecentTurns.Contains(HashTurn("", sid, turn)))) return true;
            string storedKey;
            TurnCheckpoint prior;
            return sid.Length > 0 && FindTurnIdentity(hash, source.Length == 0 ? null : HashTurn("@" + source, sid, ""),
                sid, turn, app.Length == 0, out storedKey, out prior) && storedKey != s.TurnKey;
        }

        void TrimRecentTurns()
        {
            if (stats.RecentTurns.Count > 256) stats.RecentTurns.RemoveRange(0, stats.RecentTurns.Count - 256);
        }

        void RememberRecentTurn(string key)
        {
            if (stats.RecentTurns.Count >= 256) stats.RecentTurns.RemoveRange(0, stats.RecentTurns.Count - 255);
            stats.RecentTurns.Add(key);
        }

        bool RepeatedSourceStart(string sid, string source, string turn, long ts)
        {
            if (sid.Length == 0 || source.Length == 0) return false;
            TurnCheckpoint prior;
            if (!stats.TurnStates.TryGetValue(HashTurn("@" + source, sid, ""), out prior)) return false;
            if (turn.Length > 0 && !MatchesTurn(prior, TurnDigest(source, sid, turn))) return false;
            return (prior.PromptTs > 0 && ts <= prior.PromptTs) || (prior.StateTs > 0 && ts <= prior.StateTs);
        }

        bool AcceptTurn(Session s, string ev, string sid, string source, string turn, long ts)
        {
            bool implicitApp = source.Length == 0;
            string app = implicitApp ? s.App : source;
            if (ev == "SessionStart" || ev == "UserPromptSubmit")
            {
                bool prompt = ev == "UserPromptSubmit";
                string submittedHash = turn.Length == 0 ? "" : TurnDigest(app, sid, turn);
                string lookupSlot = app.Length > 0 && sid.Length > 0 ? HashTurn("@" + app, sid, "") : null;
                string slot = implicitApp ? null : lookupSlot;
                TurnCheckpoint saved = null;
                if (slot != null) stats.TurnStates.TryGetValue(slot, out saved);
                bool older = saved != null && (ts < saved.StartTs || ts < saved.StateTs);
                bool takeMain = ts >= s.TurnStartTs && ts >= s.StateTs && !(older && DifferentSource(s, source));
                bool samePromptSlot = false;
                if (prompt && turn.Length == 0 && sid.Length > 0 && ts > 0)
                {
                    string promptApp = Stats.NormalizeAppKey(source);
                    string fact = PromptFactKey(sid, promptApp, ts);
                    if (stats.TurnStates.ContainsKey(fact)) return false;
                    // A serial Stop and new submission may share a millisecond.
                    // The main slot still represents this same source/time pair.
                    samePromptSlot = s.PromptTs == ts && s.CurrentTurnHash.Length == 0 &&
                        Stats.NormalizeAppKey(s.TurnApp) == promptApp;
                    // A newer task clears EndedTs. An older submission that cannot
                    // take the main slot still needs its own durable replay key.
                    if (ts <= s.EndedTs || !takeMain)
                    {
                        if (samePromptSlot || (s.PromptTs == ts && s.CurrentTurnHash.Length > 0 && !DifferentSource(s, source)) ||
                            (saved != null && saved.PromptTs == ts)) return false;
                        StorePromptFact(fact, promptApp, ts);
                    }
                }
                bool onMain = turn.Length > 0 && s.CurrentTurnHash.Length > 0 && !DifferentTurn(s, source, sid, turn);
                TurnCheckpoint promoted = null;
                if (turn.Length > 0)
                {
                    // 同编号的 SessionStart 仍可记启动次数，但不能把已提交或已关闭的轮次重置为未提交。
                    if (onMain && (s.PromptAt.HasValue || s.PromptTs > 0 || s.TurnClosed)) return !prompt;
                    string storedKey;
                    TurnCheckpoint history;
                    if (sid.Length > 0 && FindTurnIdentity(submittedHash, lookupSlot, sid, turn, implicitApp, out storedKey, out history) &&
                        storedKey != s.TurnKey)
                    {
                        if (!prompt)
                        {
                            if (!takeMain && !history.Closed && ts > history.StateTs)
                            {
                                history.StateTs = ts;
                                StoreTurnState(storedKey, history);
                            }
                            return true;
                        }
                        if (history.PromptTs > 0 || history.Closed) return false;
                        if (!takeMain)
                        {
                            // 提交可能比同编号的启动更早。就地补全原槽，不拆出一份会被旧启动覆盖的副本。
                            history.StartTs = history.PromptTs = ts;
                            history.StateTs = Math.Max(history.StateTs, ts);
                            if (implicitApp && string.IsNullOrEmpty(history.DefaultHash))
                            {
                                history.DefaultHash = HashTurn("", sid, turn);
                                history.ExplicitApp = false;
                            }
                            StoreTurnState(storedKey, history);
                            return true;
                        }
                        if (!string.IsNullOrEmpty(history.AliasHash) || !string.IsNullOrEmpty(history.DefaultHash)) promoted = history;
                        RemoveTurnState(storedKey, history);
                    }
                    if (onMain && !takeMain)
                    {
                        if (prompt) s.TurnStartTs = s.PromptTs = ts;
                        return true;
                    }
                }
                if (takeMain)
                {
                    if (!onMain && !samePromptSlot) RememberDepartingSource(s, sid, source);
                    s.TurnStartTs = ts;
                    s.TurnClosed = false;
                    s.CurrentTurn = turn;
                    // 启动后可能已经通过工具回调登记别名。首次提交沿用同一对指纹。
                    if (promoted != null) RestoreTurnIdentity(s, promoted);
                    else if (!onMain || (s.TurnAliasHash.Length == 0 && s.DefaultTurnHash.Length == 0))
                    {
                        s.TurnApp = turn.Length == 0 ? source : app;
                        s.CurrentTurnHash = submittedHash;
                        s.DefaultTurnHash = implicitApp && turn.Length > 0 ? HashTurn("", sid, turn) : "";
                        s.TurnAliasHash = s.TurnAliasApp = "";
                    }
                    // 记账事实在接纳时写入。SessionEnd 后不恢复 UI，但迟到的提交仍只能计一次。
                    if (prompt)
                    {
                        s.PromptTs = ts;
                        s.StateTs = Math.Max(s.StateTs, ts);
                    }
                    else { s.PromptTs = 0; s.PromptAt = null; }
                }
                else if (sid.Length > 0 && ((slot != null && !older) || submittedHash.Length > 0))
                {
                    // 另一来源的主摘要可以更新得更快。仍按本来源的时间接收提交，供无 turn 结束事件匹配。
                    // 若本来源已有更新轮次，仅按非空轮次指纹记下历史提交，不能提前标为已结算。
                    var start = new TurnCheckpoint {
                        App = Stats.NormalizeAppKey(app), ExplicitApp = !implicitApp, TurnHash = submittedHash,
                        DefaultHash = implicitApp ? HashTurn("", sid, turn) : "", Closed = false,
                        StartTs = ts, StateTs = ts, PromptTs = prompt ? ts : 0
                    };
                    if (slot == null || older) StoreTurnState(submittedHash, start);
                    else StoreSourceState(slot, start);
                }
                return true;
            }
            if (ev != "Stop" && ev != "StopFailure" && ev != "TaskCanceled") return true;
            bool otherSource = DifferentSource(s, source);
            bool same = !otherSource && !TurnMismatch(s, sid, turn);
            if (same && ts < s.TurnStartTs && turn.Length == 0) return false;
            // 跨来源回调只能使用自己的指纹。显式结束也要关闭匹配的检查点，供之后无 turn 的重投核对。
            string id = same && turn.Length == 0 ? s.CurrentTurn : turn;
            string key = id.Length > 0 ? TurnDigest(app, sid, id) : (same ? s.CurrentTurnHash : "");
            string sourceKey = null;
            TurnCheckpoint prior = null;
            bool differentPriorTurn = false, historical = false;
            // 当前无编号时，先排除已知旧轮。只有从未见过的指纹才可以补给当前轮。
            if (sid.Length > 0 && (!same || (turn.Length > 0 && s.CurrentTurnHash.Length == 0)))
            {
                // 历史提交只接受带原轮次的结束事件，不占用该来源的无 turn 槽位。
                string checkpoint = app.Length > 0 ? HashTurn("@" + app, sid, "") : null;
                bool found = turn.Length > 0 && FindTurnIdentity(key, checkpoint, sid, turn, implicitApp, out sourceKey, out prior);
                if (found)
                {
                    historical = sourceKey != checkpoint || key != prior.TurnHash;
                }
                else if (checkpoint != null)
                {
                    stats.TurnStates.TryGetValue(checkpoint, out prior);
                    if (otherSource || (!same && !implicitApp && prior != null && prior.TurnHash.Length > 0))
                        sourceKey = checkpoint;
                }
                if (prior != null && sourceKey != null)
                {
                    same = false;
                    if (turn.Length == 0)
                    {
                        if (ts < prior.StartTs) return false;
                        key = prior.TurnHash;
                    }
                    // 另一个显式 turn 的迟到回调不能关闭该来源更新的提交。
                    differentPriorTurn = !found && prior.TurnHash.Length > 0 && !MatchesTurn(prior, key);
                    if (!differentPriorTurn && prior.Closed) return false;
                }
            }
            if (same && s.TurnClosed && sid.Length > 0) return false;
            bool matchedPrior = sourceKey != null && prior != null && prior.TurnHash.Length > 0 && !differentPriorTurn;
            // 提交时可能还没有 app。工具回调补全来源后，迟到的显式结束事件可携带任一来源。
            string original = same ? s.CurrentTurnHash : matchedPrior ? prior.TurnHash : "";
            string alias = same ? s.TurnAliasHash : matchedPrior ? prior.AliasHash ?? "" : "";
            string marker = matchedPrior ? prior.DefaultHash ?? "" :
                original.Length > 0 ? s.DefaultTurnHash :
                (implicitApp && id.Length > 0 ? HashTurn("", sid, id) : "");
            if (key.Length > 0)
            {
                if (stats.RecentTurns.Contains(key) || (original.Length > 0 && stats.RecentTurns.Contains(original)) ||
                    (alias.Length > 0 && stats.RecentTurns.Contains(alias)) ||
                    (marker.Length > 0 && stats.RecentTurns.Contains(marker))) return false;
                if (original.Length > 0 && original != key) RememberRecentTurn(original);
                if (alias.Length > 0 && alias != original && alias != key) RememberRecentTurn(alias);
                if (marker.Length > 0) RememberRecentTurn(marker);
                RememberRecentTurn(key);
            }
            // 只为迟到的旧轮结算。即使主摘要已经关闭，也不能用旧轮遮住该来源的下一轮。
            if (differentPriorTurn) return true;
            if (sourceKey != null && (matchedPrior || prior == null || ts >= prior.StartTs))
            {
                if (prior == null) prior = new TurnCheckpoint { App = source, ExplicitApp = true };
                if (!matchedPrior) prior.TurnHash = key; // 别名结算只关闭原记录，保留主指纹
                prior.Closed = true;
                prior.StateTs = Math.Max(prior.StateTs, ts);
                StoreTurnState(sourceKey, prior);
            }
            if (historical || (otherSource && turn.Length == 0)) return true;
            if (!otherSource && sourceKey != null) return true; // 同来源的旧检查点已单独关闭，保留主轮次
            if (ts >= s.TurnStartTs && (same || s.TurnClosed))
            {
                if (turn.Length > 0 && (!same || s.CurrentTurnHash.Length == 0))
                {
                    RememberDepartingSource(s, sid, source);
                    if (sourceKey != null)
                    {
                        s.TurnStartTs = prior.StartTs;
                        s.PromptTs = prior.PromptTs;
                    }
                    s.TurnAliasHash = s.TurnAliasApp = "";
                    s.CurrentTurn = turn;
                    s.TurnApp = app;
                    s.CurrentTurnHash = key;
                    s.DefaultTurnHash = marker;
                }
                s.TurnClosed = true;
            }
            return true;
        }
    }
}
