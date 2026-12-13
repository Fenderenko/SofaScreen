// Gets ffmpeg on the first run. It is not shipped with the program: it has its own licence and is about 100 MB.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;

static class FfmpegSetup
{
    // Release builds of gyan.dev, the ones linked from ffmpeg.org for Windows. They are taken from the author's GitHub
    // mirror: its interface gives the checksum of each file, and it serves programs. The version is fixed to one this
    // program was tested with, because new ffmpeg versions change options (9.1 dropped the input -thread_queue_size).
    const string Releases = "https://api.github.com/repos/GyanD/codexffmpeg/releases/tags/9.1";
    public const string Site = "https://www.gyan.dev/ffmpeg/builds/";
    // -1 while idle, otherwise the downloaded part in percent; 100 while the archive is checked and unpacked.
    static volatile int percent = -1;
    public static int Percent { get { return percent; } }
    public static volatile string Error;
    public static bool Busy { get { return percent >= 0; } }
    public static bool Present { get { return File.Exists(Pipeline.Ffmpeg); } }
    static readonly string Agent = "SofaScreen/" + typeof(FfmpegSetup).Assembly.GetName().Version.ToString(2);

    public static void Start(Action done)
    {
        if (Busy) return;
        percent = 0; Error = null;
        var t = new Thread(() =>
        {
            string zip = Path.Combine(Settings.DataDir, "ffmpeg-download.zip");
            try { Fetch(zip); Log.Write("ffmpeg installed: {0}", Pipeline.Ffmpeg); }
            catch (Exception e) { Error = e is WebException || e is IOException ? "Не вдалося завантажити. Перевірте інтернет і спробуйте ще раз." : e.Message; Log.Write("ffmpeg download: {0}", e); }
            finally { try { File.Delete(zip); } catch { } percent = -1; if (done != null) done(); }
        });
        t.IsBackground = true; t.Start();
    }

    static void Fetch(string zip)
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        string url, expected;
        using (var web = new WebClient())
        {
            web.Headers[HttpRequestHeader.UserAgent] = Agent; web.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json"; web.Encoding = System.Text.Encoding.UTF8;
            var release = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(web.DownloadString(Releases));
            var asset = ((object[])release["assets"]).Cast<Dictionary<string, object>>().FirstOrDefault(x => ((string)x["name"]).EndsWith("-essentials_build.zip", StringComparison.OrdinalIgnoreCase));
            if (asset == null) throw new InvalidDataException("На сайті не знайдено потрібного архіву ffmpeg.");
            url = (string)asset["browser_download_url"]; expected = asset.ContainsKey("digest") ? Convert.ToString(asset["digest"]) : "";
            if (!expected.StartsWith("sha256:")) throw new InvalidDataException("Сайт не повідомив контрольну суму архіву ffmpeg.");
            expected = expected.Substring(7).ToLowerInvariant();
        }
        var request = (HttpWebRequest)WebRequest.Create(url); request.UserAgent = Agent;
        using (var response = (HttpWebResponse)request.GetResponse())
        using (var from = response.GetResponseStream())
        using (var to = File.Create(zip))
        {
            long length = response.ContentLength, have = 0;
            byte[] buffer = new byte[1 << 16]; int n;
            while ((n = from.Read(buffer, 0, buffer.Length)) > 0) { to.Write(buffer, 0, n); have += n; if (length > 0) percent = (int)Math.Min(99, have * 100 / length); }
            if (length > 0 && have != length) throw new IOException("download incomplete");
        }
        percent = 100;
        string actual; using (var sha = SHA256.Create()) using (var f = File.OpenRead(zip)) actual = string.Concat(sha.ComputeHash(f).Select(b => b.ToString("x2")));
        Log.Write("ffmpeg download {0}: sha256 {1}, expected {2}", url, actual, expected);
        if (actual != expected) throw new InvalidDataException("Завантажений файл пошкоджено. Спробуйте ще раз.");
        string target = Path.Combine(Settings.DataDir, "ffmpeg.exe"), part = target + ".part";
        using (var archive = ZipFile.OpenRead(zip))
        {
            var exe = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
            if (exe == null) throw new InvalidDataException("У завантаженому архіві немає ffmpeg.exe.");
            exe.ExtractToFile(part, true);
            // The licence goes with the program it belongs to.
            var license = archive.Entries.FirstOrDefault(e => e.FullName.Count(c => c == '/') == 1 && e.Name == "LICENSE");
            if (license != null) license.ExtractToFile(Path.Combine(Settings.DataDir, "ffmpeg-LICENSE.txt"), true);
        }
        if (File.Exists(target)) File.Delete(target);
        File.Move(part, target);
    }
}
