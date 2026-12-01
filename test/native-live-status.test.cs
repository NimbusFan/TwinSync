using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal static partial class WorkflowTests
    {
        private static JObject WaitLiveProgress(CoreService core, Func<JObject, bool> condition)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 5000)
            {
                var status = (JObject)Api(core, "/api/state", null, "GET")["sync"];
                if (condition(status)) return status;
                Thread.Sleep(40);
            }
            throw new Exception("Remote synchronization progress was not visible.");
        }

        private static void LivePeerStatusCases(CoreService a, CoreService b, string root)
        {
            var before = checks;
            var id = Share(a, b, root, "live-peer-status");
            var outgoing = a.Config.GetPeer(b.Config.DeviceId);
            var oldPort = (int)outgoing["port"];
            var handler = typeof(CoreService).GetMethod("Route", BindingFlags.NonPublic | BindingFlags.Instance);
            foreach (var mode in new[] { "upload", "download", "empty", "cancel" })
            {
                var name = mode + ".bin";
                var sending = mode == "download" ? b : a;
                var target = sending == a ? b : a;
                if (mode != "empty")
                {
                    File.WriteAllBytes(FilePath(sending, id, name), new byte[ResumableTransfers.ChunkSize + 123]);
                    sending.Engine.ScanFolder(sending.Config.GetFolder(id), true);
                }
                using (var entered = new ManualResetEvent(false))
                using (var release = new ManualResetEvent(false))
                {
                    var blocked = 0;
                    var proxy = new HttpServer(b.PublicDir, request =>
                    {
                        var response = (HttpResponse)handler.Invoke(b, new object[] { request });
                        var path = request.Path;
                        var shouldBlock = mode == "empty" ? path == "/peer/manifest" :
                            mode == "download" ? path == "/peer/file" && request.Method == "GET" :
                            path.StartsWith("/peer/transfers/") && request.Method == "PUT";
                        if (shouldBlock && Interlocked.Increment(ref blocked) == (mode == "download" ? 2 : 1))
                        {
                            entered.Set();
                            release.WaitOne(10000);
                        }
                        return response;
                    }, b.Security.Certificate);
                    var port = Port();
                    proxy.Start(port); outgoing["port"] = port;
                    try
                    {
                        var run = Api(a, "/api/sync", JsonUtil.Obj("folderId", id), "POST", 202);
                        Check(entered.WaitOne(5000), "Transfer did not reach the receiver fixture.");
                        var status = WaitLiveProgress(b, state =>
                            (bool?)state["incoming"] == true && (string)state["state"] == "syncing" &&
                            (mode == "empty" || (bool?)state["transferActive"] == true && (long?)state["fileBytesDone"] > 0));
                        Check((string)status["currentPeer"] == a.Config.DeviceId && (string)status["currentFolder"] == id, "Remote status used the wrong device or folder.");
                        Check((string)CurrentFolderState(b, id)["state"] == "syncing", "Remote overview folder did not show syncing.");
                        if (mode == "empty") Check((bool?)status["transferActive"] == false, "An empty check reported invented file progress.");
                        else Check((string)status["currentFile"] == name && (string)status["transferDirection"] == (mode == "download" ? "upload" : "download"), "Remote file or transfer direction was incorrect.");
                        if (mode == "cancel") Api(a, "/api/settings", JsonUtil.Obj("syncPaused", true), "PATCH");
                        release.Set();
                        var result = WaitScenarioRun(a, (string)run["runId"]);
                        Check((string)result["lastResult"] == (mode == "cancel" ? "paused" : "success"), "Transfer result changed because of progress reporting.");
                        var after = WaitLiveProgress(b, state => (bool?)state["incoming"] != true);
                        if (mode == "cancel")
                            Check((string)after["state"] == "waiting" && !File.Exists(FilePath(b, id, name)), "Remote UI did not clear after cancellation or accepted cancelled bytes.");
                        else if (mode != "empty")
                            Check(JsonUtil.Sha256File(FilePath(target, id, name)) == JsonUtil.Sha256File(FilePath(sending, id, name)), "Progress notification changed file contents.");
                    }
                    finally
                    {
                        release.Set(); proxy.Stop(); outgoing["port"] = oldPort;
                        if (a.Engine.PauseRequested) Api(a, "/api/settings", JsonUtil.Obj("syncPaused", false), "PATCH");
                    }
                }
            }

            var client = new PeerClient(outgoing, a.Config.DeviceId);
            var session = Guid.NewGuid().ToString("D");
            var data = JsonUtil.Obj("folder", id, "id", session, "start", true);
            Check((bool)client.RequestJson("/peer/activity-live", HttpMethod.Post, data, 3000)["ok"], "Authorized peer did not start the live session.");
            Check((bool?)b.Engine.SyncSnapshot(DateTime.UtcNow + SyncEngine.IncomingSyncTimeout + TimeSpan.FromSeconds(1))["incoming"] != true,
                "Lost connection left the remote UI stuck syncing.");
            data["start"] = false;
            Check(!(bool)client.RequestJson("/peer/activity-live", HttpMethod.Post, data, 3000)["ok"], "A late progress packet revived an expired session.");
            data["folder"] = Guid.NewGuid().ToString("D");
            try { client.RequestJson("/peer/activity-live", HttpMethod.Post, data, 3000); Check(false, "Unshared status request was accepted."); }
            catch (PeerRequestException error) { Check(error.Status == 403, "Unexpected error for an unshared live notification."); }
            Console.WriteLine("Live peer synchronization status passed: " + (checks - before) + " checks.");
        }
    }
}
