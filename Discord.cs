// Discord VIP messages and call status, through Discord's official local interface and your own Discord app.
// Read-only in use: it never sends messages or changes anything in Discord. Messages are kept in memory only.
// The chats it follows are your direct messages with the VIPs you pick, and no others.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Data.Json;

class VipMessage { public string Id, Name, Username, Where, Text, MessageId, Channel; public bool MaybeDm; public DateTime At; }
class CallMember { public string Id, Name; public bool Muted, Speaking; }

class DiscordView
{
    public List<VipMessage> Messages = new List<VipMessage>(); // latest from each VIP, newest first
    public List<VipMessage> Recent = new List<VipMessage>();   // recent senders, for choosing VIPs
    public List<KeyValuePair<string, string>> Vips = new List<KeyValuePair<string, string>>(); // key, display name
    public bool InCall, Muted, Deafened, Linked, CanReadDms;
    public string Channel = "", Status = "";
    public List<CallMember> Members = new List<CallMember>();
}

class DiscordClient
{
    const string Redirect = "http://localhost";
    static readonly string[] Scopes = { "identify", "rpc", "rpc.notifications.read", "messages.read" };
    static readonly string[] CallEvents = { "VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE", "SPEAKING_START", "SPEAKING_STOP" };
    static readonly string[] DmEvents = { "MESSAGE_CREATE", "MESSAGE_UPDATE", "MESSAGE_DELETE" };
    const int MaxRecent = 10;
    internal static string PipeName = "discord-ipc-0"; // changed only by the tests

    readonly Action changed; // may be called from any thread
    readonly string tokenFile, vipFile, appFile;
    volatile string appId; // your own Discord app's Application ID: not a secret, but each person needs their own
    readonly object gate = new object(), sending = new object();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    volatile bool stopping, connectRequested;
    volatile NamedPipeClientStream pipe;

    // Everything below is guarded by gate.
    readonly Dictionary<string, string> vips = new Dictionary<string, string>(); // account ID, or "@username" until first seen -> name
    readonly List<VipMessage> recent = new List<VipMessage>();
    readonly Dictionary<string, VipMessage> latest = new Dictionary<string, VipMessage>();
    readonly Dictionary<string, string> dms = new Dictionary<string, string>();     // VIP account ID -> their direct message chat
    readonly Dictionary<string, string> lookups = new Dictionary<string, string>(); // chat being checked -> VIP account ID
    readonly Dictionary<string, string> cleared = new Dictionary<string, string>(); // VIP account ID -> message clicked away
    readonly List<CallMember> members = new List<CallMember>();
    string selfId, callId, callName = "", status = "", access, refresh, verifier;
    DateTime expires;
    bool muted, deafened, refreshed, authenticated, asked, canReadDms;

    public DiscordClient(string folder, Action changed)
    {
        this.changed = changed;
        tokenFile = Path.Combine(folder, "StatsWidget.discord.dat");
        vipFile = Path.Combine(folder, "StatsWidget.vips.txt");
        appFile = Path.Combine(folder, "StatsWidget.discord-app.txt");
        try { appId = AsAppId(File.ReadAllText(appFile)); }
        catch (IOException) { } // not set up yet
        catch (UnauthorizedAccessException) { }
        LoadVips();
        LoadTokens();
    }

    public bool HasApp { get { return appId != null; } }

    // Returns false if this can't be an Application ID.
    public bool SetApp(string id)
    {
        id = AsAppId(id);
        if (id == null) return false;
        appId = id;
        try { File.WriteAllText(appFile, id); }
        catch (IOException) { } // asked for again next time
        catch (UnauthorizedAccessException) { }
        return true;
    }

    static string AsAppId(string text)
    {
        text = text.Trim();
        return Regex.IsMatch(text, "^[0-9]{17,20}$") ? text : null;
    }

    public void Start()
    {
        Thread t = new Thread(Run);
        t.IsBackground = true;
        t.Name = "Discord";
        t.Start();
    }

