// roblox-studio: Discord Rich Presence do Roblox Studio e do Roblox Player no Windows.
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
// Num jogo (Roblox Player, lido do log dele) mostra o nome e o icone do jogo, o tempo, os
// jogadores do servidor e um botao para a pagina; com join_button=on, tambem um botao que
// entra no seu servidor. O jogo passa na frente do Studio. So envia a atividade: nao mexe
// no Roblox nem na deteccao de jogos do Discord.
//
// Configuracao em %USERPROFILE%\.config\roblox-studio\studio-presence.conf (chave=valor):
//   client_id=<Application ID de um app proprio no Discord>  (padrao: app ROBLOX do Discord)
//   large_image=<chave do asset ou URL https>                (so Studio; padrao: icone do Roblox Studio)
//   enabled=yes|no
//   privacy=on|off
//   private_places=<placeIds separados por virgula, sempre mostrados como privacy on>
//   autoupdate=on|off                                        (padrao: on; off: so avisa)
//   player=on|off                                            (padrao: on; off: so o Studio)
//   join_button=on|off                                       (padrao: off; on: botao de entrar no servidor)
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
    const string Version = "1.2.0";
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
    static string LogDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Roblox\logs"); } }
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
    static bool PlayerOn(Dictionary<string, string> c) { return Get(c, "player", "on") != "off"; }
    static bool JoinButton(Dictionary<string, string> c) { return Get(c, "join_button", "off") == "on"; }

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

        public void Activity(object act, int pid)
        {
            Send(1, new Dictionary<string, object> {
                { "cmd", "SET_ACTIVITY" },
                { "args", new Dictionary<string, object> { { "pid", pid }, { "activity", act } } },
                { "nonce", Guid.NewGuid().ToString() } });
            Read();
        }

        public void Close()
        {
            if (_p != null) { try { _p.Dispose(); } catch { } }
            _p = null;
        }
    }

    // ---------- janelas ----------
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    // Titulo da janela mais recente do processo (EnumWindows vai do topo pro fundo) que termina
    // em suffix ("": qualquer titulo), ou null; owner recebe o PID do dono dela (0 sem janela).
    static string Window(string process, string suffix, out uint owner)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(process)) { pids.Add((uint)p.Id); p.Dispose(); }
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
            if (t != "" && t.EndsWith(suffix)) { found = t; foundPid = pid; return false; }
            return true;
        }, IntPtr.Zero);
        owner = foundPid;
        return found;
    }

    // ---------- Studio ----------
    static string PlaceName(string title)
    {
        var m = Regex.Match(title, @"^(.*) - Roblox Studio$");
        if (!m.Success) return null;
        var n = Regex.Replace(m.Groups[1].Value.Trim(), @"^\[(.*)\]$", "$1"); // "[Nome]": place do cloud
        return n == "" ? null : n;
    }

    class LogState { public long Pos; public string Id, Job; public DateTime Joined; }
    static readonly Dictionary<string, LogState> _logs = new Dictionary<string, LogState>();

    // o ultimo evento vale: abrir ou fechar um place apaga o id. Ancorado no canal do log
    // para um print() do jogo nao passar por linha do Studio.
    static readonly Regex PlaceEvent = new Regex(@"^[^ ]+ \[FLog::(?:PlaceManager\] Start to open place"
        + @"|ModerationController\] ModerationController onPlaceDocumentClosed"
        + @"|StudioPublishStatusLabel\] (?:publish-status|Publish succeeded) for placeId (?<id>\d+)"
        + @"|CloseDataModel\] Setting place ID (?<id>\d+))");

    static void StudioLine(LogState s, string line)
    {
        var m = PlaceEvent.Match(line);
        if (!m.Success) return;
        var v = m.Groups["id"].Value;
        s.Id = v == "" || v == "0" ? null : v;
    }

    // estado atual segundo um log; le so o que foi escrito desde a ultima vez.
    static LogState ReadLog(string path, Action<LogState, string> parse)
    {
        LogState s;
        if (!_logs.TryGetValue(path, out s)) _logs[path] = s = new LogState();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < s.Pos) { s.Pos = 0; s.Id = s.Job = null; } // truncado: le de novo
            var buf = new byte[1 << 20];
            while (s.Pos < fs.Length)
            {
                fs.Position = s.Pos;
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                if (n == 0) break;
                int end = Array.LastIndexOf(buf, (byte)'\n', n - 1) + 1;
                if (end == 0) { if (n < buf.Length) break; end = n; } // linha pela metade: fica pra depois
                foreach (var line in Encoding.UTF8.GetString(buf, 0, end).Split('\n')) parse(s, line);
                s.Pos += end;
            }
        }
        return s;
    }

    // placeId do Studio `pid`. Com varios Studios abertos o log mais recente pode ser de
    // outro, entao o log e achado pela hora de inicio do processo, que esta no nome dele.
    static string PlaceId(uint pid)
    {
        try
        {
            DateTime start;
            using (var p = Process.GetProcessById((int)pid)) start = p.StartTime.ToUniversalTime();
            var dir = new DirectoryInfo(LogDir);
            string found = null;
            foreach (var f in dir.GetFiles("*_Studio_*_last.log"))
            {
                var m = Regex.Match(f.Name, @"_(\d{8}T\d{6}Z)_Studio_");
                DateTime t;
                if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out t)
                    || Math.Abs((t - start).TotalSeconds) > 3) continue;
                var id = ReadLog(f.FullName, StudioLine).Id;
                if (id == null || (found != null && id != found)) return null; // na duvida, desconhecido
                found = id;
            }
            return found;
        }
        catch { return null; }
    }

    // ---------- Player ----------
    // um teleporte escreve outra linha de entrada, sem saida. Client:Disconnect nao serve: chega
    // depois da entrada seguinte.
    static readonly Regex JoinLine = new Regex(@"^(?<t>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)[^ ]* \[FLog::Output\] ! Joining game '(?<job>[0-9a-f-]{36})' place (?<id>\d+)");
    static readonly Regex LeaveLine = new Regex(@"^[^ ]+ \[FLog::SingleSurfaceApp\] leaveUGCGame(Internal)?\b");

    static void PlayerLine(LogState s, string line)
    {
        var m = JoinLine.Match(line);
        if (!m.Success)
        {
            if (LeaveLine.IsMatch(line)) s.Id = s.Job = null;
            return;
        }
        DateTime t;
        if (!DateTime.TryParseExact(m.Groups["t"].Value, "yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out t))
            t = DateTime.UtcNow;
        s.Id = m.Groups["id"].Value;
        s.Job = m.Groups["job"].Value;
        s.Joined = t;
    }

    // o log de um cliente vivo esta aberto para escrita; o de um que fechou, nao
    static bool Held(string path)
    {
        try { using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) return false; }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch { return false; }
    }

    // o jogo em que o Player esta, ou null (fechado, na bandeja ou nos menus). A hora de inicio
    // do processo nao serve para achar o log (ha um processo escondido e logs vazios mais novos).
    static LogState PlayerGame(out int pid)
    {
        uint owner;
        pid = 0;
        if (Window("RobloxPlayerBeta", "", out owner) == null) return null; // sem janela nem olha os logs
        pid = (int)owner;
        LogState best = null;
        try
        {
            foreach (var f in new DirectoryInfo(LogDir).GetFiles("*_Player_*_last.log"))
            {
                if (f.Name.Contains("_CrashHandler_") || !Held(f.FullName)) continue;
                try
                {
                    var s = ReadLog(f.FullName, PlayerLine);
                    if (s.Job != null && (best == null || s.Joined > best.Joined)) best = s;
                }
                catch { }
            }
        }
        catch { }
        return best;
    }

#if DAEMON
    // ---------- rede ----------
    // So a thread Worker fala com a internet, para nada travar o vigia. O Loop publica o que quer
    // em _wanted e le as respostas; os objetos nao mudam depois de publicados.
    class Wanted
    {
        public string StudioPlace;   // icone do place do Studio
        public string Place, Job;    // jogo visivel do Player
        public List<string> Hidden;  // private_places
        public bool RobloxIcon;
    }
    class Picture { public string Key, Url; }
    class Game { public string Place, Name, Root; public int Max; } // Name == null: indisponivel
    const int Unknown = 0, Listed = 1, Searching = 2, NotListed = 3;
    class Listing { public string Job; public int State, Playing, Max; }

    static volatile Wanted _wanted;
    static volatile Picture _studioIcon, _gameIcon;
    static volatile Game _game;
    static volatile Listing _server;
    static volatile string _robloxIcon;

    static readonly JavaScriptSerializer NetJson = new JavaScriptSerializer { MaxJsonLength = 4 << 20 };

    static Dictionary<string, object> GetJson(string url)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "studio-presence";
        req.Timeout = req.ReadWriteTimeout = 10000;
        var clock = Stopwatch.StartNew();
        var data = new MemoryStream();
        using (var res = req.GetResponse())
        using (var s = res.GetResponseStream())
        {
            var buf = new byte[16384];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                data.Write(buf, 0, n);
                if (data.Length > 4 << 20 || clock.Elapsed.TotalSeconds > 30)
                {
                    req.Abort();
                    throw new IOException("resposta grande ou demorada demais");
                }
            }
        }
        return NetJson.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(data.ToArray()));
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
            var d = GetJson("https://thumbnails.roblox.com/v1/places/gameicons?placeIds=" + placeId
                + "&size=512x512&format=Png&isCircular=false");
            var arr = d.ContainsKey("data") ? d["data"] as System.Collections.ArrayList : null;
            if (arr != null && arr.Count > 0)
            {
                var e = (Dictionary<string, object>)arr[0];
                if ((e["state"] as string) == "Completed") url = e["imageUrl"] as string;
            }
        }
        catch { i.Expires = DateTime.UtcNow.AddMinutes(1); return i.Url; } // sem rede: tenta de novo depois
        i.Url = url;
        // icone enviado ("/noFilter") muda pouco; sem icone ou placeholder cinza, confere logo
        i.Expires = DateTime.UtcNow.AddMinutes(url != null && url.EndsWith("/noFilter") ? 60 : 5);
        return url;
    }

    static DateTime _robloxIconExpires;

    static void FetchRobloxIcon()
    {
        if (DateTime.UtcNow < _robloxIconExpires) return;
        _robloxIconExpires = DateTime.UtcNow.AddMinutes(1);
        var hash = GetJson("https://discord.com/api/v9/applications/" + RobloxApp + "/rpc")["icon"] as string;
        if (hash == null) return;
        _robloxIcon = "https://cdn.discordapp.com/app-icons/" + RobloxApp + "/" + hash + ".png?size=512";
        _robloxIconExpires = DateTime.UtcNow.AddMinutes(60);
    }

    class Cached { public Game Game; public DateTime Expires; }
    static readonly Dictionary<string, Cached> _games = new Dictionary<string, Cached>();

    static Game GameInfo(string place)
    {
        Cached k;
        if (!_games.TryGetValue(place, out k)) _games[place] = k = new Cached();
        if (DateTime.UtcNow < k.Expires) return k.Game;
        var g = new Game { Place = place };
        try
        {
            var u = Convert.ToInt64(GetJson("https://apis.roblox.com/universes/v1/places/" + place + "/universe")["universeId"]);
            if (u != 0)
            {
                var e = (Dictionary<string, object>)((System.Collections.ArrayList)
                    GetJson("https://games.roblox.com/v1/games?universeIds=" + u)["data"])[0];
                var name = e["name"] as string;
                long root = Convert.ToInt64(e["rootPlaceId"]);
                if (Convert.ToInt64(e["id"]) != 0 && root != 0 && name != null && name.Trim() != "" && name != "[TITLE UNAVAILABLE]")
                {
                    g.Name = name.Trim();
                    g.Root = root.ToString();
                    g.Max = Convert.ToInt32(e["maxPlayers"]);
                }
            }
            k.Game = g;
        }
        catch { if (k.Game == null || k.Game.Name == null) k.Game = g; k.Expires = DateTime.UtcNow.AddMinutes(1); return k.Game; }
        k.Expires = DateTime.UtcNow.AddMinutes(g.Name != null ? 10 : 1);
        return g;
    }

    // procura o servidor na lista publica, uma pagina por vez. O limite sem login e de 3 pedidos
    // por minuto: pelo menos 25 s entre dois pedidos, mesmo depois de um teleporte.
    static string _job, _cursor;
    static int _pages;
    static bool _wasHere; // o servidor estava na pagina de _cursor
    static DateTime _listDue, _listLast;

    static void FindServer(string place, string job)
    {
        if (job != _job)
        {
            _job = job;
            _cursor = null;
            _pages = 0;
            _wasHere = false;
            _listDue = DateTime.MinValue;
            _server = new Listing { Job = job };
        }
        var now = DateTime.UtcNow;
        if (now < _listDue || now < _listLast.AddSeconds(25)) return;
        _listLast = now;
        try
        {
            var d = GetJson("https://games.roblox.com/v1/games/" + place + "/servers/Public?limit=100&excludeFullGames=false&sortOrder=Desc"
                + (_cursor != null ? "&cursor=" + Uri.EscapeDataString(_cursor) : ""));
            foreach (Dictionary<string, object> e in (System.Collections.ArrayList)d["data"])
            {
                if (e["id"] as string != job) continue;
                _server = new Listing { Job = job, State = Listed,
                    Playing = e.ContainsKey("playing") ? Convert.ToInt32(e["playing"]) : 0, Max = Convert.ToInt32(e["maxPlayers"]) };
                _listDue = DateTime.UtcNow.AddSeconds(60); // atualiza a mesma pagina
                _wasHere = true;
                return;
            }
            // achado antes e sumiu da pagina dele: mantem os dados e volta para a primeira
            if (_wasHere) { _wasHere = false; _cursor = null; _pages = 0; _listDue = DateTime.MinValue; return; }
            var next = d.ContainsKey("nextPageCursor") ? d["nextPageCursor"] as string : null;
            _pages++;
            if (next == null) _server = new Listing { Job = job, State = NotListed };
            else if (_server.State == Unknown) _server = new Listing { Job = job, State = Searching };
            _cursor = next;
            if (next == null || _pages >= 8)
            {
                _cursor = null;
                _pages = 0;
                _listDue = DateTime.UtcNow.AddSeconds(120);
            }
        }
        catch { _listDue = DateTime.UtcNow.AddSeconds(60); } // erro ou 429
    }

    static void Worker()
    {
        while (true)
        {
            var w = _wanted;
            if (w != null)
            {
                try { if (w.StudioPlace != null) _studioIcon = new Picture { Key = w.StudioPlace, Url = PlaceIcon(w.StudioPlace) }; } catch { }
                try { if (w.RobloxIcon) FetchRobloxIcon(); } catch { }
                try
                {
                    if (w.Place != null)
                    {
                        var g = GameInfo(w.Place);
                        _game = g;
                        if (g.Name != null && !w.Hidden.Contains(g.Root))
                        {
                            // a foto do jogo fica no place inicial; os secundarios devolvem um placeholder cinza
                            _gameIcon = new Picture { Key = w.Place, Url = PlaceIcon(g.Root) };
                            FindServer(w.Place, w.Job);
                        }
                    }
                }
                catch { }
            }
            Thread.Sleep(500);
        }
    }

    // ---------- atividade do Player ----------
    static object Timestamps(DateTime start)
    {
        return new Dictionary<string, object> { { "start", (long)(start - new DateTime(1970, 1, 1)).TotalSeconds } };
    }

    static object Button(string label, string url) { return new Dictionary<string, object> { { "label", label }, { "url", url } }; }

    // o Discord aceita de 2 a 128 caracteres; nao corta um par substituto no meio
    static string Clip(string s)
    {
        if (s.Length > 128) s = s.Substring(0, char.IsHighSurrogate(s[127]) ? 127 : 128);
        return s.Length < 2 ? s + "\u200b" : s;
    }

    static string _partyJob, _partyId; // id aleatorio por servidor: o jobId nao sai daqui

    // shown recebe o texto do presence-now.txt; jogo escondido ou privado nunca tem o nome nele
    static Dictionary<string, object> PlayerActivity(Dictionary<string, string> c, LogState s, out string shown)
    {
        var assets = new Dictionary<string, object>();
        var act = new Dictionary<string, object> { { "assets", assets }, { "timestamps", Timestamps(s.Joined) } };
        string roblox = c["client_id"] == RobloxApp ? _robloxIcon : null;

        var g = _game;
        if (g != null && g.Place != s.Id) g = null;
        string mode = Mode(c, "", s.Id);
        if (mode == "full" && g != null && g.Name != null) mode = Mode(c, "", g.Root);
        if (mode != "full" || g == null || g.Name == null)
        {
            if (roblox != null) { assets["large_image"] = roblox; assets["large_text"] = "Roblox"; }
            if (mode == "full") act["details"] = "Em um jogo";
            string why = mode != "full" ? "privacy" : g == null ? "carregando o jogo" : "jogo indisponivel ou privado";
            shown = "Em um jogo (placeId " + s.Id + "), sem nome: " + why + "; botao de entrar: desligado (" + why + ")";
            return act;
        }

        string name = Clip(g.Name);
        act["details"] = name;
        var pic = _gameIcon;
        if (pic != null && pic.Key == s.Id && pic.Url != null)
        {
            assets["large_image"] = pic.Url;
            assets["large_text"] = name;
            if (roblox != null) { assets["small_image"] = roblox; assets["small_text"] = "Roblox"; }
        }
        else if (roblox != null) { assets["large_image"] = roblox; assets["large_text"] = name; }

        var l = _server;
        if (l != null && l.Job != s.Job) l = null;
        int state = l == null ? Unknown : l.State;
        if (state == Listed)
        {
            if (_partyJob != s.Job) { _partyJob = s.Job; _partyId = Guid.NewGuid().ToString(); }
            int playing = Math.Max(1, l.Playing);
            act["state"] = "No servidor";
            act["party"] = new Dictionary<string, object> { { "id", _partyId }, { "size", new[] { playing, Math.Max(l.Max, playing) } } };
        }
        else act["state"] = g.Max > 0 ? "Servidor de " + g.Max + " jogadores" : "No servidor";

        var buttons = new List<object> { Button("Ver experi\u00eancia", "https://www.roblox.com/games/" + g.Root) };
        string off = !JoinButton(c) ? "join_button=off"
            : state == Unknown ? "esperando a lista de servidores"
            : state == NotListed ? "servidor fora da lista publica"
            : state == Listed && l.Playing >= l.Max ? "servidor cheio"
            : null;
        if (off == null) buttons.Add(Button("Entrar no servidor",
            "https://www.roblox.com/games/start?placeId=" + s.Id + "&gameInstanceId=" + s.Job));
        act["buttons"] = buttons;
        shown = name + " (placeId " + s.Id + "); botao de entrar: " + (off == null ? "ligado" : "desligado (" + off + ")");
        return act;
    }
