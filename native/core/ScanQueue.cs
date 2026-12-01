using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace TwinSync.Native
{
    internal sealed class ScanQueue
    {
        private sealed class Retry
        {
            internal int Failures;
            internal DateTime DueAt;
        }

        private sealed class Pending
        {
            internal HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal Dictionary<string, Retry> Retries = new Dictionary<string, Retry>(StringComparer.OrdinalIgnoreCase);
            internal Retry ScanFailure = new Retry();
            internal bool Full = true, Watching;
            internal string Signature;
            internal DateTime LastFull;
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        private readonly Func<DateTime> utcNow;
        internal long FullScans, PathScans;
        internal Action<JObject, JArray> Changed;

        internal ScanQueue(Func<DateTime> utcNow = null) { this.utcNow = utcNow ?? (() => DateTime.UtcNow); }
        private Pending Get(string id) { Pending item; if (!pending.TryGetValue(id, out item)) pending[id] = item = new Pending(); return item; }
        internal void Watching(string id, bool value) { lock (gate) Get(id).Watching = value; }

        internal bool HasUnverified(string id)
        {
            lock (gate)
            {
                var item = Get(id);
                return item.Retries.Count != 0 || item.ScanFailure.Failures > 0;
            }
        }

        internal void Enqueue(string id, string root, string path)
        {
            lock (gate)
            {
                var item = Get(id);
                if (path == null) { item.Full = true; return; }
                var boundary = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                if (!path.StartsWith(boundary, StringComparison.OrdinalIgnoreCase)) { item.Full = true; return; }
                var relative = path.Substring(boundary.Length).Replace('\\', '/');
                if (TransferCache.Reserved(relative)) return;
                if (relative.Split('/').Any(p => p.IndexOf(".twinsync-part-", StringComparison.OrdinalIgnoreCase) >= 0)) return;
                if (item.Paths.Count >= 4096) { item.Full = true; item.Paths.Clear(); } else item.Paths.Add(relative);
            }
        }

        private void Postpone(Retry retry)
        {
            retry.Failures = Math.Min(retry.Failures + 1, 6);
            retry.DueAt = utcNow().AddSeconds(Math.Min(60, 1 << retry.Failures));
        }

        private static bool ContainsPath(HashSet<string> scopes, string path)
        {
            while (path.Length > 0)
            {
                if (scopes.Contains(path)) return true;
                var slash = path.LastIndexOf('/');
                if (slash < 0) return false;
                path = path.Substring(0, slash);
            }
            return false;
        }

        internal bool Scan(JObject folder, IndexStore index, ConfigStore config, bool manual, bool forceHash = false, Action check = null, bool changesOnly = false)
        {
            var id = (string)folder["id"];
            Pending item;
            bool full, wasDeferred;
            HashSet<string> paths;
            var signature = (string)folder["path"] + "\n" + folder["ignore"];
            lock (gate)
            {
                var now = utcNow();
                item = Get(id);
                if (item.Signature != null && item.Signature != signature)
                {
                    item.Retries.Clear();
                    item.ScanFailure = new Retry();
                }
                if (!manual && now < item.ScanFailure.DueAt) return false;
                wasDeferred = item.Retries.Count > 0 || item.ScanFailure.Failures > 0;
                full = manual || item.Full || item.Signature != signature || now - item.LastFull > TimeSpan.FromSeconds(item.Watching ? 600 : 30);
                paths = new HashSet<string>(item.Paths.Where(path => !item.Retries.ContainsKey(path)), StringComparer.OrdinalIgnoreCase);
                foreach (var pair in item.Retries)
                    if (full || now >= pair.Value.DueAt) paths.Add(pair.Key);
                item.Paths.Clear();
                item.Full = false;
            }
            if (!full && paths.Count == 0) return false;

            var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<JArray> changed = changes => { if (Changed != null) Changed(folder, changes); };
            try
            {
                int count;
                if (full)
                {
                    count = Scanner.Scan(folder, index, config, forceHash, check, path => deferred.Add(path), changed,
                        path => ContainsPath(paths, path));
                    FullScans++;
                }
                else
                {
                    count = Scanner.ScanPaths(folder, index, config, paths, check, path => deferred.Add(path), changed);
                    PathScans++;
                }
                lock (gate)
                {
                    foreach (var path in item.Retries.Keys.Where(path => !deferred.Contains(path) && (full || ContainsPath(paths, path))).ToArray())
                        item.Retries.Remove(path);
                    foreach (var path in deferred)
                    {
                        Retry retry;
                        if (!item.Retries.TryGetValue(path, out retry)) item.Retries[path] = retry = new Retry();
                        Postpone(retry);
                    }
                    item.Signature = signature;
                    item.ScanFailure = new Retry();
                    if (full) item.LastFull = utcNow();
                    // A completed retry needs one follow-up even if the unlocked file
                    // turns out to contain the same bytes as before.
                    return !changesOnly || count != 0 || (wasDeferred && item.Retries.Count == 0);
                }
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    item.Full = true;
                    item.Paths.UnionWith(paths);
                    if (!(error is OperationCanceledException)) Postpone(item.ScanFailure);
                }
                throw;
            }
        }
        internal void Forget(string id) { lock (gate) pending.Remove(id); }
    }
}
