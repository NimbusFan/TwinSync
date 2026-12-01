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
        private static JObject CurrentFolderState(CoreService core, string id)
        {
            return Api(core, "/api/state", null, "GET")["folders"].OfType<JObject>().First(folder => (string)folder["id"] == id);
        }

        private static void RepeatedScanCase(CoreService a, CoreService b, string root)
        {
            var before = checks;
            var id = Share(a, b, root, "repeat-scan");
            Put(a, id, "nested/live.txt", "already synchronized");
            Check((string)Run(a, id)["lastResult"] == "success", "Baseline sync failed.");

            // Reproduce an older installation with unequal sets of unconfirmed deletions,
            // all live files identical, and a previous successful result still in the UI.
            var originalHash = JsonUtil.Sha256File(FilePath(a, id, "nested/live.txt"));
            foreach (var core in new[] { a, b })
            {
                lock (core.Engine.ConfigurationGate)
                {
                    var index = core.Engine.IndexFor(core.Config.GetFolder(id));
                    var start = core == a ? 0 : 5000;
                    var count = core == a ? 14742 : 10000;
                    for (var i = start; i < start + count; i++)
                        index.Upsert(JsonUtil.Obj("path", "legacy/old-" + i + ".txt", "deleted", true, "size", 0, "hash", null,
                            "baseHash", originalHash, "rev", index.NextRev(), "origin", core.Config.DeviceId));
                    index.Save();
                }
            }
            Check((int)CurrentFolderState(a, id)["pendingCount"] == 14742 && (string)CurrentFolderState(a, id)["state"] == "waiting", "A dirty index leaked a previous synced flag.");

            var aPeer = a.Config.GetPeer(b.Config.DeviceId);
            var originalPort = (int)aPeer["port"];
            var method = typeof(CoreService).GetMethod("Route", BindingFlags.NonPublic | BindingFlags.Instance);
            int manifests = 0, confirmations = 0, acks = 0;
            var legacy = false;
            var proxy = new HttpServer(b.PublicDir, request =>
            {
                if (request.Path == "/peer/manifest") Interlocked.Increment(ref manifests);
                if (request.Path == "/peer/confirm") Interlocked.Increment(ref confirmations);
                if (request.Path == "/peer/ack") Interlocked.Increment(ref acks);
                var response = (HttpResponse)method.Invoke(b, new object[] { request });
                if (!legacy || request.Path != "/peer/ping") return response;
                var reply = JObject.Parse(System.Text.Encoding.UTF8.GetString(response.Body));
                reply["features"] = new JArray("resume-v1");
                return HttpResponse.Json(reply, response.Status);
            }, b.Security.Certificate);
            var port = Port();
            proxy.Start(port); aPeer["port"] = port;
            try
            {
                var sync = Run(a, id);
                Check((string)sync["lastResult"] == "success", "Large legacy deletion index did not converge.");
                AssertBothSettled(a, b, id, "large historical deletion sets");
                Check((int)sync["metrics"]["files"] == 0 && (int)sync["metrics"]["deleted"] == 0, "Historical deletions triggered file transfers or writes.");
                Check(manifests == 1 && confirmations == 1 && acks == 0, "Completed no-op repeated full manifests or per-entry acknowledgements.");
                Check(JsonUtil.Sha256File(FilePath(b, id, "nested/live.txt")) == originalHash, "Confirmation changed live contents.");
                Check(new IndexStore(a.Config.StateDir, id).Entries.Count == 14743, "Deletion history was lost.");

                var scan = a.Engine.Scans;
                var folder = a.Config.GetFolder(id);
                var path = FilePath(a, id, "nested/live.txt");
                var startFull = scan.FullScans;
                var startPath = scan.PathScans;
                var manualSyncCount = a.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync");
                for (var round = 0; round < 5; round++)
                {
                    lock (a.Engine.ConfigurationGate)
                    {
                        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(round));
                        scan.Enqueue(id, (string)folder["path"], path);
                        Check(!a.Engine.ScanPending(folder, changesOnly: true), "Timestamp-only watcher events queued an automatic sync.");
                    }
                }
                Check(scan.FullScans == startFull && scan.PathScans >= startPath + 5 && manifests == 1, "Noisy path events caused full scans or peer round trips.");
                Check(a.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync") == manualSyncCount, "No-op scans produced sync journal entries.");
                Check((int)CurrentFolderState(a, id)["pendingCount"] == 0, "Metadata-only touches created fake pending entries.");

                // Replace the real source with same-length bytes and the same timestamp.
                lock (a.Engine.ConfigurationGate)
                {
                    var stamp = File.GetLastWriteTimeUtc(path);
                    File.WriteAllText(path, new string('x', "already synchronized".Length));
                    File.SetLastWriteTimeUtc(path, stamp);
                    scan.Enqueue(id, (string)folder["path"], path);
                    Check(a.Engine.ScanPending(folder, changesOnly: true), "A real change with unchanged metadata was ignored.");
                }
                Check((int)CurrentFolderState(a, id)["pendingCount"] == 1, "New content did not become pending.");
                Run(a, id);
                AssertBothSettled(a, b, id, "real edit after watcher noise");

                // Exercise the automatic entry point, including peer-side activity reporting.
                var automaticLogA = a.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync");
                var automaticLogB = b.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync");
                var autoTime = typeof(CoreService).GetField("lastAutoAt", BindingFlags.NonPublic | BindingFlags.Instance);
                autoTime.SetValue(a, DateTime.UtcNow);
                a.Config.Settings["autoSync"] = true;
                try { a.Engine.SyncFolders(new[] { id }); }
                finally { a.Config.Settings["autoSync"] = false; }
                Check(a.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync") == automaticLogA
                    && b.Engine.Journal.Read(300).Count(item => (string)item["type"] == "sync") == automaticLogB,
                    "A no-op automatic reconciliation wrote journal records on either side.");

                var busyPath = FilePath(b, id, "busy.txt");
                using (var busy = new FileStream(busyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    busy.WriteByte(42); busy.Flush();
                    b.Engine.Scans.Enqueue(id, (string)b.Config.GetFolder(id)["path"], busyPath);
                    var blocked = Run(a, id);
                    Check((string)blocked["lastResult"] != "success" && (bool)CurrentFolderState(b, id)["awaitingScan"], "An unreadable newly created file was treated as fully synchronized.");
                    Check(!File.Exists(FilePath(a, id, "busy.txt")), "Unreadable file leaked into the synchronized output.");
                }
                b.Engine.ScanFolder(b.Config.GetFolder(id), true);
                Run(a, id);
                AssertBothSettled(a, b, id, "occupied file released");
                Check(File.ReadAllBytes(FilePath(a, id, "busy.txt")).SequenceEqual(new byte[] { 42 }), "Released file did not synchronize intact.");

                legacy = true;
                Put(b, id, "legacy-peer-new.txt", "received using older peer protocol");
                Run(a, id);
                AssertBothSettled(a, b, id, "older compatible peer");
                Check(acks > 0, "Older peer skipped the required per-entry acknowledgement.");
            }
            finally { aPeer["port"] = originalPort; proxy.Stop(); }
            Console.WriteLine("Repeated scan and pending state regressions passed: " + (checks - before) + " checks.");
        }
    }
}
