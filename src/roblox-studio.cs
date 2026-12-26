// roblox-studio: Discord Rich Presence do Roblox Studio no Windows.
// https://github.com/victorcarmo2003/roblox-studio-presence
// Port do studio-presence do repo roblox-linux (victorcarmo2003/roblox-linux).
// SPDX-License-Identifier: LGPL-2.1-or-later
//
// Compilado duas vezes a partir deste arquivo:
//   roblox-studio.exe           comando de terminal                         -> csc /target:exe
//   roblox-studio-presence.exe  vigia em segundo plano, sem janela          -> csc /target:winexe /define:DAEMON
//
// Mostra no Discord o app "ROBLOX" com "Roblox Studio" na primeira linha, o place aberto
// na segunda, o tempo no place e o icone do jogo publicado como icone pequeno.
// privacy on: so "Roblox Studio" e o tempo. O vigia rele a configuracao a cada 5 s,
// entao "roblox-studio privacy on" vale na hora, com o Studio aberto.
//
// Configuracao em %USERPROFILE%\.config\roblox-studio\studio-presence.conf (chave=valor):
//   client_id=<Application ID de um app proprio no Discord>  (padrao: app ROBLOX do Discord)
//   large_image=<chave do asset ou URL https>                (padrao: icone do Roblox Studio)
//   enabled=yes|no
//   privacy=on|off
//   private_places=<placeIds separados por virgula, sempre mostrados como privacy on>
//   autoupdate=on|off                                        (padrao: on; off: so avisa)
//
// Atualizacao: baixa este arquivo da main, compila os dois alvos com o csc do Windows e
// troca os arquivos na pasta do exe (os antigos viram .old ate a troca dar certo).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Roblox Studio Presence")] // nome do app na notificacao

static class RobloxStudio
{
    const string Version = "1.1.0";
    const string CliName = "roblox-studio";
    const string DaemonName = "roblox-studio-presence";
    const string SourceUrl = "https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/src/roblox-studio.cs";
    const string WatcherMutex = @"Local\RobloxStudioPresence";
    const string UpdateMutex = @"Local\RobloxStudioPresence.update";
    const string ReadyEvent = @"Local\RobloxStudioPresence.ready";
    static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(30);
    static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    const string Reinstall = "irm https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/install.ps1 | iex";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "RobloxStudioPresence";
    const string RobloxApp = "363445589247131668"; // o app "ROBLOX" do Discord
    const string StudioIcon = "https://upload.wikimedia.org/wikipedia/commons/thumb/e/ee/"
        + "Roblox_Studio_icon_2025.svg/500px-Roblox_Studio_icon_2025.svg.png";

