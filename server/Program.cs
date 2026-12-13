// Seven or Bust dedicated server: static hosting + WebSocket matchmaking/lobby/relay.
// Zero external packages (BCL only). Run from the flip7 folder:
//   dotnet run --project server/Server.csproj
// then open http://localhost:8787/ in each player's browser.
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var port = 8787;
var pe = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(pe) && int.TryParse(pe, out var pv)) port = pv;

string FindRoot()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var d = new DirectoryInfo(start);
        while (d != null)
        {
            if (File.Exists(Path.Combine(d.FullName, "index.html"))) return d.FullName;
            d = d.Parent;
        }
    }
    return Directory.GetCurrentDirectory();
}

var server = new FlipServer(FindRoot(), port);
await server.Run();

sealed class Room
{
    public string Code;
    public string Mode = "classic";
    public int TableSize = 4;
    public bool Brutal;
    public string HostId;
    public bool Started;
    public int PlayerCount;
    public DateTime CreatedAt = DateTime.UtcNow;
    public List<object> Seats = new();
    public List<Conn> Clients = new();
    public int Spectators => Started ? Math.Max(0, Clients.Count - Seats.Count) : 0;
}

sealed class Conn
{
    public TcpClient Tcp;
    public NetworkStream Stream;
    public string Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    public string Name = "Player";
    public string AvatarColor = "#ffd34d";
    public int AvatarFace = 1;
    public string RoomCode; // null when not in a room
    public string QueueMode;
    public int QueueTable;
    public bool QueueBrutal;
    public DateTime QueueSince = DateTime.UtcNow;
    public DateTime LastSeen = DateTime.UtcNow;
    public int LastQueuePos;
    public readonly SemaphoreSlim SendLock = new(1, 1);
    public readonly List<byte> Frag = new();
    public bool FragActive;

    public async Task SendFrameAsync(byte opcode, byte[] payload)
    {
        var header = new List<byte> { (byte)(0x80 | opcode) };
        if (payload.Length < 126) header.Add((byte)payload.Length);
        else if (payload.Length < 65536)
        {
            header.Add(126);
            header.Add((byte)((payload.Length >> 8) & 0xFF));
            header.Add((byte)(payload.Length & 0xFF));
        }
        else
        {
            header.Add(127);
            ulong len = (ulong)payload.Length;
            for (int i = 7; i >= 0; i--) header.Add((byte)((len >> (8 * i)) & 0xFF));
        }
        await SendLock.WaitAsync();
        try
        {
            await Stream.WriteAsync(header.ToArray());
            if (payload.Length > 0) await Stream.WriteAsync(payload);
            await Stream.FlushAsync();
        }
        finally { SendLock.Release(); }
    }
    public Task SendTextAsync(string text) => SendFrameAsync(1, Encoding.UTF8.GetBytes(text));
    public async Task SendJsonAsync(object obj)
    {
        try { await SendTextAsync(JsonSerializer.Serialize(obj)); } catch { }
    }
    public void CloseQuietly() { try { Tcp.Close(); } catch { } }
}

sealed class UserStats
{
    public int Games { get; set; }
    public int Wins { get; set; }
}
sealed class UserRecord
{
    public string Username { get; set; }
    public string DisplayName { get; set; }
    public string Salt { get; set; }
    public string Hash { get; set; }
    public string AvatarColor { get; set; } = "#ffd34d";
    public int AvatarFace { get; set; } = 1;
    public string FavoriteMode { get; set; } = "classic";
    public string CreatedAt { get; set; }
    public UserStats Stats { get; set; } = new();
}

sealed class FlipServer
{
    readonly string root;
    readonly int port;
    readonly object Gate = new();
    readonly Dictionary<string, Room> Rooms = new();
    readonly Dictionary<string, Conn> ById = new();
    readonly List<Conn> Queue = new();
    readonly string usersPath;
    readonly List<UserRecord> Users = new();
    readonly Dictionary<string, string> Sessions = new(); // token -> username
    static readonly string[] AvatarPalette = { "#ffd34d", "#37b6ff", "#ff7eb3", "#b26bff", "#2fd673", "#ff9d5c", "#5ce1e6", "#ff5964" };
    static readonly string[] Modes = { "classic", "vengeance", "secrethitler", "overdrive", "uno", "nomercy", "custom", "mafia", "plot", "random" };
    /* Room codes: 5 chars from an unambiguous alphabet (no I/L/O/0/1) so codes survive being read aloud / typed small. */
    static readonly char[] CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789".ToCharArray();
    public const string Version = "1.1.0";
    readonly DateTime startedAt = DateTime.UtcNow;
    readonly string officialBaseUrl; // PUBLIC_BASE_URL env (official servers); null = derive from Host header