#endif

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
        string last = null;        // atividade enviada (texto + JSON), "" = limpa
        int sentPid = 0;           // processo a que ela foi ligada
        string lastName = null;
        DateTime since = DateTime.UtcNow;
        var worker = new Thread(Worker);
        worker.IsBackground = true;
        worker.Start();
        while (true)
        {
            if (UpdateTick(watcher, d, ref last)) return; // no topo: os continue pulam o fim
            try
            {
                c = Config();
                if (c["client_id"] != d.ClientId) { d.Close(); d.ClientId = c["client_id"]; last = null; }
                uint studioPid;
                string title = Window("RobloxStudioBeta", "Roblox Studio", out studioPid);
                string name = title == null ? null : PlaceName(title);
                if (title != null && name != lastName) since = DateTime.UtcNow; // tempo no place atual
                lastName = name;
                string placeId = name != null ? PlaceId(studioPid) : null;

                string mode = Mode(c, name, placeId);

                int playerPid = 0;
                LogState game = Enabled(c) && PlayerOn(c) ? PlayerGame(out playerPid) : null;
                bool visible = game != null && Mode(c, "", game.Id) == "full";
                _wanted = new Wanted {
                    StudioPlace = game == null && mode == "full" && name != null ? placeId : null,
                    Place = visible ? game.Id : null,
                    Job = visible ? game.Job : null,
                    Hidden = PrivatePlaces(c),
                    RobloxIcon = game != null && c["client_id"] == RobloxApp };

                if (game == null && (title == null || mode == "off"))
                {
                    if (last != "" && d.Connected) { try { d.Activity(null, sentPid); } catch { d.Close(); } }
                    d.Close(); // nada para mostrar: solta o Discord
                    last = "";
                    SaveNow(Enabled(c) ? "Nenhum Studio ou jogo para mostrar: nada no Discord" : "presence off: nada no Discord");
                    Thread.Sleep(5000);
                    continue;
                }

                Dictionary<string, object> act;
                string shown;
                int pid;
                if (game != null)
                {
                    act = PlayerActivity(c, game, out shown);
                    pid = playerPid;
                }
                else
                {
                    bool roblox = c["client_id"] == RobloxApp;
                    var assets = new Dictionary<string, object> {
                        { "large_image", Get(c, "large_image", roblox ? StudioIcon : "studio") },
                        { "large_text", "Roblox Studio" } };
                    act = new Dictionary<string, object> { { "assets", assets }, { "timestamps", Timestamps(since) } };
                    if (roblox) act["details"] = "Roblox Studio"; // o app se chama ROBLOX: o nome vai no texto
                    shown = "Roblox Studio";
                    if (mode == "full" && name != null)
                    {
                        act[roblox ? "state" : "details"] = name;
                        shown += " / " + name;
                        var pic = _studioIcon;
                        var icon = pic != null && pic.Key == placeId ? pic.Url : null;
                        if (icon != null) { assets["small_image"] = icon; assets["small_text"] = name; shown += " (com icone do place " + placeId + ")"; }
                    }
                    if (mode == "minimal") shown += "  [privacy on]";
                    pid = Process.GetCurrentProcess().Id;
                }

                string key = shown + "\n" + Json.Serialize(act);
                if (pid != sentPid) d.Close(); // outro processo: fechar limpa a atividade antiga
                if (key != last || !d.Connected)
                {
                    if (!d.Connected && !d.Connect()) { SaveNow("Discord nao encontrado (aberto?)"); Thread.Sleep(15000); continue; }
                    d.Activity(act, pid);
                    sentPid = pid;
                    last = key;
                    SaveNow(shown);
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
        Console.WriteLine("roblox-studio " + Version + " - Discord Rich Presence do Roblox Studio e do Player");
        Console.WriteLine();
        Console.WriteLine("Uso: roblox-studio <comando>");
        Console.WriteLine();
        Console.WriteLine("Comandos:");
        Console.WriteLine("  presence on|off|status    Liga/desliga o Rich Presence (vale na hora)");
        Console.WriteLine("  privacy on|off            on: so \"Roblox Studio\" (ou o icone do Roblox) e o tempo");
        Console.WriteLine("                            off: place, jogo e icones tambem");
        Console.WriteLine("  privacy hide <placeId>    Esse place sempre aparece como privacy on");
        Console.WriteLine("  privacy show <placeId>    Tira o place da lista");
        Console.WriteLine("  player on|off             Mostra o jogo que voce esta jogando (padrao: on)");
        Console.WriteLine("  join-button on|off        Botao para entrar no seu servidor (padrao: off)");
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
        Console.WriteLine(Daemons().Length > 0 ? "Vigia ligado: o Studio e o jogo aparecem no Discord enquanto estiverem abertos." : "Nao consegui ligar o vigia.");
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

    // <comando> [on|off]: sem argumento so mostra
    static int Toggle(string[] args, string key, bool current, string onText, string offText)
    {
        string name = args[0].ToLowerInvariant();
        string a = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        if (args.Length == 1) Console.WriteLine(name + ": " + (current ? "on" : "off"));
        else if (args.Length == 2 && (a == "on" || a == "off"))
        {
            WriteConfig(new Dictionary<string, string> { { key, a } });
            Console.WriteLine(name + " " + (a == "on" ? "on: " + onText : "off: " + offText));
        }
        else { Console.WriteLine("Use: roblox-studio " + name + " on|off"); return 2; }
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
        Console.WriteLine("player:             " + (PlayerOn(c) ? "on" : "off"));
        Console.WriteLine("botao de entrar:    " + (JoinButton(c) ? "on" : "off"));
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
            Console.WriteLine("privacy " + (on ? "on: so Roblox Studio (ou o icone do Roblox no jogo) e o tempo" : "off: place, jogo e icones tambem"));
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
            case "autoupdate":
                Environment.ExitCode = Toggle(args, "autoupdate", AutoUpdate(Config()), "o vigia atualiza sozinho", "o vigia so avisa");
                break;
            case "player":
                Environment.ExitCode = Toggle(args, "player", PlayerOn(Config()), "o jogo aparece no Discord", "so o Studio aparece");
                break;
            case "join-button":
                Environment.ExitCode = Toggle(args, "join_button", JoinButton(Config()),
                    "qualquer pessoa que veja seu perfil pode entrar no seu servidor", "sem botao de entrar no servidor");
                break;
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
