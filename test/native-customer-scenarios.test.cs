using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal static partial class WorkflowTests
    {
        private static void AssertBothSettled(CoreService a, CoreService b, string id, string scenario)
        {
            foreach (var core in new[] { a, b })
            {
                var state = Api(core, "/api/state", null, "GET");
                var folder = state["folders"].First(item => (string)item["id"] == id);
                Check((int)folder["pendingCount"] == 0 && (string)folder["state"] == "synced", scenario + ": endpoint still pending: " + folder);
                Check((int)Api(core, "/api/folders/" + id + "/files?status=pending", null, "GET")["total"] == 0, scenario + ": files UI disagrees with overview.");
                var loaded = new IndexStore(core.Config.StateDir, id);
                Check(loaded.Entries.Values.All(entry => EntryUtil.HashOf(entry) == EntryUtil.BaseHashOf(entry)), scenario + ": acknowledgements did not persist.");
            }
        }
        private static JObject WaitScenarioRun(CoreService core, string run)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 15000)
            {
                var state = (JObject)Api(core, "/api/state", null, "GET")["sync"];
                if ((string)state["runId"] == run && state["finishedAt"].Type != JTokenType.Null) return state;
                Thread.Sleep(20);
            }
            throw new Exception("Scenario run did not finish.");
        }
        private static void CustomerScenarios(CoreService a, CoreService b, string root)
        {
            var before = checks; var id = Share(a, b, root, "customer-lifecycle");
            Put(a, id, "never-sent.txt", "created while disconnected"); a.Engine.ScanFolder(a.Config.GetFolder(id), true);
            File.Delete(FilePath(a, id, "never-sent.txt")); a.Engine.ScanFolder(a.Config.GetFolder(id), true);
            Run(a, id); AssertBothSettled(a, b, id, "delete before first push");
            Put(b, id, "never-pulled.txt", "created while disconnected"); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            File.Delete(FilePath(b, id, "never-pulled.txt")); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            Run(a, id); AssertBothSettled(a, b, id, "delete before first pull");
            Put(b, id, "remote.txt", "created on receiver");
            b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            Check((string)Run(a, id)["lastResult"] == "success", "Pull should complete.");
            AssertBothSettled(a, b, id, "pull");
            Put(b, id, "remote.txt", "edited on receiver"); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            Run(a, id); AssertBothSettled(a, b, id, "remote edit");
            File.Delete(FilePath(b, id, "remote.txt")); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            Run(a, id); AssertBothSettled(a, b, id, "remote delete");
            Put(a, id, "local.txt", "push after delete"); Run(a, id); AssertBothSettled(a, b, id, "push");
            var previous = Last(a, id); b.Stop();
            try
            {
                var failed = Run(a, id);
                Check((string)failed["lastResult"] == "failed" && ((string)failed["error"]).Contains("未上线"), "Offline sync was not explicitly identified.");
                Check(Last(a, id) == previous && File.Exists(FilePath(a, id, "local.txt")), "Offline attempt changed success time or source data.");
            }
            finally { b.Start(); }
            Run(a, id); AssertBothSettled(a, b, id, "reconnect");
            for (var round = 0; round < 3; round++)
            {
                Put(a, id, "a-" + round + ".txt", "a"); Put(b, id, "b-" + round + ".txt", "b");
                a.Engine.ScanFolder(a.Config.GetFolder(id), true); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
                var ar = Api(a, "/api/sync", JsonUtil.Obj("folderId", id), "POST", 202);
                var br = Api(b, "/api/sync", JsonUtil.Obj("folderId", id), "POST", 202);
                WaitScenarioRun(a, (string)ar["runId"]); WaitScenarioRun(b, (string)br["runId"]);
                Run(a, id); AssertBothSettled(a, b, id, "simultaneous round " + round);
                Check(File.Exists(FilePath(a, id, "b-" + round + ".txt")) && File.Exists(FilePath(b, id, "a-" + round + ".txt")), "Simultaneous runs lost independent additions.");
            }
            // Inject a real change just before final verification, not a mocked status response.
            var method = typeof(CoreService).GetMethod("Route", BindingFlags.NonPublic | BindingFlags.Instance);
            var manifests = 0; var oldPort = (int)a.Config.GetPeer(b.Config.DeviceId)["port"]; var port = Port();
            var proxy = new HttpServer(b.PublicDir, request => {
                if (request.Path == "/peer/manifest" && Interlocked.Increment(ref manifests) == 2)
                { Put(b, id, "late.txt", "changed during verification"); b.Engine.ScanFolder(b.Config.GetFolder(id), true); }
                return (HttpResponse)method.Invoke(b, new object[] { request });
            }, b.Security.Certificate);
            proxy.Start(port); a.Config.GetPeer(b.Config.DeviceId)["port"] = port;
            try { Check((string)Run(a, id)["lastResult"] != "success", "Late changes were falsely declared synchronized."); }
            finally { proxy.Stop(); a.Config.GetPeer(b.Config.DeviceId)["port"] = oldPort; }
            Run(a, id); AssertBothSettled(a, b, id, "late-change retry");
            // Lose the final acknowledgement after content has arrived: report failure, then recover without retransmitting.
            var lostAck = 0; port = Port();
            proxy = new HttpServer(b.PublicDir, request => {
                if (request.Path == "/peer/ack" && Interlocked.Increment(ref lostAck) == 1)
                    return HttpResponse.Json(JsonUtil.Obj("error", "确认响应中断"), 503);
                return (HttpResponse)method.Invoke(b, new object[] { request });
            }, b.Security.Certificate);
            Put(b, id, "ack-retry.txt", "confirm me"); b.Engine.ScanFolder(b.Config.GetFolder(id), true);
            proxy.Start(port); a.Config.GetPeer(b.Config.DeviceId)["port"] = port;
            try { Check((string)Run(a, id)["lastResult"] != "success", "Lost acknowledgement was incorrectly reported as complete."); }
            finally { proxy.Stop(); a.Config.GetPeer(b.Config.DeviceId)["port"] = oldPort; }
            Run(a, id); AssertBothSettled(a, b, id, "acknowledgement retry");
            Check((long)LastSyncEvent(a)["data"]["files"] == 0, "Acknowledgement recovery retransmitted unchanged files.");
            // Activity reporting is optional; losing it must not leave verified content marked pending.
            port = Port();
            proxy = new HttpServer(b.PublicDir, request => request.Path == "/peer/activity-finish"
                ? HttpResponse.Json(JsonUtil.Obj("error", "动态通知暂不可用"), 503)
                : (HttpResponse)method.Invoke(b, new object[] { request }), b.Security.Certificate);
            b.Engine.IndexFor(b.Config.GetFolder(id)).Root["syncState"] = "waiting";
            proxy.Start(port); a.Config.GetPeer(b.Config.DeviceId)["port"] = port;
            try { Run(a, id); AssertBothSettled(a, b, id, "lost activity notification"); }
            finally { proxy.Stop(); a.Config.GetPeer(b.Config.DeviceId)["port"] = oldPort; }
            // Restart the actual receiver service, retaining only its on-disk identity and indexes.
            b.Config.Save(); b.Stop(); CoreService restarted = null;
            try
            {
                restarted = new CoreService(b.PublicDir.Substring(0, b.PublicDir.Length - "public".Length).TrimEnd('\\', '/'), b.Config.Home, b.Port, null, enabled => { });
                restarted.Config.Settings["autoSync"] = false; restarted.Config.Settings["discoveryEnabled"] = false; restarted.Start();
                Check((string)Run(a, id)["lastResult"] == "success", "Reconnecting to restarted receiver failed.");
                AssertBothSettled(a, restarted, id, "receiver restart");
            }
            finally { if (restarted != null) restarted.Stop(); b.Start(); }
            // An acknowledgement for an older version cannot erase a fresh local edit.
            var old = (JObject)a.Engine.IndexFor(a.Config.GetFolder(id)).Get("local.txt").DeepClone();
            Put(a, id, "local.txt", "new after acknowledgement snapshot"); a.Engine.ScanFolder(a.Config.GetFolder(id), true);
            a.Engine.ApplyAcks(a.Config.GetFolder(id), new JArray(old), a.Config.GetPeer(b.Config.DeviceId));
            var fresh = a.Engine.IndexFor(a.Config.GetFolder(id)).Get("local.txt");
            Check(EntryUtil.HashOf(fresh) != EntryUtil.BaseHashOf(fresh), "Stale acknowledgement erased a newer edit.");
            Run(a, id); AssertBothSettled(a, b, id, "stale ack recovery");
            foreach (var mode in new[] { "send-only", "receive-only" })
            {
                Api(a, "/api/folders/" + id, JsonUtil.Obj("mode", mode), "PATCH");
                var owner = mode == "send-only" ? b : a; var other = mode == "send-only" ? a : b;
                var path = mode + ".txt";
                Put(owner, id, path, "must remain local under this direction"); owner.Engine.ScanFolder(owner.Config.GetFolder(id), true);
                var directional = Run(a, id);
                Check((string)directional["lastResult"] != "success" && ((string)directional["error"]).Contains("方向"), "Restricted direction was falsely declared consistent.");
                Check(File.Exists(FilePath(owner, id, path)) && !File.Exists(FilePath(other, id, path)), "Direction test lost or leaked a local file.");
                Api(a, "/api/folders/" + id, JsonUtil.Obj("mode", "two-way"), "PATCH");
                Run(a, id); AssertBothSettled(a, b, id, mode + " recovery");
            }
            Exception concurrentFailure = null;
            var reader = new Thread(() => { try { for (var n = 0; n < 1000; n++) b.Engine.PendingFolders(); } catch (Exception error) { concurrentFailure = error; } });
            var offerId = JsonUtil.RandomId(); reader.Start();
            try
            {
                for (var n = 0; n < 30; n++) b.Engine.MergeFolders(new JArray(JsonUtil.Obj("id", offerId, "name", "concurrent invitation " + n)), a.Config.DeviceId);
            }
            finally { reader.Join(5000); }
            Check(concurrentFailure == null && !reader.IsAlive, "Concurrent invitation updates broke pending-folder enumeration.");
            Console.WriteLine("Customer lifecycle scenarios passed: " + (checks - before) + " checks.");
        }
    }
}
