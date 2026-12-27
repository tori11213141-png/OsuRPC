// osu!lazer Discord RPC + tosu. Работает в трее, без окон.
// Выход: ПКМ по иконке в трее -> «Выход».
// Совместимо с C# 5 (компилятор, встроенный в Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace OsuRpc
{
    static class Config
    {
        public const string AppName = "OsuRPC";
        public const string Version = "1.1.0";
        public const string ClientId = "1586308153577050154";
        public const string TosuHttp = "http://127.0.0.1:24050";
        public const string TosuVersion = "v4.27.0";
        public const string TosuRelease = "https://api.github.com/repos/tosuapp/tosu/releases/tags/" + TosuVersion;
        public const int UpdateInterval = 30000;
        public const int RetryInterval = 5000;
        public static readonly bool EnableCoverUpload = true;
        public const string DefaultIcon = "https://raw.githubusercontent.com/ppy/osu-wiki/master/wiki/Brand_identity_guidelines/img/osu-logo-white.png";
        public const string LitterboxApi = "https://litterbox.catbox.moe/resources/internals/api.php";
        public static readonly string WorkDir = Path.Combine(
            Environment.GetEnvironmentVariable("LOCALAPPDATA")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppName);
    }

    static class Log
    {
        static readonly object Sync = new object();
        const long MaxBytes = 1000000;

        public static void Info(string m) { Write("INFO", m); }
        public static void Warn(string m) { Write("WARNING", m); }
        public static void Error(string m) { Write("ERROR", m); }

        static void Write(string level, string message)
        {
            lock (Sync)
            {
                try
                {
                    string path = Path.Combine(Config.WorkDir, "app.log");
                    FileInfo f = new FileInfo(path);
                    if (f.Exists && f.Length >= MaxBytes)
                    {
                        File.Delete(path + ".2");
                        if (File.Exists(path + ".1")) File.Move(path + ".1", path + ".2");
                        File.Move(path, path + ".1");
                    }
                    string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture);
                    File.AppendAllText(path, time + " [" + level + "] " + message + Environment.NewLine, new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }
    }

    class HttpResult
    {
        public int Status;
        public byte[] Content;
        public string Text { get { return Encoding.UTF8.GetString(Content); } }
    }

    static class Http
    {
        static HttpWebRequest Create(string url, int timeoutMs)
        {
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.Timeout = timeoutMs;
            r.ReadWriteTimeout = timeoutMs;
            r.UserAgent = Config.AppName + "/" + Config.Version;
            r.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            // к локальному tosu ходим без системного прокси
            if (r.RequestUri.IsLoopback) r.Proxy = null;
            return r;
        }

        static HttpResult Read(HttpWebRequest request)
        {
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException e)
            {
                response = e.Response as HttpWebResponse;
                if (response == null) throw;
            }
            using (response)
            using (Stream s = response.GetResponseStream())
            using (MemoryStream m = new MemoryStream())
            {
                s.CopyTo(m);
                return new HttpResult { Status = (int)response.StatusCode, Content = m.ToArray() };
            }
        }

        public static HttpResult Get(string url, int timeoutMs)
        {
            return Read(Create(url, timeoutMs));
        }

        public static HttpResult UploadJpeg(string url, byte[] image, int timeoutMs)
        {
            string boundary = "----OsuRPC" + Guid.NewGuid().ToString("N");
            MemoryStream body = new MemoryStream();
            Action<string> text = delegate(string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s);
                body.Write(b, 0, b.Length);
            };
            text("--" + boundary + "\r\nContent-Disposition: form-data; name=\"reqtype\"\r\n\r\nfileupload\r\n");
            text("--" + boundary + "\r\nContent-Disposition: form-data; name=\"time\"\r\n\r\n24h\r\n");
            text("--" + boundary + "\r\nContent-Disposition: form-data; name=\"fileToUpload\"; filename=\"c.jpg\"\r\nContent-Type: image/jpeg\r\n\r\n");
            body.Write(image, 0, image.Length);
            text("\r\n--" + boundary + "--\r\n");

            HttpWebRequest r = Create(url, timeoutMs);
            r.Method = "POST";
            r.ContentType = "multipart/form-data; boundary=" + boundary;
            r.ContentLength = body.Length;
            using (Stream s = r.GetRequestStream()) body.WriteTo(s);
            return Read(r);
        }
    }

    // Безопасный доступ к разобранному JSON (аналог "d.get(k) or ..." из оригинала)
    static class Json
    {
        public static Dictionary<string, object> Parse(string text)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            return (Dictionary<string, object>)js.DeserializeObject(text);
        }

        public static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            return Get(d, key) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            return Convert.ToString(Get(d, key), CultureInfo.InvariantCulture) ?? "";
        }

        public static double Num(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            if (v == null || (v as string) == "") return 0;
            return Convert.ToDouble(v, CultureInfo.InvariantCulture);
        }
    }

    class MapInfo
    {
        public string Title, Artist, Version, Background, MapKey, Rank;
        public long SetId, Combo;
        public double Stars, CurrentPp, SsPp, Accuracy;
        public bool Playing;

        static long Total(Dictionary<string, object> hits)
        {
            long sum = 0;
            foreach (string k in new[] { "300", "100", "50", "0" }) sum += (long)Json.Num(hits, k);
            return sum;
        }

        static bool IsPlayState(double n) { return n == 2 || n == 7 || n == 14; }

        public static MapInfo Parse(Dictionary<string, object> d)
        {
            MapInfo m = new MapInfo();
            if (Json.Get(d, "beatmap") is Dictionary<string, object>)
            {
                // формат /json/v2
                var bm = Json.Obj(d, "beatmap");
                var pl = Json.Obj(d, "play");
                var pf = Json.Obj(d, "performance");
                var st = Json.Obj(d, "state");

                m.Title = Json.Str(bm, "title").Trim();
                m.Artist = Json.Str(bm, "artist").Trim();
                m.Version = Json.Str(bm, "version").Trim();
                m.SetId = (long)Json.Num(bm, "set");
                m.Stars = Json.Num(Json.Obj(Json.Obj(bm, "stats"), "stars"), "total");
                m.Background = Json.Str(Json.Obj(d, "files"), "background");
                m.MapKey = Json.Str(Json.Obj(d, "folders"), "beatmap") + "/" + m.SetId;

                long total = Total(Json.Obj(pl, "hits"));
                m.Combo = (long)Json.Num(Json.Obj(pl, "combo"), "current");
                long score = (long)Json.Num(pl, "score");

                string name = Json.Str(st, "name").ToLowerInvariant();
                m.Playing = name == "play" || name == "playing" || name == "loading" || name == "result"
                    || name == "ranking" || name == "pause"
                    || IsPlayState(Json.Num(st, "number")) || total > 0 || score > 0;

                m.CurrentPp = Json.Num(Json.Obj(pl, "pp"), "current");
                if (m.CurrentPp == 0) m.CurrentPp = Json.Num(Json.Obj(pf, "pp"), "current");
                m.SsPp = Json.Num(Json.Obj(pf, "accuracy"), "100");
                m.Rank = Json.Str(Json.Obj(pl, "rank"), "current");
                m.Accuracy = Json.Num(pl, "accuracy");
            }
            else
            {
                // старый формат /json
                var menu = Json.Obj(d, "menu");
                var bm = Json.Obj(menu, "bm");
                var meta = Json.Obj(bm, "metadata");
                var gp = Json.Obj(d, "gameplay");
                var hits = Json.Obj(gp, "hits");
                var paths = Json.Obj(bm, "path");

                m.Title = Json.Str(meta, "title").Trim();
                m.Artist = Json.Str(meta, "artist").Trim();
                m.Version = Json.Str(meta, "difficulty").Trim();
                m.SetId = (long)Json.Num(bm, "set");
                m.Stars = Json.Num(Json.Obj(bm, "stats"), "fullSR");
                m.Background = Json.Str(paths, "bg");
                m.MapKey = Json.Str(paths, "folder") + "/" + m.SetId;

                long total = Total(hits);
                m.Combo = (long)Json.Num(Json.Obj(gp, "combo"), "current");
                m.Playing = IsPlayState(Json.Num(menu, "state")) || total > 0 || (long)Json.Num(gp, "score") > 0;

                m.CurrentPp = Json.Num(Json.Obj(gp, "pp"), "current");
                m.SsPp = Json.Num(Json.Obj(menu, "pp"), "100");
                m.Rank = Json.Str(Json.Obj(hits, "grade"), "current");
                m.Accuracy = Json.Num(gp, "accuracy");
            }
            if (m.Rank == "") m.Rank = "SS";
            return m;
        }
    }

    class DiscordPipe : IDisposable
    {
        NamedPipeClientStream pipe;

        public void Connect()
        {
            pipe = new NamedPipeClientStream(".", "discord-ipc-0", PipeDirection.InOut);
            pipe.Connect(1000);
            Send(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", Config.ClientId } });
        }

        public void SendActivity(string details, string state, string image, string text, long start)
        {
            var activity = new Dictionary<string, object>
            {
                { "details", details },
                { "state", state },
                { "status_display_type", 1 },
                { "timestamps", new Dictionary<string, object> { { "start", start } } },
                { "assets", new Dictionary<string, object> { { "large_image", image }, { "large_text", text } } }
            };
            int pid;
            using (Process p = Process.GetCurrentProcess()) pid = p.Id;
            Send(1, new Dictionary<string, object>
            {
                { "cmd", "SET_ACTIVITY" },
                { "args", new Dictionary<string, object> { { "pid", pid }, { "activity", activity } } },
                { "nonce", Guid.NewGuid().ToString() }
            });
        }

        void Send(int opcode, object payload)
        {
            byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(payload));
            byte[] packet = new byte[8 + data.Length];
            BitConverter.GetBytes(opcode).CopyTo(packet, 0);
            BitConverter.GetBytes(data.Length).CopyTo(packet, 4);
            data.CopyTo(packet, 8);
            pipe.Write(packet, 0, packet.Length);
            pipe.Flush();

            byte[] head = ReadExact(8);
            int length = BitConverter.ToInt32(head, 4);
            if (length > 0) ReadExact(length);
        }

        byte[] ReadExact(int count)
        {
            byte[] buffer = new byte[count];
            int done = 0;
            while (done < count)
            {
                int n = pipe.Read(buffer, done, count - done);
                if (n == 0) throw new IOException("Discord закрыл соединение");
                done += n;
            }
            return buffer;
        }

        public void Dispose()
        {
            if (pipe != null) pipe.Dispose();
        }
    }

    class RpcWorker
    {
        readonly ManualResetEvent stop;
        readonly object sync = new object();
        string mapKey;
        string coverUrl = Config.DefaultIcon;

        public RpcWorker(ManualResetEvent stop) { this.stop = stop; }

        DiscordPipe ConnectDiscord()
        {
            while (!stop.WaitOne(0))
            {
                DiscordPipe rpc = new DiscordPipe();
                try
                {
                    rpc.Connect();
                    Log.Info("Discord: подключено к discord-ipc-0");
                    return rpc;
                }
                catch (Exception e)
                {
                    rpc.Dispose();
                    Log.Warn("Discord: ждём клиент (" + e.Message + ")");
                    if (stop.WaitOne(Config.RetryInterval)) break;
                }
            }
            return null;
        }

        static string UploadLocalCover(string background)
        {
            if (!Config.EnableCoverUpload) return Config.DefaultIcon;
            var urls = new List<string> { Config.TosuHttp + "/files/beatmap/background" };
            if (!string.IsNullOrEmpty(background))
            {
                string[] parts = background.Replace('\\', '/').Split('/');
                for (int i = 0; i < parts.Length; i++) parts[i] = Uri.EscapeDataString(parts[i]);
                urls.Add(Config.TosuHttp + "/files/beatmap/" + string.Join("/", parts));
            }
            foreach (string url in urls)
            {
                try
                {
                    HttpResult r = Http.Get(url, 2000);
                    if (r.Status != 200 || r.Content.Length <= 500) continue;
                    HttpResult up = Http.UploadJpeg(Config.LitterboxApi, r.Content, 6000);
                    string link = up.Text.Trim();
                    if (up.Status == 200 && link.StartsWith("https://", StringComparison.Ordinal)) return link;
                }
                catch (Exception) { }
            }
            return Config.DefaultIcon;
        }

        void StartCoverJob(string key, string background)
        {
            Thread t = new Thread(delegate()
            {
                string url = UploadLocalCover(background);
                lock (sync) { if (key == mapKey) coverUrl = url; }
            });
            t.IsBackground = true;
            t.Start();
        }

        static string Cut(string s)
        {
            if (s.Length <= 128) return s;
            return s.Substring(0, char.IsHighSurrogate(s[127]) ? 127 : 128);
        }

        static string F(string format, params object[] args)
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }

        public void Run()
        {
            DiscordPipe rpc = ConnectDiscord();
            if (rpc == null) return;

            long sessionStart = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            string last = null;
            bool tosuConnected = false;
            Log.Info("Подключение к tosu: " + Config.TosuHttp);

            while (!stop.WaitOne(0))
            {
                try
                {
                    HttpResult resp = Http.Get(Config.TosuHttp + "/json/v2", 2000);
                    if (resp.Status != 200 || resp.Text.Trim().Length == 0)
                    {
                        resp = Http.Get(Config.TosuHttp + "/json", 2000);
                        if (resp.Status != 200) throw new Exception("HTTP " + resp.Status);
                    }
                    if (!tosuConnected)
                    {
                        tosuConnected = true;
                        Log.Info("tosu: поток данных подключён");
                    }

                    MapInfo m = MapInfo.Parse(Json.Parse(resp.Text));
                    bool hasTitle = m.Title.Length > 0;
                    string cover;
                    bool newMap = false;
                    lock (sync)
                    {
                        if (hasTitle && m.MapKey != mapKey)
                        {
                            mapKey = m.MapKey;
                            coverUrl = m.SetId > 0
                                ? "https://assets.ppy.sh/beatmaps/" + m.SetId + "/covers/list@2x.jpg"
                                : Config.DefaultIcon;
                            newMap = true;
                        }
                        else if (!hasTitle)
                        {
                            mapKey = null;
                            coverUrl = Config.DefaultIcon;
                        }
                        cover = coverUrl;
                    }
                    if (newMap) StartCoverJob(m.MapKey, m.Background);

                    string details = hasTitle
                        ? Cut(F("{0} - {1} [{2}] ★ {3:F2}", m.Artist, m.Title, m.Version, m.Stars))
                        : "В главном меню";
                    string largeText = hasTitle
                        ? Cut(F("{0} [{1}] • ★ {2:F2}", m.Title, m.Version, m.Stars))
                        : "osu!lazer";
                    string state;
                    if (m.Playing)
                    {
                        string pp = m.CurrentPp < 10 ? F("{0:F1}", m.CurrentPp) : F("{0}", Math.Round(m.CurrentPp));
                        state = Cut(F("{0} • {1:F2}% • {2}x • {3}pp", m.Rank, m.Accuracy, m.Combo, pp));
                    }
                    else if (hasTitle) state = Cut(F("100.00% • SS: {0}pp", Math.Round(m.SsPp)));
                    else state = "osu!lazer";

                    string current = string.Join("\u0001", details, state, cover, largeText);
                    if (current != last)
                    {
                        try
                        {
                            rpc.SendActivity(details, state, cover, largeText, sessionStart);
                            last = current;
                            Log.Info("rpc: " + details + " | " + state);
                        }
                        catch (Exception e)
                        {
                            Log.Error("Discord: соединение потеряно (" + e.Message + "), переподключение");
                            rpc.Dispose();
                            rpc = ConnectDiscord();
                            if (rpc == null) return;
                        }
                    }
                }
                catch (Exception e)
                {
                    if (tosuConnected)
                    {
                        tosuConnected = false;
                        Log.Warn("tosu: ждём сервер (" + e.Message + ")");
                    }
                }
                stop.WaitOne(Config.UpdateInterval);
            }
        }
    }

    // Запускает tosu.exe без окна и перезапускает, если он упал.
    class TosuRunner
    {
        readonly ManualResetEvent stop;
        readonly object sync = new object();
        Process proc;

        public TosuRunner(ManualResetEvent stop) { this.stop = stop; }

        static string ExePath { get { return Path.Combine(Config.WorkDir, "tosu.exe"); } }

        static bool Alive()
        {
            try { return Http.Get(Config.TosuHttp + "/json", 1000).Status == 200; }
            catch (Exception) { return false; }
        }

        // Берём tosu.exe: из рабочей папки, из папки программы или с официального GitHub
        static void EnsureTosu()
        {
            if (File.Exists(ExePath)) return;
            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tosu.exe");
            if (File.Exists(local)) { File.Copy(local, ExePath); return; }

            Log.Info("Скачиваю tosu " + Config.TosuVersion);
            HttpResult info = Http.Get(Config.TosuRelease, 30000);
            if (info.Status != 200) throw new Exception("GitHub HTTP " + info.Status);

            string url = null, digest = null;
            foreach (object item in (object[])Json.Parse(info.Text)["assets"])
            {
                var asset = (Dictionary<string, object>)item;
                string name = Json.Str(asset, "name");
                if (name.StartsWith("tosu-windows", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    url = Json.Str(asset, "browser_download_url");
                    digest = Json.Str(asset, "digest");
                }
            }
            if (url == null) throw new Exception("в релизе нет архива для Windows");

            HttpResult zip = Http.Get(url, 300000);
            if (zip.Status != 200) throw new Exception("загрузка: HTTP " + zip.Status);
            using (SHA256 sha = SHA256.Create())
            {
                string actual = "sha256:" + BitConverter.ToString(sha.ComputeHash(zip.Content)).Replace("-", "").ToLowerInvariant();
                if (!string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("контрольная сумма tosu не совпала");
            }

            string temp = ExePath + ".tmp";
            using (ZipArchive archive = new ZipArchive(new MemoryStream(zip.Content)))
            {
                ZipArchiveEntry found = null;
                foreach (ZipArchiveEntry entry in archive.Entries)
                    if (entry.Name.Equals("tosu.exe", StringComparison.OrdinalIgnoreCase)) found = entry;
                if (found == null) throw new Exception("в архиве нет tosu.exe");
                found.ExtractToFile(temp, true);
            }
            File.Move(temp, ExePath);
            Log.Info("tosu скачан");
        }

        public void Loop()
        {
            while (!stop.WaitOne(0))
            {
                try
                {
                    if (proc != null && proc.HasExited)
                    {
                        Log.Warn("tosu завершился (код " + proc.ExitCode + "), перезапуск");
                        lock (sync) proc = null;
                    }
                    if (proc == null && !Alive())
                    {
                        EnsureTosu();
                        lock (sync)
                        {
                            if (stop.WaitOne(0)) break;
                            ProcessStartInfo psi = new ProcessStartInfo(ExePath);
                            psi.WorkingDirectory = Config.WorkDir;
                            psi.UseShellExecute = false;
                            psi.CreateNoWindow = true;
                            proc = Process.Start(psi);
                        }
                        Log.Info("tosu запущен, pid=" + proc.Id);
                    }
                }
                catch (Exception e) { Log.Error("Не удалось запустить tosu: " + e.Message); }
                stop.WaitOne(Config.RetryInterval * 2);
            }
        }

        public void Shutdown()
        {
            stop.Set();
            lock (sync)
            {
                try
                {
                    if (proc == null || proc.HasExited) return;
                    ProcessStartInfo psi = new ProcessStartInfo("taskkill", "/PID " + proc.Id + " /T /F");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    using (Process k = Process.Start(psi)) k.WaitForExit(10000);
                    Log.Info("tosu остановлен");
                }
                catch (Exception e) { Log.Error("Не удалось остановить tosu: " + e.Message); }
            }
        }
    }

    static class Program
    {
        // Распаковываем static и tosu.env в рабочую папку, чтобы tosu находил свои файлы
        static void PrepareWorkDir()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("assets.zip"))
            using (ZipArchive archive = new ZipArchive(s))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.Name.Length == 0) continue;
                    string target = Path.Combine(Config.WorkDir, entry.FullName.Replace('/', '\\'));
                    // пользовательские настройки tosu не перезаписываем
                    if (entry.FullName == "tosu.env" && File.Exists(target)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
        }

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(64, 64))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (Brush pink = new SolidBrush(Color.FromArgb(255, 102, 170)))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(pink, 2, 2, 60, 60);
                    g.FillEllipse(Brushes.White, 16, 16, 32, 32);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex mutex = new Mutex(false, @"Local\OsuRPC_tray_mutex", out created))
            {
                Directory.CreateDirectory(Config.WorkDir);
                AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs a)
                {
                    Log.Error("Необработанная ошибка: " + a.ExceptionObject);
                };
                if (!created) { Log.Info("Уже запущено, выходим"); return; }

                // TLS 1.2 для GitHub и Litterbox
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                ServicePointManager.Expect100Continue = false;

                Log.Info("Старт " + Config.AppName + " " + Config.Version);
                try { PrepareWorkDir(); }
                catch (Exception e) { Log.Error("Подготовка файлов не удалась: " + e.Message); }

                ManualResetEvent stop = new ManualResetEvent(false);
                TosuRunner runner = new TosuRunner(stop);
                Thread tosuThread = new Thread(runner.Loop);
                tosuThread.IsBackground = true;
                tosuThread.Start();
                Thread rpcThread = new Thread(new RpcWorker(stop).Run);
                rpcThread.IsBackground = true;
                rpcThread.Start();

                using (NotifyIcon icon = new NotifyIcon())
                {
                    ContextMenuStrip menu = new ContextMenuStrip();
                    menu.Items.Add("Выход", null, delegate
                    {
                        Log.Info("Выход из трея");
                        icon.Visible = false;
                        runner.Shutdown();
                        Application.Exit();
                    });
                    icon.Icon = MakeIcon();
                    icon.Text = "osu!lazer RPC";
                    icon.ContextMenuStrip = menu;
                    icon.Visible = true;
                    Application.Run();
                }
                runner.Shutdown();
            }
        }
    }
}
