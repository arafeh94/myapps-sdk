// My Apps SDK for Windows: one file, for any app on .NET Framework 4.8. Add it to the project; nothing else is needed.
// References: System.dll, System.Core.dll, System.Security.dll, System.Web.Extensions.dll. Works with the C# 5 compiler of Windows.
// How to use it: https://github.com/arafeh94/myapps-sdk    MIT licence
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace MyAppsSdk
{
    /// <summary>One thing that changed on another device. Text is null when it was deleted.</summary>
    public sealed class CloudChange
    {
        public string Id; public string Text; public DateTime ChangedAt;
        public bool Deleted { get { return Text == null; } }
    }

    public enum CloudStatus { SignedOut, Connecting, UpToDate, Offline, Full }

    /// <summary>What the server or Google answered when something was refused.</summary>
    public sealed class CloudException : Exception
    {
        public readonly string Code;
        public CloudException(string message, string code = null, Exception inner = null) : base(message, inner) { Code = code; }
    }

    public sealed class CloudOptions
    {
        /// <summary>The app's name in the store, such as com.arafeh.clipvault.</summary>
        public string Package;
        /// <summary>A folder of the app. The SDK keeps its key and the changes not sent yet there, encrypted for this Windows user.</summary>
        public string Folder;
        public string Server = "https://ocivm0.tail663633.ts.net:10000";
        public string GoogleClient = "106179346401-ubme1mokgu1ht0ffi5ob9ttlhtrhsfq7.apps.googleusercontent.com";
        public string DeviceName = Environment.MachineName;
        /// <summary>Opens the sign-in page. Only tests change this.</summary>
        public Action<string> OpenBrowser = delegate(string url) { using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { } };
        /// <summary>Tells this PC from the others. Only tests change this.</summary>
        public string Machine;
        public Action<Exception> Log = delegate { };
    }

    /// <summary>
    /// Sign in, save, delete, and hear what other devices changed. Save and Delete never wait for the internet: changes are kept on
    /// this PC until they are sent. Events come on a background thread.
    /// </summary>
    public sealed class Cloud : IDisposable
    {
        public const int MaxItemBytes = 512 * 1024;
        const int Batch = 200, BatchBytes = 2 * 1024 * 1024;
        static readonly Regex GoodId = new Regex(@"\A[A-Za-z0-9_.:-]{1,100}\z");
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        sealed class Waiting { public long At; public string Text; }

        readonly CloudOptions o; readonly object gate = new object(); readonly object files = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false); readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Dictionary<string, Waiting> outbox = new Dictionary<string, Waiting>();
        readonly List<HttpWebRequest> open = new List<HttpWebRequest>();
        string key, name, email, epoch; long last, newest, clock; bool fresh, asked, heard; int turn; Thread worker, listener; CloudStatus status;

        /// <summary>Other devices changed these. They count as received when this returns; if it throws, they come again.</summary>
        public event Action<IList<CloudChange>> Changed;
        /// <summary>
        /// The account has not seen this PC's data yet: after signing in, or when the app was removed from the account. Call Save for
        /// everything the app has, with the time each thing really changed, so that newer things from other devices win.
        /// </summary>
        public event Action SendEverything;
        /// <summary>This device was signed out, here or from another device. The app's own data stays.</summary>
        public event Action SignedOut;
        public event Action<CloudStatus> StatusChanged;

        public Cloud(CloudOptions options)
        {
            o = options; if (string.IsNullOrEmpty(o.Package) || string.IsNullOrEmpty(o.Folder)) throw new ArgumentException("Package and Folder are needed");
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; // programs built without a target version start with an older one
            ServicePointManager.FindServicePoint(new Uri(o.Server)).ConnectionLimit = 8;
            Directory.CreateDirectory(o.Folder); Load();
        }

        public bool IsSignedIn { get { lock (gate) return key != null; } }
        public string Name { get { lock (gate) return name; } }
        public string Email { get { lock (gate) return email; } }
        public CloudStatus Status { get { lock (gate) return status; } }
        /// <summary>How many changes were not sent yet.</summary>
        public int NotSent { get { lock (gate) return outbox.Count; } }

        /// <summary>Starts sending and listening. Attach the events first.</summary>
        public void Start()
        {
            lock (gate)
            {
                if (worker != null) return;
                worker = new Thread(Work) { IsBackground = true, Name = "My Apps sync" }; listener = new Thread(Listen) { IsBackground = true, Name = "My Apps listening" };
            }
            worker.Start(); listener.Start();
        }

        // ---------------------------------------------------------------- saving

        public void Save(string id, string text) { if (text == null) throw new ArgumentNullException("text"); Put(new[] { new CloudChange { Id = id, Text = text } }); }
        public void Delete(string id) { Put(new[] { new CloudChange { Id = id } }); }
        /// <summary>Many at once. ChangedAt may be left out, which means now.</summary>
        public void Save(IEnumerable<CloudChange> changes) { Put(changes.ToList()); }

        void Put(IList<CloudChange> changes)
        {
            foreach (var c in changes)
            {
                if (c.Id == null || !GoodId.IsMatch(c.Id)) throw new ArgumentException("An id has 1 to 100 letters, digits or _ . : -");
                if (c.Text != null && Encoding.UTF8.GetByteCount(c.Text) > MaxItemBytes) throw new ArgumentException("Too big to sync: " + c.Id);
            }
            lock (gate)
            {
                if (key == null || changes.Count == 0) return; // after signing in, SendEverything brings it all
                foreach (var c in changes)
                {
                    // Never older than what this PC already received, even when its clock is behind.
                    var at = c.ChangedAt == default(DateTime) ? newest = Math.Max(Now(), newest + 1) : Ms(c.ChangedAt); Waiting w;
                    if (outbox.TryGetValue(c.Id, out w) && w.At > at) continue;
                    outbox[c.Id] = new Waiting { At = at, Text = c.Text };
                }
                WriteOutbox();
            }
            wake.Set();
        }

        long Now() { return Ms(DateTime.UtcNow) + clock; }
        static long Ms(DateTime t) { return (long)(t.ToUniversalTime() - Epoch).TotalMilliseconds; }

        // ---------------------------------------------------------------- signing in and out

        /// <summary>Opens the browser at Google and waits until the person is back.</summary>
        public Task SignIn(CancellationToken cancel = default(CancellationToken))
        {
            return Task.Run(delegate
            {
                var verifier = Url64(Random(32)); var state = Url64(Random(16)); string challenge; using (var sha = SHA256.Create()) challenge = Url64(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
                var door = new TcpListener(IPAddress.Loopback, 0); door.Start(); string code, back;
                using (cancel.Register(door.Stop))
                    try
                    {
                        back = "http://127.0.0.1:" + ((IPEndPoint)door.LocalEndpoint).Port + "/";
                        o.OpenBrowser("https://accounts.google.com/o/oauth2/v2/auth?response_type=code&prompt=select_account&scope=" + Uri.EscapeDataString("openid email profile") + "&client_id=" + Uri.EscapeDataString(o.GoogleClient)
                            + "&redirect_uri=" + Uri.EscapeDataString(back) + "&code_challenge_method=S256&code_challenge=" + challenge + "&state=" + state);
                        code = WaitForCode(door, state, cancel);
                    }
                    finally { door.Stop(); }
                var answer = Ask("POST", "/v1/sign-in", new Dictionary<string, object> { { "app", o.Package }, { "code", code }, { "verifier", verifier }, { "redirectUri", back },
                    { "device", new Dictionary<string, object> { { "platform", "windows" }, { "name", o.DeviceName }, { "os", WindowsName() }, { "machine", o.Machine ?? MachineId() } } } }, null);
                cancel.ThrowIfCancellationRequested();
                lock (gate)
                {
                    key = (string)answer["key"]; name = (string)answer["name"]; email = (string)answer["email"];
                    epoch = null; last = 0; fresh = true; asked = false; heard = false; turn++; outbox.Clear(); WriteState(); WriteOutbox();
                }
                HangUp(); wake.Set();
            }, cancel);
        }

        static string WaitForCode(TcpListener door, string state, CancellationToken cancel)
        {
            var until = DateTime.UtcNow.AddMinutes(10);
            while (true)
            {
                if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
                if (DateTime.UtcNow > until) throw new CloudException("Signing in took too long. Try again.", "too-long");
                try
                {
                    if (!door.Pending()) { Thread.Sleep(50); continue; }
                    using (var c = door.AcceptTcpClient())
                    {
                        c.ReceiveTimeout = c.SendTimeout = 3000; var s = c.GetStream(); var line = FirstLine(s); // "GET /?code=..&state=.. HTTP/1.1"
                        var m = Regex.Match(line, @"\AGET /\?(\S*) HTTP/1\.[01]\z"); var q = new Dictionary<string, string>();
                        if (m.Success) foreach (var p in m.Groups[1].Value.Split('&')) { var i = p.IndexOf('='); if (i > 0) q[p.Substring(0, i)] = Uri.UnescapeDataString(p.Substring(i + 1).Replace('+', ' ')); }
                        string code, given, error; var ours = q.TryGetValue("state", out given) && given == state; // anything else on this PC can knock here too
                        q.TryGetValue("code", out code); q.TryGetValue("error", out error);
                        Reply(s, !ours ? "404 Not Found" : "200 OK", !ours ? "Nothing here." : code != null ? "You can close this tab and go back to the app." : "You did not sign in. You can close this tab.");
                        if (ours && code != null) return code;
                        if (ours) throw new CloudException("Signing in was cancelled.", "cancelled");
                    }
                }
                catch (IOException) { } // a browser that knocks and leaves
                catch (SocketException) { if (!cancel.IsCancellationRequested) Thread.Sleep(50); }
                catch (InvalidOperationException) { if (!cancel.IsCancellationRequested) throw; }
            }
        }
        /// <summary>Reads the whole request: closing with something unread would cut the browser off before it gets the answer.</summary>
        static string FirstLine(Stream s)
        {
            var b = new StringBuilder(); int c; while (b.Length < 32000 && (c = s.ReadByte()) >= 0) { b.Append((char)c); if (c == '\n' && b.Length > 3 && b.ToString(b.Length - 4, 4) == "\r\n\r\n") break; }
            var all = b.ToString(); var end = all.IndexOf('\r'); return end < 0 ? "" : all.Substring(0, end);
        }
        static void Reply(Stream s, string status, string text)
        {
            var page = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><meta name=color-scheme content='light dark'><title>My Apps</title><body style='font:18px Segoe UI,sans-serif;display:grid;place-items:center;height:90vh'>" + text);
            var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\ncontent-type: text/html; charset=utf-8\r\ncontent-security-policy: default-src 'none'; style-src 'unsafe-inline'\r\ncontent-length: " + page.Length + "\r\nconnection: close\r\n\r\n");
            s.Write(head, 0, head.Length); s.Write(page, 0, page.Length); s.Flush();
        }

        /// <summary>Signs this app out here. When the server can't be reached the key is still forgotten on this PC.</summary>
        public Task SignOut()
        {
            string k; lock (gate) k = key;
            return Task.Run(delegate
            {
                if (k == null) return;
                try { Ask("POST", "/v1/sign-out", new Dictionary<string, object>(), k); } catch (Exception e) { if (!Expected(e)) throw; o.Log(e); }
                Forget(k);
            });
        }

        void Forget(string old)
        {
            lock (gate) { if (key == null || key != old) return; key = name = email = epoch = null; last = 0; turn++; outbox.Clear(); WriteState(); WriteOutbox(); }
            HangUp(); Say(CloudStatus.SignedOut); var f = SignedOut; if (f != null) Safely(delegate { f(); });
        }

        // ---------------------------------------------------------------- sending and receiving

        void Work()
        {
            var wait = 0; var random = new Random();
            while (true)
            {
                if (WaitHandle.WaitAny(new WaitHandle[] { stop, wake }, wait == 0 ? 10 * 60000 : wait) == 0) return;
                string k; int t; lock (gate) { k = key; t = turn; }
                if (k == null) { Say(CloudStatus.SignedOut); wait = 0; continue; }
                if (Status != CloudStatus.UpToDate) Say(CloudStatus.Connecting);
                try
                {
                    if (stop.WaitOne(200)) return; // things often change together
                    bool everything; lock (gate) everything = t == turn && fresh && !asked;
                    if (everything) { var f = SendEverything; if (f != null) f(); lock (gate) if (t == turn) asked = true; }
                    var full = false; try { while (Send(k, t)) { } } catch (CloudException e) { if (e.Code != "full") throw; full = true; }
                    while (Receive(k, t)) { }
                    lock (gate) if (t != turn) { wake.Set(); wait = 0; continue; }
                    Say(full ? CloudStatus.Full : CloudStatus.UpToDate); wait = full ? 5 * 60000 : 0;
                }
                catch (Exception e)
                {
                    if (stop.WaitOne(0)) return;
                    var c = e as CloudException; o.Log(e);
                    if (c != null && c.Code == "signed-out") { Forget(k); wait = 0; continue; }
                    Say(CloudStatus.Offline); wait = Math.Min(5 * 60000, Math.Max(1000, wait * 2)) + random.Next(500);
                }
            }
        }

        /// <summary>Sends one batch. True when there may be more.</summary>
        bool Send(string k, int t)
        {
            var batch = new List<KeyValuePair<string, Waiting>>(); string e;
            lock (gate)
            {
                if (t != turn || outbox.Count == 0) return false; e = epoch; var size = 0;
                foreach (var p in outbox.OrderBy(p => p.Value.At)) { size += 100 + (p.Value.Text ?? "").Length * 2; if (batch.Count > 0 && (batch.Count == Batch || size > BatchBytes)) break; batch.Add(p); }
            }
            var body = new Dictionary<string, object> { { "changes", batch.Select(p => new Dictionary<string, object> { { "id", p.Key }, { "at", p.Value.At }, { "data", p.Value.Text } }).ToArray() } }; if (e != null) body["epoch"] = e;
            var answer = Ask("POST", "/v1/sync", body, k);
            lock (gate)
            {
                if (t != turn) return false;
                if (answer.ContainsKey("reset")) { StartAgain(); return false; }
                foreach (var p in batch) { Waiting now; if (outbox.TryGetValue(p.Key, out now) && now == p.Value) outbox.Remove(p.Key); } // one changed again meanwhile stays
                if (epoch == null) epoch = (string)answer["epoch"];
                WriteState(); WriteOutbox(); return outbox.Count > 0;
            }
        }

        /// <summary>Gets one page of what is new. True when there is more.</summary>
        bool Receive(string k, int t)
        {
            string e; long after; bool all; lock (gate) { if (t != turn || (fresh && !asked)) return false; e = epoch; after = last; all = fresh; }
            var answer = Ask("GET", "/v1/sync?after=" + after.ToString(CultureInfo.InvariantCulture) + (e == null ? "" : "&epoch=" + e), null, k);
            if (answer.ContainsKey("reset")) { lock (gate) if (t == turn) StartAgain(); return false; }
            var list = new List<CloudChange>(); long top = 0;
            lock (gate)
                foreach (Dictionary<string, object> c in (IEnumerable)answer["changes"])
                {
                    var at = Convert.ToInt64(c["at"], CultureInfo.InvariantCulture); top = Math.Max(top, at); Waiting w; var id = (string)c["id"];
                    if ((bool)c["mine"] && !all) continue;                      // this PC sent it
                    if (outbox.TryGetValue(id, out w) && w.At >= at) continue; // changed here since; that one is on its way
                    list.Add(new CloudChange { Id = id, Text = (string)c["data"], ChangedAt = Epoch.AddMilliseconds(at) });
                }
            var f = Changed; if (list.Count > 0 && f != null) f(list);
            lock (gate)
            {
                if (t != turn) return false;
                var more = (bool)answer["more"]; epoch = (string)answer["epoch"]; last = Convert.ToInt64(answer["last"], CultureInfo.InvariantCulture); newest = Math.Max(newest, top); if (!more) fresh = false;
                WriteState(); return more;
            }
        }

        /// <summary>The app was removed from the account and added again, so the numbers this PC knows mean nothing now.</summary>
        void StartAgain() { epoch = null; last = 0; fresh = true; asked = false; WriteState(); wake.Set(); }

        /// <summary>One open connection on which the server says "something changed". Whatever is missed while it is away is asked for when it is back.</summary>
        void Listen()
        {
            var wait = 1000; var random = new Random(Environment.TickCount ^ 77);
            while (true)
            {
                string k; lock (gate) k = key;
                if (k == null) { if (stop.WaitOne(500)) return; continue; }
                HttpWebRequest r = null;
                try
                {
                    r = Request("GET", "/v1/listen", k); r.ReadWriteTimeout = 70000; // the server says something every 25 seconds
                    using (var a = (HttpWebResponse)r.GetResponse()) using (var s = new StreamReader(a.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while ((line = s.ReadLine()) != null)
                        {
                            if (line == "event: ready" || line == "event: changed" || line == "event: signed-out") { wait = 1000; wake.Set(); }
                        }
                    }
                }
                catch (Exception e) { if (!Expected(e)) o.Log(e); }
                finally { Done(r); }
                if (stop.WaitOne(wait + random.Next(500))) return; wait = Math.Min(5 * 60000, wait * 2);
                lock (gate) if (key == k && status == CloudStatus.UpToDate) { status = CloudStatus.Connecting; heard = true; }
                if (heard) { heard = false; wake.Set(); }
            }
        }

        // ---------------------------------------------------------------- talking to the server

        HttpWebRequest Request(string method, string path, string k)
        {
            var r = (HttpWebRequest)WebRequest.Create(o.Server + path); r.Method = method; r.Timeout = 30000; r.ReadWriteTimeout = 30000; r.AllowAutoRedirect = false; r.UserAgent = "MyAppsSdk/1 (" + o.Package + ")";
            if (k != null) r.Headers["Authorization"] = "Bearer " + k;
            lock (open) { if (stop.WaitOne(0)) throw new OperationCanceledException(); open.Add(r); } return r;
        }
        void Done(HttpWebRequest r) { if (r == null) return; lock (open) open.Remove(r); r.Abort(); }
        void HangUp() { lock (open) foreach (var r in open.ToArray()) r.Abort(); }

        static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 }; }

        Dictionary<string, object> Ask(string method, string path, object body, string k)
        {
            var r = Request(method, path, k);
            try
            {
                if (body != null) { var b = Encoding.UTF8.GetBytes(Json().Serialize(body)); r.ContentType = "application/json"; r.ContentLength = b.Length; using (var s = r.GetRequestStream()) s.Write(b, 0, b.Length); }
                using (var a = (HttpWebResponse)r.GetResponse())
                {
                    DateTime there; if (DateTime.TryParseExact(a.Headers["Date"], "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out there))
                        lock (gate) { var off = (long)(there - DateTime.UtcNow).TotalMilliseconds; clock = Math.Abs(off) < 5000 ? 0 : off; }
                    return Read(a);
                }
            }
            catch (WebException e)
            {
                var a = e.Response as HttpWebResponse; if (a == null) throw new CloudException("Can't reach My Apps.", "offline", e);
                using (a)
                {
                    Dictionary<string, object> said = null; try { said = Read(a); } catch (Exception x) { if (!(x is ArgumentException || x is IOException || x is InvalidOperationException)) throw; }
                    object text = null, code = null; if (said != null) { said.TryGetValue("error", out text); said.TryGetValue("code", out code); }
                    throw new CloudException(text as string ?? "My Apps answered " + (int)a.StatusCode, code as string, e);
                }
            }
            catch (IOException e) { throw new CloudException("Can't reach My Apps.", "offline", e); }
            finally { Done(r); }
        }
        static Dictionary<string, object> Read(HttpWebResponse a) { using (var s = new StreamReader(a.GetResponseStream(), Encoding.UTF8)) return Json().Deserialize<Dictionary<string, object>>(s.ReadToEnd()); }
        static bool Expected(Exception e) { return e is CloudException || e is WebException || e is IOException || e is OperationCanceledException || e is ObjectDisposedException; }

        void Say(CloudStatus s) { lock (gate) { if (status == s) return; status = s; } var f = StatusChanged; if (f != null) Safely(delegate { f(s); }); }
        void Safely(Action a) { try { a(); } catch (Exception e) { o.Log(e); } }

        // ---------------------------------------------------------------- what stays on this PC

        string StateFile { get { return Path.Combine(o.Folder, "cloud.dat"); } }
        string OutboxFile { get { return Path.Combine(o.Folder, "cloud-waiting.dat"); } }

        void Load()
        {
            var s = ReadFile(StateFile); if (s == null || !s.ContainsKey("key")) return;
            key = s["key"] as string; name = s["name"] as string; email = s["email"] as string; epoch = s["epoch"] as string;
            last = Convert.ToInt64(s["last"], CultureInfo.InvariantCulture); newest = Convert.ToInt64(s["newest"], CultureInfo.InvariantCulture); fresh = (bool)s["fresh"]; status = key == null ? CloudStatus.SignedOut : CloudStatus.Connecting;
            var w = key == null ? null : ReadFile(OutboxFile);
            if (w != null) foreach (var p in w) { var v = (Dictionary<string, object>)p.Value; outbox[p.Key] = new Waiting { At = Convert.ToInt64(v["at"], CultureInfo.InvariantCulture), Text = v["text"] as string }; }
            wake.Set();
        }
        void WriteState() { WriteFile(StateFile, new Dictionary<string, object> { { "key", key }, { "name", name }, { "email", email }, { "epoch", epoch }, { "last", last }, { "newest", newest }, { "fresh", fresh } }); }
        void WriteOutbox() { if (outbox.Count == 0) File.Delete(OutboxFile); else WriteFile(OutboxFile, outbox.ToDictionary(p => p.Key, p => (object)new Dictionary<string, object> { { "at", p.Value.At }, { "text", p.Value.Text } })); }

        void WriteFile(string file, Dictionary<string, object> what)
        {
            var b = ProtectedData.Protect(Encoding.UTF8.GetBytes(Json().Serialize(what)), null, DataProtectionScope.CurrentUser);
            lock (files) { File.WriteAllBytes(file + ".new", b); if (File.Exists(file)) File.Replace(file + ".new", file, null); else File.Move(file + ".new", file); }
        }
        Dictionary<string, object> ReadFile(string file)
        {
            try { return File.Exists(file) ? Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser))) : null; }
            catch (Exception e) { if (!(e is CryptographicException || e is ArgumentException || e is IOException || e is InvalidOperationException)) throw; o.Log(e); return null; } // damaged, or from another PC: sign in again
        }

        static string MachineId()
        {
            using (var h = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)) using (var k = h.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography")) using (var me = WindowsIdentity.GetCurrent()) using (var sha = SHA256.Create())
                return Url64(sha.ComputeHash(Encoding.UTF8.GetBytes("myapps|" + (k == null ? Environment.MachineName : k.GetValue("MachineGuid")) + "|" + me.User)));
        }
        static string WindowsName()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) { int build; return int.TryParse(k == null ? "" : k.GetValue("CurrentBuildNumber") as string, out build) && build < 22000 ? "Windows 10" : "Windows 11"; }
        }
        static byte[] Random(int n) { var b = new byte[n]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return b; }
        static string Url64(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        public void Dispose()
        {
            if (stop.WaitOne(0)) return; stop.Set(); HangUp();
            foreach (var t in new[] { worker, listener }) if (t != null && t != Thread.CurrentThread) t.Join(3000);
        }
    }
}
