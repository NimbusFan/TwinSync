using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal sealed partial class SyncEngine
    {
        private static bool AcknowledgementPending(JObject entry)
        {
            return entry != null && EntryUtil.HashOf(entry) != EntryUtil.BaseHashOf(entry);
        }

        internal static string ContentDigest(IndexStore index, Action check)
        {
            // A path absent from both disks is already reconciled. Historical tombstones
            // remain in the index for peers that could still have a copy of the file.
            using (var hash = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                foreach (var pair in index.Entries.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (EntryUtil.Deleted(pair.Value) || TransferCache.Reserved(pair.Key)) continue;
                    check();
                    writer.Write(pair.Key.ToUpperInvariant());
                    writer.Write(EntryUtil.HashOf(pair.Value));
                }
                writer.Flush();
                stream.FlushFinalBlock();
                return ResumableTransfers.Hex(hash.Hash);
            }
        }

        private bool ReadyToVerify(JObject folder)
        {
            ScanPending(folder);
            return !Scans.HasUnverified((string)folder["id"]) && Directory.Exists((string)folder["path"]);
        }

        internal JObject ConfirmFolder(JObject peer, JObject folder, string digest, string activityId = null)
        {
            lock (gate)
            {
                var check = TransferGuard(peer, folder); check();
                var index = IndexFor(folder);
                var ready = ReadyToVerify(folder);
                var matches = ready && DeviceSecurity.Equal(ContentDigest(index, check), digest);
                var changed = matches && ConfirmContents(index);
                UpdateVerifiedStatus(peer, folder, matches, changed);
                if (matches && index.ConflictCount == 0) MarkIncomingConfirmed(peer, folder, activityId);
                return JsonUtil.Obj("ok", true, "matched", matches, "ready", ready, "conflicts", index.ConflictCount);
            }
        }

        private static bool ConfirmContents(IndexStore index)
        {
            var changed = false;
            foreach (var pair in index.Entries)
            {
                if (TransferCache.Reserved(pair.Key) || !AcknowledgementPending(pair.Value)) continue;
                pair.Value["baseHash"] = EntryUtil.HashOf(pair.Value);
                changed = true;
            }
            return changed;
        }

        private void FinishReconciliation(JObject peer, JObject folder, IndexStore index, PeerClient client, string mode, Action check, PairResult result, JArray errors, bool supportsConfirmation, string activityId)
        {
            string digest;
            lock (gate)
            {
                check();
                if (!ReadyToVerify(folder))
                {
                    result.Failures++;
                    RecordSyncError(errors, folder, peer, null, "有文件正在被占用或目录不可用，尚未完成核对。");
                    return;
                }
                digest = ContentDigest(index, check);
            }
            if (supportsConfirmation)
            {
                var response = client.Confirm((string)folder["id"], digest, activityId);
                if (JsonUtil.GetBool(response["matched"], false))
                {
                    lock (gate)
                    {
                        check();
                        if (ReadyToVerify(folder) && DeviceSecurity.Equal(ContentDigest(index, check), digest))
                        {
                            ConfirmContents(index);
                            if (JsonUtil.GetInt(response["conflicts"], 0) > 0 && index.ConflictCount == 0)
                            {
                                result.Failures++;
                                RecordSyncError(errors, folder, peer, null, "对方仍有文件冲突，请在对方电脑处理。");
                            }
                            return;
                        }
                    }
                    result.Failures++;
                    RecordSyncError(errors, folder, peer, null, "核对期间本机文件发生变化，请再次同步。");
                    return;
                }
                if (!JsonUtil.GetBool(response["ready"], true))
                {
                    result.Failures++;
                    RecordSyncError(errors, folder, peer, null, "对方有文件尚未扫描完成，请稍后再同步。");
                    return;
                }
            }

            // Older devices use per-entry acknowledgements. On a mismatch read the fresh
            // manifest to identify outstanding paths and retain successful partial progress.
            var remote = ManifestEntries(client.Manifest((string)folder["id"]));
            Dictionary<string, JObject> local;
            lock (gate) local = index.Entries.ToDictionary(pair => pair.Key, pair => (JObject)pair.Value.DeepClone(), StringComparer.OrdinalIgnoreCase);
            var matched = new JArray();
            string remaining = null;
            var restricted = false;
            foreach (var path in new HashSet<string>(local.Keys.Concat(remote.Keys), StringComparer.OrdinalIgnoreCase))
            {
                JObject here, there; local.TryGetValue(path, out here); remote.TryGetValue(path, out there);
                var bothAbsent = here == null && EntryUtil.Deleted(there) || there == null && EntryUtil.Deleted(here);
                if (EntryUtil.SameContent(here, there) || bothAbsent)
                {
                    if (AcknowledgementPending(here) || AcknowledgementPending(there)) matched.Add((here ?? there).DeepClone());
                }
                else
                {
                    if (remaining == null) remaining = path;
                    if (EntryUtil.Decide(here, there, mode, JsonUtil.GetString(Config.Settings["conflictPolicy"], "copy")) == "none") restricted = true;
                }
            }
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
                var unchanged = ReadyToVerify(folder) && DeviceSecurity.Equal(ContentDigest(index, check), digest);
                if ((remaining != null || !unchanged || supportsConfirmation) && index.ConflictCount == 0 && result.Failures == 0)
                {
                    result.Failures++;
                    RecordSyncError(errors, folder, peer, remaining, restricted ? "当前同步方向不允许传送该变更，已保留双方文件，请检查文件夹同步方向。" : "文件在核对期间发生变化，两端尚未一致，请再次同步。");
                }
            }
        }

        internal void ReceiveVerifiedStatus(JObject peer, JObject folder, bool succeeded)
        {
            lock (gate)
            {
                var complete = ReadyToVerify(folder) && succeeded && !IndexFor(folder).Entries.Values.Any(AcknowledgementPending);
                UpdateVerifiedStatus(peer, folder, complete);
            }
        }

        private void UpdateVerifiedStatus(JObject peer, JObject folder, bool matched, bool baselineChanged = false)
        {
            var index = IndexFor(folder);
            var complete = matched && index.ConflictCount == 0;
            var state = complete ? "synced" : index.ConflictCount > 0 ? "conflict" : "waiting";
            var changed = baselineChanged || (string)index.Root["syncState"] != state || !string.IsNullOrEmpty((string)index.Root["lastError"]);
            index.Root["syncState"] = state;
            index.Root["lastResult"] = complete ? "success" : "pending";
            index.Root["lastError"] = null;
            if (complete) index.LastSyncAt = JsonUtil.NowIso();
            // An unchanged automatic check can update the live timestamp without rewriting the index.
            if (changed) index.Save();
            if (!syncing && complete)
            {
                Status["lastSyncAt"] = index.LastSyncAt;
                if (Config.Folders.OfType<JObject>().Where(value => JsonUtil.GetBool(value["enabled"], true)
                    && !JsonUtil.GetBool(value["paused"], false) && (value["peerIds"] as JArray ?? new JArray()).Count > 0)
                    .All(value => (string)IndexFor(value).Root["syncState"] == "synced" && !IndexFor(value).Entries.Values.Any(AcknowledgementPending)))
                {
                    Status["lastResult"] = "success";
                    Status["error"] = null;
                    SetStatus("idle", "与 " + DisplayName(peer, Config) + " 同步完成", null);
                }
            }
        }
    }
}