    static string Dir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
    static readonly string ConfDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".config\roblox-studio");
    static readonly string Conf = Path.Combine(ConfDir, "studio-presence.conf");
    static readonly string NowFile = Path.Combine(ConfDir, "presence-now.txt"); // o que o vigia esta mostrando
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    // ---------- configuracao ----------
    static Dictionary<string, string> Config()
    {
        var c = new Dictionary<string, string>();
        try
        {
            foreach (var raw in File.ReadAllLines(Conf))
            {
                var l = raw.Trim();
                if (l.Length == 0 || l.StartsWith("#") || !l.Contains("=")) continue;
                int i = l.IndexOf('=');
                c[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
            }
        }
        catch { }
        if (!c.ContainsKey("client_id") || c["client_id"] == "") c["client_id"] = RobloxApp;
        return c;
    }

    static string Get(Dictionary<string, string> c, string k, string def)
    {
        string v;
        return c.TryGetValue(k, out v) && v != "" ? v : def;
    }

    static void WriteConfig(Dictionary<string, string> change)
    {
        var lines = new List<string>();
        try { lines.AddRange(File.ReadAllLines(Conf)); } catch { }
        var left = new Dictionary<string, string>(change);
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (!l.Contains("=") || l.TrimStart().StartsWith("#")) continue;
            var k = l.Substring(0, l.IndexOf('=')).Trim();
            if (left.ContainsKey(k)) { lines[i] = k + "=" + left[k]; left.Remove(k); }
        }
        foreach (var kv in left) lines.Add(kv.Key + "=" + kv.Value);
        Directory.CreateDirectory(ConfDir);
        File.WriteAllText(Conf, string.Join("\n", lines) + "\n");
    }

    static bool Privacy(Dictionary<string, string> c) { var p = Get(c, "privacy", "off"); return p == "on" || p == "minimal"; }
    static bool Enabled(Dictionary<string, string> c) { return Get(c, "enabled", "yes") != "no"; }
    static bool AutoUpdate(Dictionary<string, string> c) { return Get(c, "autoupdate", "on") != "off"; }

    static List<string> PrivatePlaces(Dictionary<string, string> c)
    {
        var l = new List<string>();
        foreach (var p in Get(c, "private_places", "").Replace(" ", "").Split(','))
            if (p != "") l.Add(p);
        return l;
    }

    static string Mode(Dictionary<string, string> c, string name, string placeId)
    {
        if (!Enabled(c)) return "off";
        if (Privacy(c)) return "minimal";
        var hidden = PrivatePlaces(c);
        // com places escondidos e id desconhecido nao da pra saber se este e um deles: esconde
        if (name != null && hidden.Count > 0 && (placeId == null || hidden.Contains(placeId))) return "minimal";
        return "full";
    }

    // ---------- Discord (IPC por named pipe \\.\pipe\discord-ipc-N) ----------
    class Discord
    {
        public string ClientId;
        NamedPipeClientStream _p;
        public bool Connected { get { return _p != null && _p.IsConnected; } }

        public Discord(string id) { ClientId = id; }

        public bool Connect()
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut);
                    p.Connect(1000);
                    _p = p;
                    Send(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", ClientId } });
                    Read(); // READY (ou erro, que fecha)
                    return true;
                }
                catch { Close(); }
            }
            return false;
        }

        void Send(int op, object data)
        {
            var body = Encoding.UTF8.GetBytes(Json.Serialize(data));
            var buf = new byte[8 + body.Length];
            BitConverter.GetBytes(op).CopyTo(buf, 0);
            BitConverter.GetBytes(body.Length).CopyTo(buf, 4);
            body.CopyTo(buf, 8);
            _p.Write(buf, 0, buf.Length);
            _p.Flush();
        }

        byte[] Exact(int n)
        {
            var b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = _p.Read(b, got, n - got);
                if (r <= 0) throw new IOException("conexao fechada");
                got += r;
            }
            return b;
        }

        void Read()
        {
            var head = Exact(8);
            int op = BitConverter.ToInt32(head, 0), n = BitConverter.ToInt32(head, 4);
            var body = Encoding.UTF8.GetString(Exact(n));
            if (op == 2) throw new IOException("fechado pelo Discord: " + body);
        }

        public void Activity(object act)
        {
            Send(1, new Dictionary<string, object> {
                { "cmd", "SET_ACTIVITY" },
                { "args", new Dictionary<string, object> { { "pid", Process.GetCurrentProcess().Id }, { "activity", act } } },
                { "nonce", Guid.NewGuid().ToString() } });
            Read();
        }

        public void Close()
        {
            if (_p != null) { try { _p.Dispose(); } catch { } }
            _p = null;
        }
    }

    // ---------- Studio ----------
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    // Titulo da janela do Studio mais recente (EnumWindows vai do topo pro fundo), ou null;
    // owner recebe o PID do processo dono dela (0 sem janela).
    static string StudioWindow(out uint owner)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("RobloxStudioBeta")) { pids.Add((uint)p.Id); p.Dispose(); }
        if (pids.Count == 0) { owner = 0; return null; }
        string found = null;
        uint foundPid = 0;
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (!pids.Contains(pid)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, 512);
            var t = sb.ToString();
            if (t.EndsWith("Roblox Studio")) { found = t; foundPid = pid; return false; }
            return true;
        }, IntPtr.Zero);
        owner = foundPid;
        return found;
    }

    static string PlaceName(string title)
    {
        var m = Regex.Match(title, @"^(.*) - Roblox Studio$");
        if (!m.Success) return null;
        var n = Regex.Replace(m.Groups[1].Value.Trim(), @"^\[(.*)\]$", "$1"); // "[Nome]": place do cloud
        return n == "" ? null : n;
    }

    class LogState { public long Pos; public string Id; }
    static readonly Dictionary<string, LogState> _logs = new Dictionary<string, LogState>();

    // o ultimo evento vale: abrir ou fechar um place apaga o id. Ancorado no canal do log
    // para um print() do jogo nao passar por linha do Studio.
    static readonly Regex PlaceEvent = new Regex(@"^[^ ]+ \[FLog::(?:PlaceManager\] Start to open place"
        + @"|ModerationController\] ModerationController onPlaceDocumentClosed"
        + @"|StudioPublishStatusLabel\] (?:publish-status|Publish succeeded) for placeId (?<id>\d+)"
        + @"|CloseDataModel\] Setting place ID (?<id>\d+))");

    // placeId atual segundo um log do Studio; le so o que foi escrito desde a ultima vez.
    static string LogPlaceId(string path)
    {
        LogState s;
        if (!_logs.TryGetValue(path, out s)) _logs[path] = s = new LogState();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < s.Pos) { s.Pos = 0; s.Id = null; } // truncado: le de novo
            var buf = new byte[1 << 20];
            while (s.Pos < fs.Length)
            {
                fs.Position = s.Pos;
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                if (n == 0) break;
                int end = Array.LastIndexOf(buf, (byte)'\n', n - 1) + 1;
                if (end == 0) { if (n < buf.Length) break; end = n; } // linha pela metade: fica pra depois
                foreach (var line in Encoding.UTF8.GetString(buf, 0, end).Split('\n'))
                {
                    var m = PlaceEvent.Match(line);
                    if (!m.Success) continue;
                    var v = m.Groups["id"].Value;
                    s.Id = v == "" || v == "0" ? null : v;
                }
                s.Pos += end;
            }
        }
        return s.Id;
    }

    // placeId do Studio `pid`. Com varios Studios abertos o log mais recente pode ser de
    // outro, entao o log e achado pela hora de inicio do processo, que esta no nome dele.
    static string PlaceId(uint pid)
    {
        try
        {
            DateTime start;
            using (var p = Process.GetProcessById((int)pid)) start = p.StartTime.ToUniversalTime();
            var dir = new DirectoryInfo(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Roblox\logs"));
            string found = null;
            foreach (var f in dir.GetFiles("*_Studio_*_last.log"))
            {
                var m = Regex.Match(f.Name, @"_(\d{8}T\d{6}Z)_Studio_");
                DateTime t;
                if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out t)
                    || Math.Abs((t - start).TotalSeconds) > 3) continue;
                var id = LogPlaceId(f.FullName);
                if (id == null || (found != null && id != found)) return null; // na duvida, desconhecido
                found = id;
            }
            return found;
        }
        catch { return null; }
    }

    class Icon { public string Url; public DateTime Expires; }
    static readonly Dictionary<string, Icon> _icons = new Dictionary<string, Icon>();

    static string PlaceIcon(string placeId)
    {
        Icon i;
        if (!_icons.TryGetValue(placeId, out i)) _icons[placeId] = i = new Icon();
        if (DateTime.UtcNow < i.Expires) return i.Url;
        string url = null;
        try
        {
            using (var w = new WebClient())
            {
                w.Headers["User-Agent"] = "studio-presence";
                w.Encoding = Encoding.UTF8;
                var s = w.DownloadString("https://thumbnails.roblox.com/v1/places/gameicons?placeIds=" + placeId
                    + "&size=512x512&format=Png&isCircular=false");
                var d = Json.Deserialize<Dictionary<string, object>>(s);
                var arr = d.ContainsKey("data") ? d["data"] as System.Collections.ArrayList : null;
                if (arr != null && arr.Count > 0)
                {
                    var e = (Dictionary<string, object>)arr[0];
                    if ((e["state"] as string) == "Completed") url = e["imageUrl"] as string;
                }
            }
        }
        catch { i.Expires = DateTime.UtcNow.AddMinutes(1); return i.Url; } // sem rede: tenta de novo depois
        i.Url = url;
        // icone enviado ("/noFilter") muda pouco; sem icone ou placeholder cinza, confere logo
        i.Expires = DateTime.UtcNow.AddMinutes(url != null && url.EndsWith("/noFilter") ? 60 : 5);
        return url;
    }

    // ---------- atualizacao ----------
    static string DaemonExe { get { return Path.Combine(Dir, DaemonName + ".exe"); } }
    static string Stage { get { return Path.Combine(Dir, "update"); } }
    static string FailedFile { get { return Path.Combine(Dir, "update-failed.txt"); } } // versao e erro

    // o que a atualizacao troca; o vigia por ultimo
    static string[] Targets() { return new[] { Path.Combine(Dir, CliName + ".cs"), Path.Combine(Dir, CliName + ".exe"), DaemonExe }; }

    class Release { public System.Version V; public string Name; public byte[] Source; }

    static bool Newer(Release r) { return r.V > new System.Version(Version); }

    static string FirstLine(string path)
    {
        try { using (var r = new StreamReader(path)) return r.ReadLine(); }
        catch { return null; }
    }

    static bool Acquire(Mutex m, int ms)
    {
        try { return m.WaitOne(ms); }
        catch (AbandonedMutexException) { return true; } // o dono morreu: agora e nosso
    }

    // baixa o codigo da main uma vez so: os bytes conferidos aqui sao os compilados depois
    static Release Fetch()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        var url = new Uri(SourceUrl);
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "studio-presence";
        req.Timeout = req.ReadWriteTimeout = 15000;
        var clock = Stopwatch.StartNew();
        var data = new MemoryStream();
        using (var res = (HttpWebResponse)req.GetResponse())
        {
            if (res.ResponseUri.Scheme != url.Scheme) { req.Abort(); throw new IOException("redirecionado para " + res.ResponseUri.Scheme); }
            using (var s = res.GetResponseStream())
            {
                var buf = new byte[16384];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    data.Write(buf, 0, n);
                    if (data.Length > 1024 * 1024 || clock.Elapsed.TotalSeconds > 60)
                    {
                        req.Abort();
                        throw new IOException("download grande ou demorado demais");
                    }
                }
            }
        }
        if (data.Length < 5 * 1024) throw new IOException("download incompleto");
        var bytes = data.ToArray();
        var m = Regex.Match(Encoding.UTF8.GetString(bytes), @"^\s*const string Version = ""(\d+\.\d+\.\d+)"";", RegexOptions.Multiline);
        if (!m.Success) throw new IOException("o arquivo baixado nao tem a versao");
        return new Release { Name = m.Groups[1].Value, V = new System.Version(m.Groups[1].Value), Source = bytes };
    }

    // roda sem janela e devolve a saida
    static string Run(string exe, string args, out int code)
    {
        var si = new ProcessStartInfo(exe, args);
        si.UseShellExecute = false;
        si.CreateNoWindow = true;
        si.RedirectStandardOutput = si.RedirectStandardError = true;
        var o = new StringBuilder();
        DataReceivedEventHandler add = (s, e) => { if (e.Data != null) lock (o) o.AppendLine(e.Data); };
        using (var p = new Process())
        {
            p.StartInfo = si;
            p.OutputDataReceived += add;
            p.ErrorDataReceived += add;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(60000)) { p.Kill(); throw new IOException(Path.GetFileName(exe) + " nao terminou"); }
            p.WaitForExit(); // o resto da saida
            code = p.ExitCode;
        }
        lock (o) return o.ToString().Trim();
    }

    static void Compile(string flags, string name, string src)
    {
        int code;
        var o = Run(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe"), "/nologo " + flags
            + " /r:System.Web.Extensions.dll \"/out:" + Path.Combine(Stage, name + ".exe") + "\" \"" + src + "\"", out code);
        if (code != 0) throw new IOException("falhou ao compilar " + name + ".exe\r\n" + o);
    }

    // compila em update\ e confere que o comando novo roda e diz a versao esperada
    static void Build(Release r)
    {
        if (Directory.Exists(Stage)) Directory.Delete(Stage, true);
        Directory.CreateDirectory(Stage);
        var src = Path.Combine(Stage, CliName + ".cs");
        File.WriteAllBytes(src, r.Source);
        Compile("/target:exe", CliName, src);
        Compile("/target:winexe /define:DAEMON", DaemonName, src);
        int code;
        var o = Run(Path.Combine(Stage, CliName + ".exe"), "--version", out code);
        if (code != 0 || o != CliName + " " + r.Name) throw new IOException("a versao compilada nao respondeu como esperado: " + o);
    }

    static void Move(string from, string to, List<string[]> done)
    {
        File.Move(from, to);
        done.Add(new[] { from, to });
    }

    static void Undo(List<string[]> done)
    {
        for (int i = done.Count - 1; i >= 0; i--)
            try { File.Move(done[i][1], done[i][0]); } catch { }
        done.Clear();
    }

    // um exe rodando pode ser renomeado: o atual vira .old e o novo entra no lugar
    static List<string[]> Swap()
    {
        foreach (var t in Targets()) File.Delete(t + ".old"); // preso: para aqui, sem mudar nada
        var done = new List<string[]>();
        try
        {
            foreach (var t in Targets())
            {
                if (File.Exists(t)) Move(t, t + ".old", done);
                Move(Path.Combine(Stage, Path.GetFileName(t)), t, done);
            }
        }
        catch { Undo(done); throw; }
        return done;
    }

    static void Cleanup()
    {
        // o .old so sai se o arquivo esta no lugar; o do exe que ainda roda fica pra proxima
        foreach (var t in Targets()) try { if (File.Exists(t)) File.Delete(t + ".old"); } catch { }
        try { if (Directory.Exists(Stage)) Directory.Delete(Stage, true); } catch { }
    }

    // sobras de uma atualizacao (ou uma troca pela metade); nunca no meio de uma
    static void Repair()
    {
        try
        {
            var ts = Targets();
            if (!Directory.Exists(Stage) && !Array.Exists(ts, t => File.Exists(t + ".old"))) return;
            using (var m = new Mutex(false, UpdateMutex))
            {
                if (!Acquire(m, 0)) return;
                try
                {
                    foreach (var t in ts) try { if (!File.Exists(t) && File.Exists(t + ".old")) File.Move(t + ".old", t); } catch { }
                    Cleanup();
                }
                finally { m.ReleaseMutex(); }
            }
        }
        catch { }
    }

    static Process StartDaemon(string args)
    {
        var si = new ProcessStartInfo(DaemonExe, args);
        si.UseShellExecute = true;
        si.WorkingDirectory = Dir;
        return Process.Start(si);
    }

    // liga o vigia novo e espera ele avisar que esta de pe; senao mata
    static bool StartAndWaitReady()
    {
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent))
        {
            ready.Reset();
            Process p = null;
            try
            {
                p = StartDaemon("--updated");
                for (int i = 0; i < 100; i++) // ate 20 s
                {
                    if (ready.WaitOne(200)) return true;
                    if (p.HasExited) break;
                }
            }
            catch { }
            if (p != null) { try { p.Kill(); p.WaitForExit(5000); } catch { } }
            return false;
        }
    }