    public FlipServer(string root, int port)
    {
        this.root = root; this.port = port;
        var pub = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
        officialBaseUrl = string.IsNullOrWhiteSpace(pub) ? null : pub.Trim().TrimEnd('/');
        usersPath = Path.Combine(root, "accounts.json");
        try
        {
            if (File.Exists(usersPath))
            {
                var loaded = JsonSerializer.Deserialize<List<UserRecord>>(File.ReadAllText(usersPath));
                if (loaded != null) Users.AddRange(loaded);
            }
        }
        catch { }
    }

    public async Task Run()
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"Seven or Bust dedicated server v{Version} listening on http://localhost:{port}/  (content: {root})");
        Console.WriteLine($"Local domain alias: http://sevenor.bust:{port}/ (run host-domain.ps1 as Administrator to map it)");
        Console.WriteLine("Share your machine's LAN address (e.g. http://192.168.1.20:8787/) so friends can join.");
        if (officialBaseUrl != null) Console.WriteLine($"Official server mode: PUBLIC_BASE_URL={officialBaseUrl} (advertised via /api/servers)");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(60));
                try { List<(Conn, Dictionary<string, object>)> sends; lock (Gate) sends = PruneStaleLocked(DateTime.UtcNow); await FlushAsync(sends); }
                catch { }
            }
        });
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(() => HandleHttpAsync(client));
        }
    }

    async Task HandleHttpAsync(TcpClient client)
    {
        Conn conn = null;
        try
        {
            var stream = client.GetStream();
            var head = new List<byte>();
            var buf = new byte[8192];
            int headEnd = -1;
            while (headEnd < 0)
            {
                int n = await stream.ReadAsync(buf, 0, buf.Length);
                if (n == 0) throw new IOException("closed");
                for (int i = 0; i < n; i++) head.Add(buf[i]);
                headEnd = IndexOfDoubleCrlf(head);
                if (head.Count > 65536) throw new IOException("headers too large");
            }
            var headerText = Encoding.ASCII.GetString(head.Take(headEnd).ToArray());
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines.Length > 0 ? lines[0] : "";
            var parts = first.Split(' ');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var ci = line.IndexOf(':');
                if (ci > 0) headers[line.Substring(0, ci).Trim()] = line.Substring(ci + 1).Trim();
            }
            var leftover = head.Skip(headEnd + 4).ToList();
            var method0 = parts.Length > 0 ? parts[0] : "GET";
            var rawPath0 = parts.Length > 1 ? parts[1] : "/";
            var path0 = Uri.UnescapeDataString(rawPath0.Split('?')[0]);
            if (method0 == "OPTIONS")
            {
                await WriteHttpAsync(stream, 204, "text/plain", Array.Empty<byte>());
                return;
            }
            if (path0.StartsWith("/api/"))
            {
                int contentLen = 0;
                if (headers.TryGetValue("content-length", out var cl)) int.TryParse(cl, out contentLen);
                var bodyBytes = new List<byte>(leftover);
                while (bodyBytes.Count < contentLen)
                {
                    int n = await stream.ReadAsync(buf, 0, buf.Length);
                    if (n == 0) break;
                    for (int i = 0; i < n; i++) bodyBytes.Add(buf[i]);
                }
                var bodyText = contentLen > 0 ? Encoding.UTF8.GetString(bodyBytes.Take(contentLen).ToArray()) : "";
                await HandleApiAsync(stream, method0, path0, rawPath0, headers, bodyText);
                return;
            }

            string upgrade = headers.TryGetValue("upgrade", out var u) ? u : "";
            if (upgrade.IndexOf("websocket", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                conn = new Conn { Tcp = client, Stream = stream };
                lock (Gate) ById[conn.Id] = conn;
                var key = headers.TryGetValue("sec-websocket-key", out var k) ? k : "";
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp));
                await WsLoopAsync(conn, leftover);
                return;
            }

            // plain HTTP: static files / health
            var rawPath = parts.Length > 1 ? parts[1] : "/";
            var path = Uri.UnescapeDataString(rawPath.Split('?')[0]);
            if (path == "/health")
            {
                int rooms, clients, queued;
                lock (Gate) { rooms = Rooms.Count; clients = ById.Count; queued = Queue.Count; }
                var uptime = (int)(DateTime.UtcNow - startedAt).TotalSeconds;
                await WriteHttpAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes($"{{\"ok\":true,\"version\":\"{Version}\",\"uptimeSec\":{uptime},\"rooms\":{rooms},\"clients\":{clients},\"queued\":{queued},\"official\":{(officialBaseUrl != null ? "true" : "false")}}}"));
                return;
            }
            var fileName = path == "/" ? "index.html" : path.TrimStart('/');
            var full = Path.GetFullPath(Path.Combine(root, fileName));
            if (!full.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                await WriteHttpAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not found"));
                return;
            }
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var ctype = ext switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".js" => "application/javascript; charset=utf-8",
                ".json" => "application/json",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".svg" => "image/svg+xml",
                ".webmanifest" => "application/manifest+json",
                ".txt" => "text/plain; charset=utf-8",
                ".ico" => "image/x-icon",
                _ => "application/octet-stream"
            };
            var bytes = await File.ReadAllBytesAsync(full);
            await WriteHttpAsync(stream, 200, ctype, bytes);
        }
        catch { }
        finally
        {
            if (conn != null) Cleanup(conn);
            try { client.Close(); } catch { }
        }
    }

    static async Task WriteHttpAsync(NetworkStream stream, int status, string ctype, byte[] body)
    {
        var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 204 ? "No Content" : "Not Found")}\r\nContent-Type: {ctype}\r\nContent-Length: {body.Length}\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Content-Type, Authorization\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        if (body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    static int IndexOfDoubleCrlf(List<byte> b)
    {
        for (int i = 0; i + 3 < b.Count; i++)
            if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
        return -1;
    }

    static byte[] HashPassword(string pw, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pw, salt, 100000, HashAlgorithmName.SHA256, 32);
    static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    static Dictionary<string, object> PublicUser(UserRecord u) => new()
    {
        ["username"] = u.Username,
        ["displayName"] = u.DisplayName,
        ["avatarColor"] = u.AvatarColor,
        ["avatarFace"] = u.AvatarFace,
        ["favoriteMode"] = u.FavoriteMode,
        ["stats"] = new Dictionary<string, object> { ["games"] = u.Stats.Games, ["wins"] = u.Stats.Wins }
    };
    void SaveUsersLocked()
    {
        try
        {
            var tmp = usersPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Users));
            File.Move(tmp, usersPath, true);
        }
        catch { }
    }

    async Task HandleApiAsync(NetworkStream stream, string method, string path, string rawPath, Dictionary<string, string> headers, string bodyText)
    {
        JsonElement root = default;
        bool hasJson = false;
        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            try { root = JsonDocument.Parse(bodyText).RootElement.Clone(); hasJson = true; } catch { }
        }
        string Arg(string n) => hasJson ? GetStr(root, n, null) : null;
        async Task Reply(int status, Dictionary<string, object> obj) =>
            await WriteHttpAsync(stream, status, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj)));
        Dictionary<string, object> Err(string m) => new() { ["error"] = m };
        string AuthToken()
        {
            var a = Arg("token");
            if (!string.IsNullOrEmpty(a)) return a;
            if (headers.TryGetValue("authorization", out var h) && h.StartsWith("Bearer ")) return h.Substring(7).Trim();
            var q = rawPath.Split('?');
            if (q.Length > 1)
            {
                foreach (var part in q[1].Split('&'))
                {
                    var kv = part.Split('=', 2);
                    if (kv.Length == 2 && kv[0] == "token") return Uri.UnescapeDataString(kv[1]);
                }
            }
            return null;
        }
        UserRecord UserByToken()
        {
            var tok = AuthToken();
            if (string.IsNullOrEmpty(tok)) return null;
            lock (Gate)
            {
                if (!Sessions.TryGetValue(tok, out var uname)) return null;
                return Users.FirstOrDefault(u => string.Equals(u.Username, uname, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (path == "/api/rooms" && method == "GET")
        {
            List<object> list;
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                list = Rooms.Values.Select(r =>
                {
                    var hostName = ById.TryGetValue(r.HostId, out var hc) ? hc.Name : "?";
                    return (object)new Dictionary<string, object>
                    {
                        ["code"] = r.Code, ["mode"] = r.Mode, ["tableSize"] = r.TableSize, ["brutal"] = r.Brutal,
                        ["players"] = r.Clients.Select(c => c.Name).ToList(),
                        ["playerCount"] = r.Started ? r.PlayerCount : r.Clients.Count,
                        ["spectators"] = r.Spectators,
                        ["host"] = hostName, ["started"] = r.Started,
                        ["ageSec"] = (int)(now - r.CreatedAt).TotalSeconds,
                        ["joinable"] = !r.Started && r.Clients.Count < r.TableSize
                    };
                }).ToList();
            }
            await Reply(200, new Dictionary<string, object> { ["rooms"] = list });
            return;
        }
        if (path == "/api/servers" && method == "GET")
        {
            // Official-server discovery: clients point at PUBLIC_BASE_URL when this server advertises one,
            // otherwise at whatever host served this response (LAN play).
            var host = headers.TryGetValue("host", out var hv) && !string.IsNullOrWhiteSpace(hv) ? hv.Trim() : $"localhost:{port}";
            var baseUrl = officialBaseUrl ?? $"http://{host}";
            var wsBase = (baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" : "ws://") + baseUrl.Substring(baseUrl.IndexOf("://") + 3);
            int rooms, queued;
            lock (Gate) { rooms = Rooms.Count; queued = Queue.Count; }
            await Reply(200, new Dictionary<string, object>
            {
                ["official"] = new Dictionary<string, object>
                {
                    ["name"] = "Seven or Bust! Official",
                    ["httpUrl"] = baseUrl, ["wsUrl"] = wsBase + "/ws",
                    ["version"] = Version, ["online"] = true,
                    ["rooms"] = rooms, ["queued"] = queued
                }
            });
            return;
        }
        if ((path == "/api/signup" || path == "/api/signin") && method == "POST")
        {
            // Passwordless accounts: the display name IS the account (find-or-create).
            var display = (Arg("displayName") ?? Arg("username") ?? "").Trim();
            if (display.Length == 0) { await Reply(400, Err("Enter a display name.")); return; }
            if (display.Length > 24) display = display.Substring(0, 24);
            var key = display.ToLowerInvariant();
            string token; Dictionary<string, object> pub;
            lock (Gate)
            {
                var rec = Users.FirstOrDefault(u => string.Equals(u.Username, key, StringComparison.OrdinalIgnoreCase));
                if (rec == null)
                {
                    rec = new UserRecord
                    {
                        Username = key,
                        DisplayName = display,
                        Salt = "",
                        Hash = "",
                        CreatedAt = DateTime.UtcNow.ToString("o")
                    };
                    Users.Add(rec);
                }
                else
                {
                    rec.DisplayName = display;
                }
                SaveUsersLocked();
                token = NewToken();
                Sessions[token] = rec.Username;
                pub = PublicUser(rec);
            }
            await Reply(200, new Dictionary<string, object> { ["token"] = token, ["user"] = pub });
            return;
        }
        if (path == "/api/me" && method == "GET")
        {
            var u = UserByToken();
            if (u == null) { await Reply(401, Err("Not signed in.")); return; }
            await Reply(200, new Dictionary<string, object> { ["user"] = PublicUser(u) });
            return;
        }
        if (path == "/api/profile" && method == "POST")
        {
            var u = UserByToken();
            if (u == null) { await Reply(401, Err("Not signed in.")); return; }
            lock (Gate)
            {
                var dn = Arg("displayName");
                if (!string.IsNullOrWhiteSpace(dn)) u.DisplayName = dn.Trim().Length > 24 ? dn.Trim().Substring(0, 24) : dn.Trim();
                var col = Arg("avatarColor");
                if (!string.IsNullOrEmpty(col))
                {
                    var canon = AvatarPalette.FirstOrDefault(c => string.Equals(c, col, StringComparison.OrdinalIgnoreCase));
                    if (canon != null) u.AvatarColor = canon;
                }
                if (hasJson && root.TryGetProperty("avatarFace", out var fv) && fv.ValueKind == JsonValueKind.Number && fv.TryGetInt32(out var fi))
                    u.AvatarFace = Math.Clamp(fi, 0, 3);
                var fm = Arg("favoriteMode");
                if (!string.IsNullOrEmpty(fm) && Modes.Contains(fm)) u.FavoriteMode = fm;
                SaveUsersLocked();
            }
            await Reply(200, new Dictionary<string, object> { ["user"] = PublicUser(u) });
            return;
        }
        if (path == "/api/record" && method == "POST")
        {
            var u = UserByToken();
            if (u == null) { await Reply(401, Err("Not signed in.")); return; }
            bool won = hasJson && root.TryGetProperty("won", out var wv) && wv.ValueKind == JsonValueKind.True;
            lock (Gate)
            {
                if (u.Stats == null) u.Stats = new UserStats();
                u.Stats.Games++;
                if (won) u.Stats.Wins++;
                SaveUsersLocked();
            }
            await Reply(200, new Dictionary<string, object> { ["user"] = PublicUser(u) });
            return;
        }
        if (path == "/api/signout" && method == "POST")
        {
            var tok = AuthToken();
            lock (Gate) { if (!string.IsNullOrEmpty(tok)) Sessions.Remove(tok); }
            await Reply(200, new Dictionary<string, object> { ["ok"] = true });
            return;
        }
        await Reply(404, Err("Unknown API endpoint."));
    }

    async Task WsLoopAsync(Conn conn, List<byte> initial)
    {
        var buffer = new List<byte>(initial);
        var buf = new byte[16384];
        while (true)
        {
            int n = await conn.Stream.ReadAsync(buf, 0, buf.Length);
            if (n == 0) break;
            for (int i = 0; i < n; i++) buffer.Add(buf[i]);

            while (buffer.Count >= 2)
            {
                byte b0 = buffer[0], b1 = buffer[1];
                bool fin = (b0 & 0x80) != 0;
                byte opcode = (byte)(b0 & 0x0F);
                bool masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7F;
                int pos = 2;
                bool incomplete = false;
                if (len == 126)
                {
                    if (buffer.Count < 4) { incomplete = true; }
                    else { len = (buffer[2] << 8) | buffer[3]; pos = 4; }
                }
                else if (len == 127)
                {
                    if (buffer.Count < 10) incomplete = true;
                    else
                    {
                        ulong ul = 0;
                        for (int i = 0; i < 8; i++) ul = (ul << 8) | buffer[2 + i];
                        len = (long)ul; pos = 10;
                    }
                }
                int maskLen = masked ? 4 : 0;
                if (incomplete || buffer.Count < pos + maskLen + len) break;

                byte[] mask = masked ? buffer.Skip(pos).Take(4).ToArray() : null;
                var payload = new byte[len];
                for (long i = 0; i < len; i++)
                {
                    byte b = buffer[pos + maskLen + (int)i];
                    if (masked) b = (byte)(b ^ mask[i % 4]);
                    payload[i] = b;
                }
                buffer.RemoveRange(0, pos + maskLen + (int)len);

                if (opcode == 8) return;
                if (opcode == 9) { await conn.SendFrameAsync(10, payload); continue; }
                if (opcode == 10) continue;
                if (opcode == 1 || opcode == 0)
                {
                    if (opcode == 1) { conn.Frag.Clear(); conn.FragActive = true; }
                    if (!conn.FragActive) continue;
                    conn.Frag.AddRange(payload);
                    if (fin)
                    {
                        var text = Encoding.UTF8.GetString(conn.Frag.ToArray());
                        conn.Frag.Clear(); conn.FragActive = false;
                        await HandleMessageAsync(conn, text);
                    }
                }
            }
        }
    }

    static string GetStr(JsonElement obj, string name, string def = null)
    {
        if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString() ?? def;
        return def;
    }
    static int GetInt(JsonElement obj, string name, int def)
    {
        if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        return def;
    }
    static string SanitizeName(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length > 16) name = name.Substring(0, 16);
        return name.Length == 0 ? "Player" : name;
    }
    static string NormalizeMode(string mode)
    {
        mode = (mode ?? "").Trim().ToLowerInvariant();
        return Modes.Contains(mode) ? mode : "classic";
    }
    static string NormalizeCode(string code)
    {
        // Accept codes typed with spaces/dashes/lowercase, and map common confusables
        // (codes themselves never contain I/L/O/0/1, so this can't collide with a real code).
        var sb = new StringBuilder();
        foreach (var ch in (code ?? "").ToUpperInvariant())
        {
            if (ch >= 'A' && ch <= 'Z' || ch >= '2' && ch <= '9')
            {
                sb.Append(ch == 'O' ? 'Q' : ch == 'I' || ch == 'L' ? 'J' : ch);
            }
            else if (ch == '0') sb.Append('Q');
            else if (ch == '1') sb.Append('J');
        }
        var s = sb.ToString();
        return s.Length > 5 ? s.Substring(0, 5) : s;
    }
    int QueuePositionLocked(Conn conn)
    {
        int pos = 0;
        foreach (var c in Queue)
        {
            if (c.QueueMode == conn.QueueMode && c.QueueTable == conn.QueueTable && c.QueueBrutal == conn.QueueBrutal && c.RoomCode == null) pos++;
            if (c == conn) return Math.Max(1, pos);
        }
        return Math.Max(1, pos);
    }
    /* Drops stale queue entries (idle >2min or waiting >15min) and dead empty/stale rooms.
       Returns queued-position updates to send after the lock is released. Caller holds Gate. */
    List<(Conn, Dictionary<string, object>)> PruneStaleLocked(DateTime now)
    {
        var sends = new List<(Conn, Dictionary<string, object>)>();
        for (int i = Queue.Count - 1; i >= 0; i--)
        {
            var c = Queue[i];
            if (c.RoomCode != null || (now - c.LastSeen).TotalMinutes > 2 || (now - c.QueueSince).TotalMinutes > 15)
            {
                Queue.RemoveAt(i);
                c.QueueMode = null; c.LastQueuePos = 0;
            }
        }
        foreach (var code in Rooms.Keys.ToList())
        {
            var r = Rooms[code];
            if (r.Clients.Count == 0 || (!r.Started && (now - r.CreatedAt).TotalHours > 6))
            {
                foreach (var c in r.Clients) c.RoomCode = null;
                Rooms.Remove(code);
            }
        }
        foreach (var c in Queue)
        {
            if (c.QueueMode == null) continue;
            var pos = QueuePositionLocked(c);
            if (pos != c.LastQueuePos)
            {
                c.LastQueuePos = pos;
                sends.Add((c, new Dictionary<string, object>
                {
                    ["t"] = "queued", ["mode"] = c.QueueMode, ["tableSize"] = c.QueueTable,
                    ["brutal"] = c.QueueBrutal, ["position"] = pos, ["queueSize"] = Queue.Count
                }));
            }
        }
        return sends;
    }
    static Dictionary<string, object> RoomObj(Room r)
    {
        return new Dictionary<string, object>
        {
            ["code"] = r.Code,
            ["mode"] = r.Mode,
            ["tableSize"] = r.TableSize,
            ["brutal"] = r.Brutal,
            ["hostId"] = r.HostId,
            ["started"] = r.Started,
            ["spectators"] = r.Spectators,
            ["clients"] = r.Clients.Select(c => new Dictionary<string, object> { ["clientId"] = c.Id, ["name"] = c.Name }).ToList()
        };
    }
    static Task BroadcastLobbyAsync(List<Conn> targets, Room room)
    {
        var msg = new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(room) };
        return Task.WhenAll(targets.Select(c => c.SendJsonAsync(msg)));
    }

    // removes conn from queue/room under lock; returns messages to send after lock released
    List<(Conn, Dictionary<string, object>)> RemoveFromRoomLocked(Conn conn, bool announce)
    {
        var sends = new List<(Conn, Dictionary<string, object>)>();
        Queue.Remove(conn);
        conn.QueueMode = null; conn.QueueBrutal = false; conn.LastQueuePos = 0;
        if (conn.RoomCode == null) return sends;
        if (!Rooms.TryGetValue(conn.RoomCode, out var room)) { conn.RoomCode = null; return sends; }
        var wasHost = room.HostId == conn.Id;
        room.Clients.Remove(conn);
        conn.RoomCode = null;
        if (room.Started)
        {
            if (wasHost)
            {
                Rooms.Remove(room.Code);
                foreach (var c in room.Clients.ToList()) c.RoomCode = null;
                foreach (var c in room.Clients)
                    sends.Add((c, new Dictionary<string, object> { ["t"] = "host_left", ["clientId"] = conn.Id }));
            }
            else if (announce)
            {
                foreach (var c in room.Clients)
                    sends.Add((c, new Dictionary<string, object> { ["t"] = "peer_left", ["clientId"] = conn.Id }));
            }
        }
        else
        {
            if (room.Clients.Count == 0) Rooms.Remove(room.Code);
            else
            {
                if (wasHost) room.HostId = room.Clients[0].Id;
                if (announce)
                {
                    foreach (var c in room.Clients)
                        sends.Add((c, new Dictionary<string, object> { ["t"] = "peer_left", ["clientId"] = conn.Id }));
                    var lobby = new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(room) };
                    foreach (var c in room.Clients) sends.Add((c, lobby));
                }
            }
        }
        return sends;
    }
    async Task FlushAsync(List<(Conn, Dictionary<string, object>)> sends)
    {
        foreach (var (c, m) in sends) await c.SendJsonAsync(m);
    }

    Room NewRoomLocked(string mode, int table, bool brutal, Conn host)
    {
        string code;
        do
        {
            code = string.Concat(Enumerable.Range(0, 5).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]));
        } while (Rooms.ContainsKey(code));
        var room = new Room { Code = code, Mode = NormalizeMode(mode), TableSize = table, Brutal = brutal, HostId = host.Id };
        Rooms[code] = room;
        return room;
    }
    void AddToRoomLocked(Conn conn, Room room)
    {
        Queue.Remove(conn);
        conn.QueueMode = null; conn.QueueBrutal = false; conn.LastQueuePos = 0;
        conn.RoomCode = room.Code;
        room.Clients.Add(conn);
    }

    async Task HandleMessageAsync(Conn conn, string text)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(text).RootElement.Clone(); }
        catch { return; }
        var t = GetStr(root, "t", "");
        lock (Gate) conn.LastSeen = DateTime.UtcNow;
        try
        {
            if (t == "hello")
            {
                var name = SanitizeName(GetStr(root, "name", "Player"));
                var avCol = GetStr(root, "avatarColor", null);
                var avFace = GetInt(root, "avatarFace", -1);
                lock (Gate)
                {
                    conn.Name = name;
                    if (!string.IsNullOrEmpty(avCol) && AvatarPalette.Contains(avCol)) conn.AvatarColor = avCol;
                    if (avFace >= 0) conn.AvatarFace = Math.Clamp(avFace, 0, 3);
                }
                await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "welcome", ["id"] = conn.Id, ["name"] = name });
            }
            else if (t == "ping")
            {
                await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "pong" });
            }
            else if (t == "list_rooms")
            {
                List<object> list;
                lock (Gate)
                {
                    var dels = PruneStaleLocked(DateTime.UtcNow);
                    _ = FlushAsync(dels);
                    var now = DateTime.UtcNow;
                    list = Rooms.Values.Select(r =>
                    {
                        var hostName = ById.TryGetValue(r.HostId, out var hc) ? hc.Name : "?";
                        return (object)new Dictionary<string, object>
                        {
                            ["code"] = r.Code,
                            ["mode"] = r.Mode,
                            ["tableSize"] = r.TableSize,
                            ["brutal"] = r.Brutal,
                            ["players"] = r.Clients.Select(c => c.Name).ToList(),
                            ["playerCount"] = r.Started ? r.PlayerCount : r.Clients.Count,
                            ["spectators"] = r.Spectators,
                            ["ageSec"] = (int)(now - r.CreatedAt).TotalSeconds,
                            ["host"] = hostName,
                            ["hostId"] = r.HostId,
                            ["started"] = r.Started,
                            ["joinable"] = !r.Started && r.Clients.Count < r.TableSize
                        };
                    }).ToList();
                }
                await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "rooms", ["rooms"] = list });
            }
            else if (t == "find_match")
            {
                var mode = NormalizeMode(GetStr(root, "mode", "classic"));
                var table = Math.Clamp(GetInt(root, "tableSize", 4), 3, 12);
                var brutal = root.TryGetProperty("brutal", out var bv) && bv.ValueKind == JsonValueKind.True;
                List<(Conn, Dictionary<string, object>)> sends;
                Dictionary<string, object> reply = null;
                lock (Gate)
                {
                    sends = PruneStaleLocked(DateTime.UtcNow);
                    sends.AddRange(RemoveFromRoomLocked(conn, false));
                    // 1) Open lobby with identical preferences and a free seat?
                    var room = Rooms.Values.FirstOrDefault(r => !r.Started && r.Mode == mode && r.TableSize == table && r.Brutal == brutal && r.Clients.Count < r.TableSize);
                    if (room != null)
                    {
                        AddToRoomLocked(conn, room);
                        var lobby = new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(room) };
                        foreach (var c in room.Clients) sends.Add((c, lobby));
                    }
                    else
                    {
                        // 2) Oldest queued waiter with identical preferences -> new room, waiter hosts.
                        var waiter = Queue.Where(c => c.QueueMode == mode && c.QueueTable == table && c.QueueBrutal == brutal && c.Id != conn.Id && c.RoomCode == null)
                            .OrderBy(c => c.QueueSince).FirstOrDefault();
                        if (waiter != null)
                        {
                            Queue.Remove(waiter);
                            var r = NewRoomLocked(mode, table, brutal, waiter);
                            AddToRoomLocked(waiter, r);
                            AddToRoomLocked(conn, r);
                            var lobby = new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(r) };
                            foreach (var c in r.Clients) sends.Add((c, lobby));
                        }
                        else
                        {
                            // 3) Enqueue (re-requests update preferences in place; no duplicates).
                            if (conn.QueueMode == null) conn.QueueSince = DateTime.UtcNow;
                            conn.QueueMode = mode; conn.QueueTable = table; conn.QueueBrutal = brutal;
                            if (!Queue.Contains(conn)) Queue.Add(conn);
                            var pos = QueuePositionLocked(conn);
                            conn.LastQueuePos = pos;
                            reply = new Dictionary<string, object>
                            {
                                ["t"] = "queued", ["mode"] = mode, ["tableSize"] = table, ["brutal"] = brutal,
                                ["position"] = pos, ["queueSize"] = Queue.Count
                            };
                        }
                    }
                }
                await FlushAsync(sends);
                if (reply != null) await conn.SendJsonAsync(reply);
            }
            else if (t == "cancel_queue")
            {
                lock (Gate)
                {
                    Queue.Remove(conn);
                    conn.QueueMode = null; conn.QueueBrutal = false; conn.LastQueuePos = 0;
                }
                await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "queue_left" });
            }
            else if (t == "create_room")
            {
                var mode = NormalizeMode(GetStr(root, "mode", "classic"));
                var table = Math.Clamp(GetInt(root, "tableSize", 4), 3, 12);
                var brutal = root.TryGetProperty("brutal", out var bv) && bv.ValueKind == JsonValueKind.True;
                List<(Conn, Dictionary<string, object>)> sends;
                lock (Gate)
                {
                    sends = RemoveFromRoomLocked(conn, false);
                    var room = NewRoomLocked(mode, table, brutal, conn);
                    AddToRoomLocked(conn, room);
                    sends.Add((conn, new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(room) }));
                }
                await FlushAsync(sends);
            }
            else if (t == "join_room")
            {
                var code = NormalizeCode(GetStr(root, "code", "") ?? "");
                bool spectate = root.TryGetProperty("spectate", out var spv) && spv.ValueKind == JsonValueKind.True;
                List<(Conn, Dictionary<string, object>)> sends;
                string error = null;
                lock (Gate)
                {
                    sends = RemoveFromRoomLocked(conn, false);
                    if (!Rooms.TryGetValue(code, out var room)) error = string.IsNullOrEmpty(code) ? "Enter a room code (5 letters/numbers)." : $"No room with code {code}.";
                    else if (room.Started && spectate)
                    {
                        AddToRoomLocked(conn, room);
                        var gs = new Dictionary<string, object>
                        {
                            ["t"] = "game_start", ["mode"] = room.Mode, ["tableSize"] = room.TableSize, ["brutal"] = room.Brutal,
                            ["seats"] = room.Seats, ["room"] = RoomObj(room), ["spectator"] = true
                        };
                        sends.Add((conn, gs));
                        if (ById.TryGetValue(room.HostId, out var hostConn))
                            sends.Add((hostConn, new Dictionary<string, object> { ["t"] = "spectator_joined", ["clientId"] = conn.Id }));
                    }
                    else if (room.Started) error = "That game has already started — spectate instead!";
                    else if (room.Clients.Count >= room.TableSize) error = "That room is full.";
                    else
                    {
                        AddToRoomLocked(conn, room);
                        var lobby = new Dictionary<string, object> { ["t"] = "lobby", ["room"] = RoomObj(room) };
                        foreach (var c in room.Clients) sends.Add((c, lobby));
                    }
                }
                await FlushAsync(sends);
                if (error != null) await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "error", ["msg"] = error });
            }
            else if (t == "start_game")
            {
                List<(Conn, Dictionary<string, object>)> sends = new();
                string error = null;
                lock (Gate)
                {
                    if (conn.RoomCode == null || !Rooms.TryGetValue(conn.RoomCode, out var room)) error = "You are not in a room.";
                    else if (room.HostId != conn.Id) error = "Only the host can start the game.";
                    else if (room.Started) error = "Game already started.";
                    else
                    {
                        room.Started = true;
                        room.PlayerCount = room.Clients.Count;
                        var seats = room.Clients.Select((c, i) => (object)new Dictionary<string, object>
                            { ["clientId"] = c.Id, ["name"] = c.Name, ["seat"] = i, ["avatarColor"] = c.AvatarColor, ["avatarFace"] = c.AvatarFace }).ToList();
                        room.Seats = seats;
                        var msg = new Dictionary<string, object>
                        {
                            ["t"] = "game_start", ["mode"] = room.Mode, ["tableSize"] = room.TableSize, ["brutal"] = room.Brutal,
                            ["seats"] = seats, ["room"] = RoomObj(room)
                        };
                        foreach (var c in room.Clients) sends.Add((c, msg));
                    }
                }
                await FlushAsync(sends);
                if (error != null) await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "error", ["msg"] = error });
            }
            else if (t == "relay")
            {
                var to = GetStr(root, "to", "all");
                var payloadRaw = root.TryGetProperty("payload", out var pv) ? pv.GetRawText() : "{}";
                var msgText = $"{{\"t\":\"relay\",\"from\":\"{conn.Id}\",\"payload\":{payloadRaw}}}";
                List<Conn> targets = new();
                lock (Gate)
                {
                    if (conn.RoomCode != null && Rooms.TryGetValue(conn.RoomCode, out var room))
                    {
                        if (to == "all") targets = room.Clients.Where(c => c.Id != conn.Id).ToList();
                        else if (to == "host")
                        {
                            var h = room.Clients.FirstOrDefault(c => c.Id == room.HostId);
                            if (h != null && h.Id != conn.Id) targets.Add(h);
                        }
                        else
                        {
                            var dest = room.Clients.FirstOrDefault(c => c.Id == to);
                            if (dest != null) targets.Add(dest);
                        }
                    }
                }
                foreach (var c in targets)
                {
                    try { await c.SendTextAsync(msgText); } catch { }
                }
            }
            else if (t == "leave")
            {
                List<(Conn, Dictionary<string, object>)> sends;
                lock (Gate) sends = RemoveFromRoomLocked(conn, true);
                await FlushAsync(sends);
                await conn.SendJsonAsync(new Dictionary<string, object> { ["t"] = "left" });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("message error: " + ex.Message);
        }
    }

    void Cleanup(Conn conn)
    {
        List<(Conn, Dictionary<string, object>)> sends;
        lock (Gate)
        {
            ById.Remove(conn.Id);
            sends = RemoveFromRoomLocked(conn, true);
        }
        _ = FlushAsync(sends);
    }
}
