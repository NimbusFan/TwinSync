using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal sealed partial class SyncEngine
    {
        private sealed class IncomingSync
        {
            internal string Id;
            internal bool Confirmed;
            internal JObject Peer, Folder, Progress;
            internal DateTime SeenAt;
            internal Action Check;
        }

        private readonly Dictionary<string, IncomingSync> incomingSyncs = new Dictionary<string, IncomingSync>();
        internal static readonly TimeSpan IncomingSyncTimeout = TimeSpan.FromSeconds(12);

        private static string IncomingKey(JObject peer, JObject folder)
        {
            return (string)peer["id"] + ":" + (string)folder["id"];
        }

        private void PruneIncomingSyncs(DateTime now)
        {
            foreach (var item in incomingSyncs.ToArray())
            {
                try
                {
                    if (now - item.Value.SeenAt < IncomingSyncTimeout)
                    {
                        item.Value.Check();
                        continue;
                    }
                }
                catch (OperationCanceledException) { }
                incomingSyncs.Remove(item.Key);
                if (!item.Value.Confirmed && now - item.Value.SeenAt >= IncomingSyncTimeout && !syncing && !requestedPause)
                {
                    Status["lastResult"] = "pending";
                    Status["error"] = null;
                    Status["errors"] = new JArray();
                    SetStatus("waiting", "对方的同步进度连接已中断", null);
                }
            }
        }

        internal bool UpdateIncomingSync(JObject peer, JObject folder, string id, bool starting, JObject progress)
        {
            lock (gate)
            {
                var check = TransferGuard(peer, folder);
                check();
                var now = DateTime.UtcNow;
                PruneIncomingSyncs(now);
                var key = IncomingKey(peer, folder);
                IncomingSync session;
                incomingSyncs.TryGetValue(key, out session);
                if (!starting && (session == null || session.Id != id || session.Confirmed)) return false;
                if (starting && (session == null || session.Id != id))
                    incomingSyncs[key] = session = new IncomingSync { Id = id, Peer = peer, Folder = folder, Check = check };
                session.SeenAt = now;
                session.Progress = progress;
                PeerPresence(peer, true);
                return true;
            }
        }

        private void MarkIncomingConfirmed(JObject peer, JObject folder, string id)
        {
            IncomingSync session;
            if (id != null && incomingSyncs.TryGetValue(IncomingKey(peer, folder), out session) && session.Id == id)
            {
                session.Confirmed = true;
                session.SeenAt = DateTime.UtcNow;
            }
        }

        private void EndIncomingSync(JObject peer, JObject folder, string id, bool succeeded, bool cancelled)
        {
            if (id == null) return;
            var key = IncomingKey(peer, folder);
            IncomingSync session;
            if (!incomingSyncs.TryGetValue(key, out session) || session.Id != id) return;
            incomingSyncs.Remove(key);
            if (succeeded || syncing || requestedPause) return;
            Status["lastResult"] = "pending";
            Status["error"] = null;
            Status["errors"] = new JArray();
            SetStatus("waiting", cancelled ? "对方已停止本次同步" : "对方发起的同步尚未完成", null);
        }

        internal JObject SyncSnapshot(DateTime? now = null)
        {
            lock (gate)
            {
                PruneIncomingSyncs(now ?? DateTime.UtcNow);
                var snapshot = (JObject)Status.DeepClone();
                if (syncing || requestedPause) return snapshot;
                var session = incomingSyncs.Values.Where(item => !item.Confirmed).OrderByDescending(item => item.SeenAt).FirstOrDefault();
                if (session == null) return snapshot;

                var progress = session.Progress;
                var direction = (string)progress["direction"];
                var active = direction == "upload" || direction == "download";
                var total = Math.Max(0, JsonUtil.GetLong(progress["total"], 0));
                var file = JsonUtil.GetString(progress["file"], "");
                return JsonUtil.Obj("state", "syncing", "incoming", true,
                    "message", DisplayName(session.Peer, Config) + " 正在同步「" + session.Folder["name"] + "」",
                    "currentPeer", session.Peer["id"], "currentFolder", session.Folder["id"],
                    "currentFile", file.Length <= 4096 ? file : null, "transferActive", active,
                    "transferDirection", active ? (direction == "upload" ? "download" : "upload") : null,
                    "fileBytesDone", Math.Min(total, Math.Max(0, JsonUtil.GetLong(progress["done"], 0))), "fileBytesTotal", total,
                    "speed", active ? Math.Max(0, JsonUtil.GetLong(progress["speed"], 0)) : 0,
                    "done", 0, "total", 0, "lastSyncAt", snapshot["lastSyncAt"],
                    "runId", snapshot["runId"], "finishedAt", snapshot["finishedAt"], "lastResult", snapshot["lastResult"],
                    "resultMessage", snapshot["message"], "error", snapshot["error"]);
            }
        }

        private Timer StartPeerProgress(SyncPair pair, string id)
        {
            var folderId = (string)pair.Folder["id"];
            var client = new PeerClient(pair.Peer, Config.DeviceId, pair.Check);
            var sending = 0;
            Action<bool> send = starting =>
            {
                if (Interlocked.Exchange(ref sending, 1) != 0) return;
                try
                {
                    JObject data;
                    lock (gate)
                    {
                        if (!syncing || (string)Status["currentFolder"] != folderId || (string)Status["currentPeer"] != (string)pair.Peer["id"]) return;
                        var active = !starting && JsonUtil.GetBool(Status["transferActive"], false);
                        data = JsonUtil.Obj("folder", folderId, "id", id, "start", starting,
                            "file", starting ? null : Status["currentFile"],
                            "direction", active ? Status["transferDirection"] : null,
                            "done", active ? JsonUtil.GetLong(Status["fileBytesDone"], 0) : 0,
                            "total", active ? JsonUtil.GetLong(Status["fileBytesTotal"], 0) : 0,
                            "speed", active ? JsonUtil.GetLong(Status["speed"], 0) : 0);
                    }
                    client.RequestJson("/peer/activity-live", HttpMethod.Post, data, 1500);
                }
                catch { /* Live display can be lost without interrupting the file operation. */ }
                finally { Interlocked.Exchange(ref sending, 0); }
            };
            send(true);
            return new Timer(delegate { send(false); }, null, 1000, 1000);
        }
    }
}
