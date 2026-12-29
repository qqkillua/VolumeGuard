// Update check: once at start-up and then once a day, VolumeGuard asks GitHub which releases exist
// (a plain HTTPS GET to api.github.com, nothing about the user is sent) and tells if a newer one is out.
// Installing it is Updater.cs.
using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace VolumeGuard
{
    /// A release of the app on GitHub and its archive.
    class ReleaseInfo
    {
        public Version Version;
        public string Tag = "";          // "v2.8.8"
        public string Url = "";          // of VolumeGuard.zip
        public string Sha256 = "";       // lower case hex, as GitHub computed it; "" = not given
        public long Size;
        public string Name { get { return Version.Build > 0 ? Version.ToString(3) : Version.ToString(2); } }
        /// GitHub gave what is needed to install it from here; otherwise only the releases page is offered.
        public bool Installable { get { return Url.Length > 0 && Sha256.Length == 64 && Size > 0; } }
    }

    static class Updates
    {
        const string Downloads = "https://github.com/qqkillua/VolumeGuard/releases/download/";
        public const string ReleasesPage = "https://github.com/qqkillua/VolumeGuard/releases";
        const string Api = "https://api.github.com/repos/qqkillua/VolumeGuard/releases?per_page=15";

        public static Version Current
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version; }
        }

        /// The newest app version among the release tags ("v2.8.0"; the plugin's "limiter-v1.3.0" are not the app).
        /// Pre-releases are skipped (2.8.7): a version is tried there first, and only a normal release is offered.
        public static ReleaseInfo NewestIn(string json)
        {
            json = json ?? "";
            ReleaseInfo best = null;
            var tags = Regex.Matches(json, "\"tag_name\"\\s*:\\s*\"v(\\d+\\.\\d+(?:\\.\\d+){0,2})\"");
            var all = Regex.Matches(json, "\"tag_name\"\\s*:");
            foreach (Match m in tags)
            {
                // this release's fields: from its tag_name up to the next release's tag_name
                int end = json.Length;
                foreach (Match t in all) if (t.Index > m.Index) { end = t.Index; break; }
                string fields = json.Substring(m.Index, end - m.Index);
                if (Regex.IsMatch(fields, "\"prerelease\"\\s*:\\s*true")) continue;
                Version v;
                if (!TryParse(m.Groups[1].Value, out v) || (best != null && v <= best.Version)) continue;
                best = new ReleaseInfo { Version = v, Tag = "v" + m.Groups[1].Value };
                ReadAsset(fields, best);
            }
            return best;
        }

        /// The archive among the release's files. Only from this repository's own release of that very version.
        static void ReadAsset(string fields, ReleaseInfo r)
        {
            var name = Regex.Match(fields, "\"name\"\\s*:\\s*\"VolumeGuard\\.zip\"");
            if (!name.Success) return;
            var url = new Regex("\"browser_download_url\"\\s*:\\s*\"([^\"]*)\"").Match(fields, name.Index);
            if (!url.Success || url.Groups[1].Value != Downloads + r.Tag + "/VolumeGuard.zip") return;
            string asset = fields.Substring(name.Index, url.Index - name.Index);
            var size = Regex.Match(asset, "\"size\"\\s*:\\s*(\\d{1,12})");
            var sha = Regex.Match(asset, "\"digest\"\\s*:\\s*\"sha256:([0-9a-fA-F]{64})\"");
            r.Url = url.Groups[1].Value;
            if (size.Success) r.Size = long.Parse(size.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (sha.Success) r.Sha256 = sha.Groups[1].Value.ToLowerInvariant();
        }

        static bool TryParse(string s, out Version v)
        {
            v = null;
            try { v = new Version(s); return true; } catch { return false; }
        }

        /// 2.8 and 2.8.0.0 are the same version.
        public static bool IsNewer(Version candidate, Version current)
        {
            if (candidate == null || current == null) return false;
            Func<Version, long> key = v => ((long)Math.Max(0, v.Major) << 48) | ((long)Math.Max(0, v.Minor) << 32) |
                                           ((long)Math.Max(0, v.Build) << 16) | (long)Math.Max(0, v.Revision);
            return key(candidate) > key(current);
        }

        public static HttpWebRequest Request(string url)
        {
            // .NET 4.x on Windows 7/8 does not offer TLS 1.2 unless asked; GitHub requires it
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "VolumeGuard/" + Current;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            return req;
        }

        /// On a worker thread; calls back (on that thread) with the newer version, or not at all.
        public static void CheckAsync(Action<ReleaseInfo> onNewer)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var req = Request(Api);
                    req.Accept = "application/vnd.github+json";
                    string json;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        json = sr.ReadToEnd();
                    ReleaseInfo newest = NewestIn(json);
                    if (newest != null && IsNewer(newest.Version, Current)) onNewer(newest);
                }
                catch (Exception ex) { Log.Line("update check failed: " + ex.Message); }
            });
        }
    }
}
