// Looks for a newer release on GitHub. It only tells the user; nothing is downloaded or installed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;

static class Updates
{
    const string Latest = "https://api.github.com/repos/Fenderenko/SofaScreen/releases/latest";
    public static readonly Version Current = typeof(Updates).Assembly.GetName().Version;
    static int busy;

    // Version and page of the newest release, when it is newer than this program.
    public static string Available
    {
        get { var s = Settings.Current; Version v; return Version.TryParse(s.LatestVersion, out v) && v > Current ? s.LatestVersion : null; }
    }

    // Once a day at most, unless forced. done runs on a worker thread with null on success, otherwise a short reason.
    public static void Check(bool force, Action<string> done)
    {
        var s = Settings.Current; DateTime last;
        bool due = !DateTime.TryParse(s.UpdateCheckedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out last) || (DateTime.UtcNow - last).TotalHours >= 24;
        if (!force && (!s.CheckUpdates || !due)) return;
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(x =>
        {
            string error = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var web = new WebClient())
                {
                    web.Headers[HttpRequestHeader.UserAgent] = "SofaScreen/" + Current.ToString(2); web.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json"; web.Encoding = System.Text.Encoding.UTF8;
                    var release = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(web.DownloadString(Latest));
                    // Tags are written as "v1.0" or "1.0".
                    string tag = Convert.ToString(release["tag_name"]).TrimStart('v', 'V'); Version v;
                    if (!Version.TryParse(tag.Contains(".") ? tag : tag + ".0", out v)) throw new FormatException("tag " + tag);
                    s.LatestVersion = v.ToString(); s.LatestPage = Convert.ToString(release["html_url"]);
                }
                Log.Write("update check: latest {0}, this {1}", s.LatestVersion, Current);
            }
            catch (WebException e) when (e.Response is HttpWebResponse && ((HttpWebResponse)e.Response).StatusCode == HttpStatusCode.NotFound) { s.LatestVersion = ""; Log.Write("update check: no releases yet"); }
            catch (Exception e) { error = "Не вдалося перевірити. Перевірте інтернет."; Log.Write("update check: {0}", e.Message); }
            if (error == null) { s.UpdateCheckedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture); Settings.Save(); }
            Interlocked.Exchange(ref busy, 0);
            if (done != null) done(error);
        });
    }
}