    public void Stop() { stopping = true; wake.Set(); ClosePipe(); }

    // Shows Discord's own approval pop-up.
    public void Connect()
    {
        lock (gate) status = "Waiting for your approval in Discord";
        connectRequested = true;
        wake.Set();
        ClosePipe();
        changed();
    }

    // Cancels the widget's access with Discord and deletes the saved sign-in.
    public void Disconnect()
    {
        string token;
        lock (gate) { token = refresh; ForgetTokens(); status = ""; recent.Clear(); latest.Clear(); cleared.Clear(); lookups.Clear(); }
        connectRequested = false;
        ClosePipe();
        changed();
        if (token == null) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try { Post("https://discord.com/api/oauth2/token/revoke", new NameValueCollection { { "client_id", appId }, { "token", token } }); }
            catch (WebException) { lock (gate) status = "Also remove it in Discord: Settings > Authorised Apps"; changed(); }
        });
    }

    public DiscordView Snapshot()
    {
        lock (gate)
        {
            DiscordView v = new DiscordView { InCall = callId != null, Channel = callName, Muted = muted, Deafened = deafened, Linked = refresh != null, CanReadDms = canReadDms, Status = status };
            foreach (KeyValuePair<string, VipMessage> m in latest) v.Messages.Add(m.Value);
            v.Messages.Sort((a, b) => b.At.CompareTo(a.At));
            v.Recent.AddRange(recent);
            v.Vips.AddRange(vips);
            foreach (CallMember m in members) v.Members.Add(new CallMember { Id = m.Id, Name = m.Name, Muted = m.Muted, Speaking = m.Speaking });
            return v;
        }
    }

    // ---- VIPs ----

    public void AddVip(string id, string name)
    {
        VipMessage m;
        lock (gate)
        {
            vips[id] = name;
            m = recent.Find(r => r.Id == id);
            if (m != null) latest[id] = m;
            SaveVips();
        }
        changed();
        if (m != null && m.MaybeDm) Later(delegate { CheckDm(id, m.Channel); });
    }

    public void AddVipByUsername(string username)
    {
        string u = username.Trim().TrimStart('@').ToLowerInvariant();
        if (u.Length == 0) return;
        VipMessage seen;
        lock (gate) seen = recent.Find(r => r.Username.ToLowerInvariant() == u);
        if (seen != null) AddVip(seen.Id, seen.Name); else AddVip("@" + u, u);
    }

    public void RemoveVip(string key)
    {
        string dm;
        lock (gate)
        {
            dms.TryGetValue(key, out dm);
            dms.Remove(key);
            cleared.Remove(key);
            vips.Remove(key);
            latest.Remove(key);
            SaveVips();
        }
        changed();
        if (dm != null) Later(delegate { Subscriptions("UNSUBSCRIBE", DmEvents, dm); });
    }

    public void Dismiss(string id)
    {
        lock (gate)
        {
            VipMessage m;
            if (latest.TryGetValue(id, out m)) cleared[id] = m.MessageId;
            latest.Remove(id);
        }
        changed();
    }

    // Sends from the window's side without making it wait.
    void Later(Action send)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            bool ready;
            lock (gate) ready = authenticated;
            try { if (ready) send(); }
            catch (Exception) { } // Discord just closed: sorted out when it reconnects
        });
    }

    void LoadVips()
    {
        try
        {
            foreach (string line in File.ReadAllLines(vipFile))
            {
                string[] p = line.Split(new[] { '|' }, 2);
                if (p.Length != 2 || p[0] == "") continue;
                string[] key = p[0][0] == '@' ? new[] { p[0] } : p[0].Split(':'); // account ID, then their chat once known
                vips[key[0]] = p[1];
                if (key.Length == 2) dms[key[0]] = key[1];
            }
        }
        catch (IOException) { } // none chosen yet
        catch (UnauthorizedAccessException) { }
    }

    void SaveVips()
    {
        List<string> lines = new List<string>();
        foreach (KeyValuePair<string, string> v in vips) lines.Add(v.Key + (dms.ContainsKey(v.Key) ? ":" + dms[v.Key] : "") + "|" + OneLine(v.Value));
        try { File.WriteAllLines(vipFile, lines.ToArray()); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---- Connection ----

    void Run()
    {
        int wait = 5;
        while (!stopping)
        {
            bool linked;
            lock (gate) linked = refresh != null;
            if (appId == null || (!linked && !connectRequested)) { wake.WaitOne(); continue; }
            lock (gate) authenticated = false;
            try { Session(); }
            catch (Exception) { } // Discord closed, or a network problem: try again shortly
            finally { ClosePipe(); }
            lock (gate)
            {
                if (authenticated) wait = 5;
                if (asked) // never repeat the approval pop-up by itself
                {
                    asked = connectRequested = false;
                    if (refresh == null && status.StartsWith("Waiting")) status = "Approval wasn't completed";
                }
                LeaveCall();
            }
            changed();
            if (stopping) return;
            wake.WaitOne(wait * 1000);
            wait = Math.Min(30, wait * 2);
        }
    }

    void ClosePipe()
    {
        NamedPipeClientStream p = pipe;
        if (p != null) p.Dispose();
    }

    void Session()
    {
        pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(50); // fails at once if Discord isn't running
        JsonObject hello = new JsonObject();
        hello.SetNamedValue("v", JsonValue.CreateNumberValue(1));
        hello.SetNamedValue("client_id", JsonValue.CreateStringValue(appId));
        Send(0, hello.Stringify());
        while (!stopping)
        {
            bool settled;
            lock (gate) settled = authenticated;
            int op;
            string text = Receive(settled ? Timeout.Infinite : 120000, out op);
            if (op == 3) Send(4, text);
            else if (op == 2)
            {
                if (connectRequested && Number(JsonObject.Parse(text), "code") == 4000) // unknown Application ID: ask for it again
                {
                    connectRequested = false;
                    appId = null;
                    lock (gate) status = "Application ID not recognised";
                }
                throw new IOException("Discord closed the connection");
            }
            else if (op == 1) Handle(JsonObject.Parse(text));
        }
    }

    void Send(int op, string json)
    {
        if (pipe == null) return;
        byte[] body = Encoding.UTF8.GetBytes(json), all = new byte[8 + body.Length];
        BitConverter.GetBytes(op).CopyTo(all, 0);
        BitConverter.GetBytes(body.Length).CopyTo(all, 4);
        body.CopyTo(all, 8);
        lock (sending) if (!pipe.WriteAsync(all, 0, all.Length).Wait(10000)) throw new TimeoutException();
    }

    string Receive(int timeout, out int op)
    {
        byte[] head = ReadExactly(8, timeout);
        op = BitConverter.ToInt32(head, 0);
        int length = BitConverter.ToInt32(head, 4);
        if (length < 0 || length > 16 * 1024 * 1024) throw new InvalidDataException();
        return Encoding.UTF8.GetString(ReadExactly(length, 10000));
    }

    byte[] ReadExactly(int count, int timeout)
    {
        byte[] b = new byte[count];
        for (int got = 0; got < count; )
        {
            System.Threading.Tasks.Task<int> t = pipe.ReadAsync(b, got, count - got);
            if (!t.Wait(timeout)) throw new TimeoutException();
            if (t.Result == 0) throw new EndOfStreamException();
            got += t.Result;
        }
        return b;
    }

    void Command(string cmd, string evt, JsonObject args)
    {
        JsonObject o = new JsonObject();
        o.SetNamedValue("cmd", JsonValue.CreateStringValue(cmd));
        if (evt != null) o.SetNamedValue("evt", JsonValue.CreateStringValue(evt));
        o.SetNamedValue("args", args ?? new JsonObject());
        o.SetNamedValue("nonce", JsonValue.CreateStringValue(Guid.NewGuid().ToString()));
        Send(1, o.Stringify());
    }

    void Subscriptions(string cmd, string[] events, string channel)
    {
        foreach (string e in events) Command(cmd, e, ChannelArg(channel));
    }

    static JsonObject ChannelArg(string channel)
    {
        JsonObject a = new JsonObject();
        a.SetNamedValue("channel_id", JsonValue.CreateStringValue(channel));
        return a;
    }

    // ---- Messages from Discord ----

    internal void Handle(JsonObject m)
    {
        string cmd = Str(m, "cmd"), evt = Str(m, "evt");
        JsonObject data = Obj(m, "data");
        if (evt == "ERROR") { HandleError(cmd); return; }
        switch (cmd == "DISPATCH" ? evt : cmd)
        {
            case "READY":
                if (connectRequested) Authorize(); else { RefreshIfOld(); Authenticate(); }
                return;
            case "AUTHORIZE":
                connectRequested = false;
                lock (gate) asked = false;
                try { GetTokens(new NameValueCollection { { "grant_type", "authorization_code" }, { "code", Str(data, "code") }, { "code_verifier", verifier }, { "redirect_uri", Redirect } }); }
                catch (WebException) { lock (gate) status = "Sign-in failed: check the app's OAuth2 settings"; throw; }
                Authenticate();
                return;
            case "AUTHENTICATE":
                List<string> follow = new List<string>();
                lock (gate)
                {
                    selfId = Str(Obj(data, "user"), "id");
                    authenticated = true;
                    refreshed = false;
                    status = "";
                    canReadDms = false;
                    foreach (IJsonValue v in Items(data, "scopes")) if (v.ValueType == JsonValueType.String && v.GetString() == "messages.read") canReadDms = true;
                    if (canReadDms) follow.AddRange(dms.Values);
                }
                Command("SUBSCRIBE", "NOTIFICATION_CREATE", null);
                Command("SUBSCRIBE", "VOICE_CHANNEL_SELECT", null);
                Command("SUBSCRIBE", "VOICE_SETTINGS_UPDATE", null);
                Command("GET_VOICE_SETTINGS", null, null);
                Command("GET_SELECTED_VOICE_CHANNEL", null, null);
                foreach (string c in follow)
                {
                    Subscriptions("SUBSCRIBE", DmEvents, c);
                    Command("GET_CHANNEL", null, ChannelArg(c));
                }
                break;
            case "NOTIFICATION_CREATE":
                VipMessage n;
                lock (gate) n = Notification(data);
                if (n != null && n.MaybeDm) CheckDm(n.Id, n.Channel);
                break;
            case "GET_CHANNEL": ReadDm(data); break;
            case "MESSAGE_CREATE":
                lock (gate)
                {
                    string vip = DmOwner(Str(data, "channel_id"));
                    if (vip == null || Str(Obj(Obj(data, "message"), "author"), "id") != vip) return; // includes your own replies
                    ShowDm(vip, Obj(data, "message"));
                }
                break;
            case "MESSAGE_UPDATE":
            case "MESSAGE_DELETE":
                string chat = Str(data, "channel_id");
                lock (gate)
                {
                    string vip = DmOwner(chat);
                    if (vip == null || !latest.ContainsKey(vip) || latest[vip].MessageId != Str(Obj(data, "message"), "id")) return;
                    if (evt == "MESSAGE_DELETE") latest.Remove(vip);
                }
                Command("GET_CHANNEL", null, ChannelArg(chat)); // show the edited text, or the message before it
                break;
            case "GET_VOICE_SETTINGS":
            case "VOICE_SETTINGS_UPDATE":
                lock (gate) { muted = Flag(data, "mute", muted); deafened = Flag(data, "deaf", deafened); }
                break;
            case "VOICE_CHANNEL_SELECT":
                if (Str(data, "channel_id") == null) SetCall(null); else Command("GET_SELECTED_VOICE_CHANNEL", null, null);
                break;
            case "GET_SELECTED_VOICE_CHANNEL": SetCall(data); break;
            case "VOICE_STATE_CREATE":
            case "VOICE_STATE_UPDATE": lock (gate) SetMember(data); break;
            case "VOICE_STATE_DELETE":
                string gone = Str(Obj(data, "user"), "id");
                lock (gate) members.RemoveAll(x => x.Id == gone);
                break;
            case "SPEAKING_START":
            case "SPEAKING_STOP":
                string who = Str(data, "user_id");
                lock (gate)
                {
                    CallMember s = members.Find(x => x.Id == who);
                    if (s != null) s.Speaking = evt == "SPEAKING_START";
                }
                break;
            default: return;
        }
        changed();
    }

    void HandleError(string cmd)
    {
        if (cmd == "AUTHORIZE")
        {
            connectRequested = false;
            lock (gate) status = "Discord approval was declined";
        }
        else if (cmd == "AUTHENTICATE")
        {
            bool retry;
            lock (gate) { retry = !refreshed; refreshed = true; }
            if (retry) { Refresh(); Authenticate(); return; }
            lock (gate) { ForgetTokens(); status = "Sign-in expired: connect Discord again"; }
        }
        else return;
        changed();
        throw new IOException("Not signed in");
    }

    VipMessage Notification(JsonObject data)
    {
        JsonObject message = Obj(data, "message"), author = Obj(message, "author");
        string id = Str(author, "id"), username = Str(author, "username") ?? "", title = OneLine(Str(data, "title") ?? "");
        if (id == null || id == selfId || Flag(message, "blocked", false)) return null;
        Match where = Regex.Match(title, @"\((#[^)]*)\)$");
        VipMessage m = new VipMessage
        {
            Id = id, Username = username, Name = OneLine(Str(message, "nick") ?? Str(author, "global_name") ?? username),
            Where = where.Success ? where.Groups[1].Value : "", Text = Words(message, Str(data, "body")), At = SentAt(Str(message, "id")),
            MessageId = Str(message, "id"), Channel = Str(data, "channel_id")
        };
        // Server and group titles end in "(place)". Discord confirms the rest before anything is followed.
        m.MaybeDm = m.Channel != null && (title == m.Name || title == username || !title.EndsWith(")"));
        recent.RemoveAll(r => r.Id == id);
        recent.Insert(0, m);
        if (recent.Count > MaxRecent) recent.RemoveAt(MaxRecent);

        string byName = "@" + username.ToLowerInvariant();
        bool wasName = vips.Remove(byName); // first sighting: remember the account itself from now on
        if (!wasName && !vips.ContainsKey(id)) return m;
        if (wasName || vips[id] != m.Name) { vips[id] = m.Name; SaveVips(); }
        Show(m);
        return m;
    }

    void Show(VipMessage m)
    {
        VipMessage old;
        if (m.MessageId != null && cleared.ContainsKey(m.Id) && cleared[m.Id] == m.MessageId) return;
        if (latest.TryGetValue(m.Id, out old) && old.At > m.At) return;
        latest[m.Id] = m;
    }

    // ---- Direct messages with VIPs ----

    string DmOwner(string channel)
    {
        foreach (KeyValuePair<string, string> d in dms) if (d.Value == channel) return d.Key;
        return null;
    }

    // Asks Discord whether a VIP's notification came from a direct message chat.
    void CheckDm(string vip, string channel)
    {
        lock (gate)
        {
            if (!canReadDms || !vips.ContainsKey(vip) || dms.ContainsKey(vip)) return;
            lookups[channel] = vip;
        }
        Command("GET_CHANNEL", null, ChannelArg(channel));
    }

    void ReadDm(JsonObject channel)
    {
        string id = Str(channel, "id"), vip;
        bool isNew;
        if (id == null) return;
        lock (gate)
        {
            isNew = lookups.TryGetValue(id, out vip);
            lookups.Remove(id);
            if (Number(channel, "type") != 1) return; // a server channel or group: never followed
            if (!isNew) vip = DmOwner(id);
            if (vip == null || !vips.ContainsKey(vip)) return;
            if (isNew) { dms[vip] = id; SaveVips(); }
            JsonObject newest = null;
            foreach (IJsonValue v in Items(channel, "messages"))
            {
                if (v.ValueType != JsonValueType.Object) continue;
                JsonObject o = v.GetObject();
                if (Str(Obj(o, "author"), "id") == vip && Number(o, "type") != 6 && (newest == null || SentAt(Str(o, "id")) > SentAt(Str(newest, "id")))) newest = o;
            }
            if (newest != null) ShowDm(vip, newest);
        }
        if (isNew) Subscriptions("SUBSCRIBE", DmEvents, id);
    }

    void ShowDm(string vip, JsonObject message)
    {
        if (Number(message, "type") == 6) return; // "pinned a message"
        Show(new VipMessage { Id = vip, Name = vips[vip], Username = "", Where = "", Text = Words(message, null), MessageId = Str(message, "id"), At = SentAt(Str(message, "id")) });
    }

    static string Words(JsonObject message, string body)
    {
        string text = string.IsNullOrWhiteSpace(body) ? Str(message, "content") ?? "" : body;
        text = Regex.Replace(text, @"<a?(:\w+:)\d+>", "$1"); // custom emoji
        text = OneLine(Regex.Replace(text, @"<@!?\d+>", "@mention"));
        if (text == "") text = Number(message, "type") == 3 ? "Called you" : "Sent an attachment";
        return text.Length > 300 ? text.Substring(0, 300) : text;
    }

    // Discord message IDs contain the time they were sent.
    static DateTime SentAt(string id)
    {
        ulong n;
        return ulong.TryParse(id, out n) ? new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(n >> 22) : DateTime.UtcNow;
    }

    void SetCall(JsonObject channel)
    {
        string old, now = Str(channel, "id");
        lock (gate)
        {
            old = callId;
            if (old != now) LeaveCall();
            if (now != null)
            {
                callId = now;
                callName = OneLine(Str(channel, "name") ?? "");
                if (callName == "") callName = "Call";
                members.Clear();
                foreach (IJsonValue v in Items(channel, "voice_states"))
                    if (v.ValueType == JsonValueType.Object) SetMember(v.GetObject());
            }
        }
        if (old == now) return;
        if (old != null) Subscriptions("UNSUBSCRIBE", CallEvents, old);
        if (now != null) Subscriptions("SUBSCRIBE", CallEvents, now);
    }

    void LeaveCall() { callId = null; callName = ""; members.Clear(); }

    void SetMember(JsonObject data)
    {
        JsonObject user = Obj(data, "user"), voice = Obj(data, "voice_state");
        string id = Str(user, "id");
        if (id == null) return;
        CallMember m = members.Find(x => x.Id == id);
        if (m == null) members.Add(m = new CallMember { Id = id });
        m.Name = OneLine(Str(data, "nick") ?? Str(user, "global_name") ?? Str(user, "username") ?? "Someone");
        m.Muted = Flag(voice, "mute", false) || Flag(voice, "self_mute", false) || Flag(voice, "suppress", false);
    }

    static JsonObject Obj(JsonObject o, string key)
    {
        if (o == null || !o.ContainsKey(key)) return null;
        JsonValue v = o.GetNamedValue(key);
        return v.ValueType == JsonValueType.Object ? v.GetObject() : null;
    }

    static string Str(JsonObject o, string key)
    {
        if (o == null || !o.ContainsKey(key)) return null;
        JsonValue v = o.GetNamedValue(key);
        return v.ValueType == JsonValueType.String ? v.GetString() : null;
    }

    static double Number(JsonObject o, string key)
    {
        if (o == null || !o.ContainsKey(key)) return -1;
        JsonValue v = o.GetNamedValue(key);
        return v.ValueType == JsonValueType.Number ? v.GetNumber() : -1;
    }

    static IEnumerable<IJsonValue> Items(JsonObject o, string key)
    {
        if (o == null || !o.ContainsKey(key) || o.GetNamedValue(key).ValueType != JsonValueType.Array) return new IJsonValue[0];
        return o.GetNamedArray(key);
    }

    static bool Flag(JsonObject o, string key, bool otherwise)
    {
        if (o == null || !o.ContainsKey(key)) return otherwise;
        JsonValue v = o.GetNamedValue(key);
        return v.ValueType == JsonValueType.Boolean ? v.GetBoolean() : otherwise;
    }

    static string OneLine(string s) { return Regex.Replace(s, @"\s+", " ").Trim(); }

    // ---- Sign-in (OAuth with PKCE, so no secret key is needed or stored) ----

    void Authorize()
    {
        byte[] random = new byte[32];
        using (RandomNumberGenerator g = RandomNumberGenerator.Create()) g.GetBytes(random);
        verifier = Base64Url(random);
        JsonObject a = new JsonObject();
        JsonArray scopes = new JsonArray();
        foreach (string s in Scopes) scopes.Add(JsonValue.CreateStringValue(s));
        a.SetNamedValue("client_id", JsonValue.CreateStringValue(appId));
        a.SetNamedValue("scopes", scopes);
        using (SHA256 sha = SHA256.Create()) a.SetNamedValue("code_challenge", JsonValue.CreateStringValue(Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)))));
        a.SetNamedValue("code_challenge_method", JsonValue.CreateStringValue("S256"));
        lock (gate) asked = true;
        Command("AUTHORIZE", null, a);
    }

    void Authenticate()
    {
        JsonObject a = new JsonObject();
        lock (gate) a.SetNamedValue("access_token", JsonValue.CreateStringValue(access));
        Command("AUTHENTICATE", null, a);
    }

    void RefreshIfOld()
    {
        bool old;
        lock (gate) old = DateTime.UtcNow > expires.AddDays(-1);
        if (old) Refresh();
    }

    void Refresh()
    {
        string token;
        lock (gate) token = refresh;
        try { GetTokens(new NameValueCollection { { "grant_type", "refresh_token" }, { "refresh_token", token } }); }
        catch (WebException e)
        {
            HttpWebResponse r = e.Response as HttpWebResponse;
            if (r != null && (r.StatusCode == HttpStatusCode.BadRequest || r.StatusCode == HttpStatusCode.Unauthorized))
                lock (gate) { ForgetTokens(); status = "Sign-in expired: connect Discord again"; }
            throw;
        }
    }

    void GetTokens(NameValueCollection form)
    {
        form["client_id"] = appId;
        JsonObject t = JsonObject.Parse(Post("https://discord.com/api/oauth2/token", form));
        lock (gate)
        {
            access = t.GetNamedString("access_token");
            refresh = t.GetNamedString("refresh_token");
            expires = DateTime.UtcNow.AddSeconds(t.GetNamedNumber("expires_in"));
            byte[] plain = Encoding.UTF8.GetBytes(access + "\n" + refresh + "\n" + expires.Ticks);
            File.WriteAllBytes(tokenFile, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser)); // readable only by this Windows account
        }
    }

    void LoadTokens()
    {
        try
        {
            string[] p = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(tokenFile), null, DataProtectionScope.CurrentUser)).Split('\n');
            access = p[0];
            expires = new DateTime(long.Parse(p[2]), DateTimeKind.Utc);
            refresh = p[1];
        }
        catch (Exception) { access = refresh = null; } // not connected yet, or unreadable
    }

    void ForgetTokens()
    {
        access = refresh = null;
        canReadDms = false;
        try { File.Delete(tokenFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Post(string url, NameValueCollection form)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        using (WebClient w = new WebClient())
        {
            w.Headers["User-Agent"] = "StatsWidget/0.1";
            return Encoding.UTF8.GetString(w.UploadValues(url, "POST", form));
        }
    }

    static string Base64Url(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
}