#if DAEMON
    static void Main(string[] args)
    {
        Repair();
        bool updated = args.Length > 0 && args[0] == "--updated";
        using (var mutex = new Mutex(false, WatcherMutex))
        {
            // depois de atualizar, o vigia antigo acabou de soltar o mutex: espera um pouco
            if (!Acquire(mutex, updated ? 5000 : 0)) return;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Config();
            if (updated)
            {
                try { using (var e = EventWaitHandle.OpenExisting(ReadyEvent)) e.Set(); } catch { }
                Toast("Atualizado para a versao " + Version + ".");
            }
            Loop(mutex);
        }
        if (_toast != null) _toast.Join(15000); // so chega aqui depois de atualizar
    }

    static Thread _toast;

    static void Toast(string text)
    {
        try
        {
            var t = new Thread(() =>
            {
                System.Windows.Forms.NotifyIcon n = null;
                try
                {
                    n = new System.Windows.Forms.NotifyIcon();
                    n.Icon = System.Drawing.SystemIcons.Information;
                    n.Visible = true;
                    n.ShowBalloonTip(10000, "Roblox Studio Presence", text, System.Windows.Forms.ToolTipIcon.Info);
                    using (var timer = new System.Windows.Forms.Timer())
                    {
                        timer.Interval = 10000;
                        timer.Tick += (s, e) => System.Windows.Forms.Application.ExitThread();
                        timer.Start();
                        System.Windows.Forms.Application.Run();
                    }
                }
                catch { }
                finally { if (n != null) { try { n.Visible = false; n.Dispose(); } catch { } } }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            _toast = t;
        }
        catch { }
    }

    static volatile Release _checked; // resultado da thread; V == null: a checagem falhou
    static DateTime _nextCheck = DateTime.UtcNow + FirstCheck;

    // true: o vigia novo assumiu, este deve sair
    static bool UpdateTick(Mutex watcher, Discord d, ref string last)
    {
        try
        {
            if (DateTime.UtcNow >= _nextCheck)
            {
                _nextCheck = DateTime.MaxValue; // uma checagem de cada vez
                var t = new Thread(() => { try { _checked = Fetch(); } catch { _checked = new Release(); } });
                t.IsBackground = true;
                t.Start();
            }
            var r = _checked;
            if (r == null) return false;
            _checked = null;
            _nextCheck = DateTime.UtcNow + (r.V == null ? TimeSpan.FromHours(1) : CheckEvery);
            if (r.V == null || !Newer(r)) return false;

            if (!AutoUpdate(Config()))
            {
                var notified = Path.Combine(Dir, "update-notified.txt");
                if (FirstLine(notified) != r.Name)
                {
                    Toast("Versao " + r.Name + " disponivel. Rode: roblox-studio update");
                    File.WriteAllText(notified, r.Name);
                }
                return false;
            }
            if (FirstLine(FailedFile) == r.Name) return false; // ja falhou: so na mao

            using (var m = new Mutex(false, UpdateMutex))
            {
                if (!Acquire(m, 0)) { _nextCheck = DateTime.UtcNow.AddHours(1); return false; }
                List<string[]> done = null;
                bool released = false;
                try
                {
                    Toast("Versao " + r.Name + " encontrada, atualizando...");
                    Build(r);
                    done = Swap();
                    d.Close();
                    watcher.ReleaseMutex();
                    released = true;
                    if (!StartAndWaitReady()) throw new IOException("o vigia novo nao iniciou");
                    Cleanup();
                    return true;
                }
                catch (Exception e)
                {
                    if (done != null) Undo(done);
                    last = null;
                    try { File.WriteAllText(FailedFile, r.Name + "\r\n" + e.Message + "\r\n"); } catch { }
                    if (released && !Acquire(watcher, 5000)) return true; // outro vigia assumiu
                    Toast("Falha ao atualizar para " + r.Name + ". Rode: roblox-studio update");
                }
                finally { m.ReleaseMutex(); }
            }
        }
        catch { if (_nextCheck == DateTime.MaxValue) _nextCheck = DateTime.UtcNow.AddHours(1); }
        return false;
    }

    static void SaveNow(string text) { try { Directory.CreateDirectory(ConfDir); File.WriteAllText(NowFile, text); } catch { } }

    static void Loop(Mutex watcher)
    {
        var c = Config();
        var d = new Discord(c["client_id"]);
        string last = null;        // atividade enviada (JSON), "" = limpa
        string lastName = null;
        DateTime since = DateTime.UtcNow;
        while (true)
        {
            if (UpdateTick(watcher, d, ref last)) return; // no topo: os continue pulam o fim
            try
            {
                c = Config();
                if (c["client_id"] != d.ClientId) { d.Close(); d.ClientId = c["client_id"]; last = null; }
                uint pid;
                string title = StudioWindow(out pid);
                string name = title == null ? null : PlaceName(title);
                if (title != null && name != lastName) since = DateTime.UtcNow; // tempo no place atual
                lastName = name;
                string placeId = name != null ? PlaceId(pid) : null;

                string mode = Mode(c, name, placeId);

                if (title == null || mode == "off")
                {
                    if (last != "" && d.Connected) { try { d.Activity(null); } catch { d.Close(); } }
                    d.Close(); // sem Studio: solta o Discord
                    last = "";
                    SaveNow(title == null ? "Studio fechado: nada no Discord" : "presence off: nada no Discord");
                    Thread.Sleep(5000);
                    continue;
                }

                bool roblox = c["client_id"] == RobloxApp;
                var assets = new Dictionary<string, object> {
                    { "large_image", Get(c, "large_image", roblox ? StudioIcon : "studio") },
                    { "large_text", "Roblox Studio" } };
                var act = new Dictionary<string, object> {
                    { "assets", assets },
                    { "timestamps", new Dictionary<string, object> { { "start", (long)(since - new DateTime(1970, 1, 1)).TotalSeconds } } } };
                if (roblox) act["details"] = "Roblox Studio"; // o app se chama ROBLOX: o nome vai no texto
                string shown = "Roblox Studio";
                if (mode == "full" && name != null)
                {
                    act[roblox ? "state" : "details"] = name;
                    shown += " / " + name;
                    var icon = placeId != null ? PlaceIcon(placeId) : null;
                    if (icon != null) { assets["small_image"] = icon; assets["small_text"] = name; shown += " (com icone do place " + placeId + ")"; }
                }
                string js = Json.Serialize(act);
                if (js != last || !d.Connected)
                {
                    if (!d.Connected && !d.Connect()) { SaveNow("Discord nao encontrado (aberto?)"); Thread.Sleep(15000); continue; }
                    d.Activity(act);
                    last = js;
                    SaveNow(shown + (mode == "minimal" ? "  [privacy on]" : ""));
                }
            }
            catch { d.Close(); last = null; }
            Thread.Sleep(5000);
        }
    }
#else
    static Process[] Daemons() { return Process.GetProcessesByName(DaemonName); }

    static void Help()
    {
        Console.WriteLine("roblox-studio " + Version + " - Discord Rich Presence do Roblox Studio");
        Console.WriteLine();
        Console.WriteLine("Uso: roblox-studio <comando>");
        Console.WriteLine();
        Console.WriteLine("Comandos:");
        Console.WriteLine("  presence on|off|status    Liga/desliga o Rich Presence (vale na hora)");
        Console.WriteLine("  privacy on|off            on: so \"Roblox Studio\" e o tempo; off: place e icone tambem");
        Console.WriteLine("  privacy hide <placeId>    Esse place sempre aparece como privacy on");
        Console.WriteLine("  privacy show <placeId>    Tira o place da lista");
        Console.WriteLine("  start                     Liga o vigia (fica rodando em segundo plano)");
        Console.WriteLine("  stop                      Desliga o vigia (some do Discord)");
        Console.WriteLine("  status                    Mostra o estado e o que esta no Discord agora");
        Console.WriteLine("  autostart on|off          Liga ou desliga abrir o vigia junto com o Windows");
        Console.WriteLine("  update [check]            Atualiza para a versao mais nova (check: so consulta)");
        Console.WriteLine("  autoupdate on|off         on: o vigia atualiza sozinho; off: so avisa");
        Console.WriteLine("  -h, --help                Mostra esta ajuda");
        Console.WriteLine("  -v, --version             Mostra a versao");
        Console.WriteLine();
        Console.WriteLine("Configuracao: " + Conf);
    }

    static void Start()
    {
        if (Daemons().Length > 0) { Console.WriteLine("O vigia ja esta rodando."); return; }
        // UseShellExecute = true: o vigia abre separado e nao herda a saida do terminal
        // (senao o PowerShell fica esperando ele terminar, e ele nunca termina)
        var p = new ProcessStartInfo(DaemonExe);
        p.UseShellExecute = true;
        Process.Start(p);
        Thread.Sleep(800);
        Console.WriteLine(Daemons().Length > 0 ? "Vigia ligado: o Studio aparece no Discord enquanto estiver aberto." : "Nao consegui ligar o vigia.");
    }

    static bool StopDaemons()
    {
        var ds = Daemons();
        foreach (var p in ds) { try { p.Kill(); p.WaitForExit(2000); } catch { } }
        try { File.Delete(NowFile); } catch { }
        return ds.Length > 0;
    }

    static void Stop() { Console.WriteLine(StopDaemons() ? "Vigia desligado." : "O vigia nao estava rodando."); }

    static int Update(string[] args)
    {
        bool check = args.Length == 2 && args[1].ToLowerInvariant() == "check";
        if (args.Length != 1 && !check) { Console.WriteLine("Use: roblox-studio update [check]"); return 2; }
        try
        {
            if (check)
            {
                var a = Fetch();
                Console.WriteLine("instalada:  " + Version);
                Console.WriteLine("disponivel: " + a.Name + (Newer(a) ? "  (roblox-studio update)" : ""));
                return 0;
            }
            using (var m = new Mutex(false, UpdateMutex))
            {
                if (!Acquire(m, 0)) { Console.WriteLine("Outra atualizacao esta em andamento."); return 1; }
                try
                {
                    Console.WriteLine("Procurando atualizacao...");
                    var r = Fetch();
                    if (!Newer(r))
                    {
                        try { File.Delete(FailedFile); } catch { }
                        Console.WriteLine("Ja esta na versao mais nova (" + Version + ").");
                        return 0;
                    }
                    Console.WriteLine("Compilando a versao " + r.Name + "...");
                    Build(r);
                    Console.WriteLine("Trocando os arquivos...");
                    bool running = Daemons().Length > 0;
                    var done = Swap();
                    if (running)
                    {
                        Console.WriteLine("Religando o vigia...");
                        try
                        {
                            StopDaemons();
                            if (!StartAndWaitReady()) throw new IOException("o vigia novo nao iniciou");
                        }
                        catch { Undo(done); StartDaemon(""); throw; }
                    }
                    try { File.Delete(FailedFile); } catch { }
                    Cleanup();
                    Console.WriteLine("Atualizado para a versao " + r.Name + ".");
                    return 0;
                }
                finally { m.ReleaseMutex(); }
            }
        }
        catch (Exception e)
        {
            Console.WriteLine("Falha ao atualizar: " + e.Message);
            Console.WriteLine("Para reinstalar: " + Reinstall);
            return 1;
        }
    }

    static int AutoUpdateCommand(string[] args)
    {
        string a = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        if (args.Length == 1) Console.WriteLine("autoupdate: " + (AutoUpdate(Config()) ? "on" : "off"));
        else if (args.Length == 2 && (a == "on" || a == "off"))
        {
            WriteConfig(new Dictionary<string, string> { { "autoupdate", a } });
            Console.WriteLine("autoupdate " + (a == "on" ? "on: o vigia atualiza sozinho" : "off: o vigia so avisa"));
        }
        else { Console.WriteLine("Use: roblox-studio autoupdate on|off"); return 2; }
        return 0;
    }

    static string AutostartValue()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k == null ? null : k.GetValue(RunValue) as string;
    }

    static void Autostart(string arg)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (arg == "on") { k.SetValue(RunValue, "\"" + DaemonExe + "\""); Console.WriteLine("O vigia vai abrir junto com o Windows."); }
            else if (arg == "off") { k.DeleteValue(RunValue, false); Console.WriteLine("O vigia nao vai mais abrir junto com o Windows."); }
            else { Console.WriteLine("Use: roblox-studio autostart on|off"); Environment.ExitCode = 2; }
        }
    }

    static void Status()
    {
        var c = Config();
        bool running = Daemons().Length > 0;
        Console.WriteLine("versao:             " + Version);
        Console.WriteLine("autoupdate:         " + (AutoUpdate(c) ? "on" : "off"));
        var failed = FirstLine(FailedFile);
        System.Version fv; // depois de reinstalar na mao a falha antiga nao interessa mais
        if (failed != null && System.Version.TryParse(failed, out fv) && fv > new System.Version(Version))
            Console.WriteLine("update que falhou:  " + failed + " (roblox-studio update)");
        Console.WriteLine("vigia:              " + (running ? "rodando" : "parado (roblox-studio start)"));
        Console.WriteLine("abre com o Windows: " + (AutostartValue() != null ? "sim" : "nao"));
        Console.WriteLine("presence:           " + (Enabled(c) ? "on" : "off"));
        Console.WriteLine("privacy:            " + (Privacy(c) ? "on" : "off"));
        var pp = PrivatePlaces(c);
        Console.WriteLine("places escondidos:  " + (pp.Count > 0 ? string.Join(", ", pp) : "(nenhum)"));
        Console.WriteLine("app do Discord:     " + (c["client_id"] == RobloxApp ? "ROBLOX (padrao)" : c["client_id"]));
        if (running)
        {
            string now = null;
            try { now = File.ReadAllText(NowFile).Trim(); } catch { }
            Console.WriteLine("no Discord agora:   " + (now ?? "(esperando, ate 5 s)"));
        }
    }

    static int Group(string group, string[] args)
    {
        var c = Config();
        string a = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        if (a == "status") { Status(); return 0; }
        if (group == "presence" && (a == "on" || a == "off" || a == "enable" || a == "disable"))
        {
            bool on = a == "on" || a == "enable";
            WriteConfig(new Dictionary<string, string> { { "enabled", on ? "yes" : "no" } });
            Console.WriteLine("Rich Presence " + (on ? "ligado" : "desligado"));
            if (on && Daemons().Length == 0) Console.WriteLine("(o vigia esta parado: roblox-studio start)");
            return 0;
        }
        if (group == "privacy" && (a == "on" || a == "off" || a == "full" || a == "minimal"))
        {
            bool on = a == "on" || a == "minimal";
            WriteConfig(new Dictionary<string, string> { { "privacy", on ? "on" : "off" } });
            Console.WriteLine("privacy " + (on ? "on: so Roblox Studio e o tempo" : "off: place e icone tambem"));
            return 0;
        }
        long dummy;
        if (group == "privacy" && (a == "hide" || a == "show") && args.Length == 3 && long.TryParse(args[2], out dummy))
        {
            var l = PrivatePlaces(c);
            if (a == "hide" && !l.Contains(args[2])) l.Add(args[2]);
            if (a == "show") l.Remove(args[2]);
            WriteConfig(new Dictionary<string, string> { { "private_places", string.Join(",", l) } });
            Console.WriteLine("place " + args[2] + (a == "hide" ? " escondido" : " visivel de novo"));
            return 0;
        }
        Help();
        return 2;
    }

    static void Main(string[] args)
    {
        Repair();
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "--help";
        switch (cmd)
        {
            case "presence": case "privacy": Environment.ExitCode = Group(cmd, args); break;
            case "start": Start(); break;
            case "stop": Stop(); break;
            case "status": Status(); break;
            case "autostart": Autostart(args.Length > 1 ? args[1].ToLowerInvariant() : ""); break;
            case "update": Environment.ExitCode = Update(args); break;
            case "autoupdate": Environment.ExitCode = AutoUpdateCommand(args); break;
            case "-v": case "--version": case "version": Console.WriteLine(CliName + " " + Version); break;
            case "-h": case "--help": case "help": case "/?": Help(); break;
            default:
                Console.WriteLine("Comando desconhecido: " + args[0]);
                Console.WriteLine();
                Help();
                Environment.ExitCode = 2;
                break;
        }
    }
#endif
}
