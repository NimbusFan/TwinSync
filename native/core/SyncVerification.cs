using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal sealed partial class SyncEngine
    {
        private void FinishReconciliation(JObject peer, JObject folder, IndexStore index, PeerClient client, string mode, Action check, PairResult result, JArray errors)
        {
            check();
            // Re-read both sides: a completed transfer is not proof that the whole scope is equal.
            ScanFolder(folder, false);
            var remote = ManifestEntries(client.Manifest((string)folder["id"]));
            Dictionary<string, JObject> local;
            lock (gate) local = index.Entries.ToDictionary(pair => pair.Key, pair => (JObject)pair.Value.DeepClone(), StringComparer.OrdinalIgnoreCase);
            var matched = new JArray();
            var remaining = new List<string>(); var restricted = false;
            foreach (var path in new HashSet<string>(local.Keys.Concat(remote.Keys), StringComparer.OrdinalIgnoreCase))
            {
                JObject here, there; local.TryGetValue(path, out here); remote.TryGetValue(path, out there);
                if (EntryUtil.SameContent(here, there)) matched.Add(here.DeepClone());
                else if (here != null && EntryUtil.Deleted(here) && there == null || there != null && EntryUtil.Deleted(there) && here == null) matched.Add((here ?? there).DeepClone());
                else { remaining.Add(path); if (EntryUtil.Decide(here, there, mode, JsonUtil.GetString(Config.Settings["conflictPolicy"], "copy")) == "none") restricted = true; }
            }
            // Bounded batches also preserve compatibility with the existing acknowledgement endpoint.
            for (var offset = 0; offset < matched.Count; offset += 100)
            {
                check();
                var batch = new JArray(matched.Skip(offset).Take(100).Select(entry => entry.DeepClone()));
                client.Ack((string)folder["id"], batch);
                ApplyAcks(folder, batch, peer);
            }
            lock (gate)
            {
                check();
                ScanPending(folder);
                foreach (var pair in local) { var current = index.Get(pair.Key); if (!EntryUtil.SameContent(pair.Value, current)) remaining.Add(pair.Key); }
                foreach (var path in index.Entries.Keys) if (!local.ContainsKey(path)) remaining.Add(path);
                if (remaining.Count > 0 && index.ConflictCount == 0 && result.Failures == 0)
                {
                    result.Failures++;
                    RecordSyncError(errors, folder, peer, remaining[0], restricted ? "当前同步方向不允许传送该变更，已保留双方文件，请检查文件夹同步方向。" : "文件在核对期间发生变化，两端尚未一致，请再次同步。");
                }
            }
        }
        internal void ReceiveVerifiedStatus(JObject peer, JObject folder, bool succeeded)
        {
            lock (gate)
            {
                ScanPending(folder);
                var index = IndexFor(folder);
                var pending = index.Entries.Values.Any(entry => EntryUtil.HashOf(entry) != EntryUtil.BaseHashOf(entry));
                var complete = succeeded && !pending && index.ConflictCount == 0;
                index.Root["syncState"] = complete ? "synced" : index.ConflictCount > 0 ? "conflict" : "waiting";
                index.Root["lastResult"] = complete ? "success" : "pending";
                index.Root["lastError"] = complete ? null : "两端尚未完成核对";
                if (complete) index.LastSyncAt = JsonUtil.NowIso();
                index.Save();
                if (!syncing && complete)
                {
                    Status["lastSyncAt"] = index.LastSyncAt;
                    if (Indexes.Values.All(value => !new[] { "error", "conflict", "waiting" }.Contains((string)value.Root["syncState"])))
                    { Status["lastResult"] = "success"; Status["error"] = null; SetStatus("idle", "与 " + DisplayName(peer, Config) + " 同步完成", null); }
                }
            }
        }
    }
}
