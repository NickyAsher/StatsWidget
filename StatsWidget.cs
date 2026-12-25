// Lightweight CPU / RAM / GPU / disk-space / Spotify / Bluetooth / Discord desktop widget.
// No admin rights, drivers or injection. The only internet use is signing in to Discord, if you connect it.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

class StatsWidget : Form
{
    const int RefreshMs = 2000;
    const int DiskEveryTicks = 60; // drive space every 2 minutes
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "StatsWidget";

    class Row { public string Label; public string Value; public int Percent; }

    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly string posFile = Path.Combine(Application.StartupPath, "StatsWidget.position.txt");
    readonly Font font = new Font("Segoe UI", 9.5f);
    readonly Brush textBrush = new SolidBrush(Color.White);
    readonly Brush dimBrush = new SolidBrush(Color.FromArgb(175, 195, 215));
    readonly Brush trackBrush = new SolidBrush(Color.FromArgb(58, 70, 86));
    readonly Brush barBrush = new SolidBrush(Color.FromArgb(110, 175, 240));
    readonly Brush warnBrush = new SolidBrush(Color.FromArgb(240, 165, 60));
    readonly Pen linePen = new Pen(Color.FromArgb(58, 70, 86));
    readonly StringFormat right = new StringFormat { Alignment = StringAlignment.Far };

    readonly Row cpu = new Row { Label = "CPU", Value = "0%" };
    readonly Row ram = new Row { Label = "RAM", Value = "0%" };
    readonly Row gpuLoad = new Row { Label = "GPU" };
    readonly Row gpuTemp = new Row { Label = "Temp" };
    readonly Row vram = new Row { Label = "VRAM" };
    readonly Gpu gpu = new Gpu();
    readonly SpotifyPlayer spotify;
    readonly Font iconFont = new Font("Segoe MDL2 Assets", 10f);
    readonly StringFormat clip = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
    readonly StringFormat centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    const int FooterH = 39, TrayRowH = 82, TrayColumns = 3;
    const int TrayEveryTicks = 5; // refresh devices every 10 seconds, only while the tray is open
    readonly Font smallFont = new Font("Segoe UI", 8f);
    readonly Font chevronFont = new Font("Segoe MDL2 Assets", 7f);
    readonly Font deviceFont = new Font("Segoe MDL2 Assets", 12f);
    readonly StringFormat centreClip = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
    readonly Bitmap claudeIcon = ClaudeApp.LoadIcon();
    List<BluetoothDevice> devices = new List<BluetoothDevice>();
    bool trayOpen, devicesKnown;
    readonly HashSet<string> busy = new HashSet<string>(); // background jobs in progress
    const int MessageH = 54, MaxMessages = 4, MemberH = 20, MaxMembers = 6;
    readonly DiscordClient discord;
    DiscordView chat = new DiscordView();
    readonly Brush talkBrush = new SolidBrush(Color.FromArgb(90, 200, 130));
    readonly StringFormat wrap = new StringFormat(StringFormatFlags.LineLimit) { Trimming = StringTrimming.EllipsisWord };
    bool hasGpu;
    int gpuRetry;
    List<Row> disks = new List<Row>();
    long lastIdle, lastTotal;
    int tick;
    string shown = "";
    float scale = 1f;
    Point dragFrom;
    bool dragging;
    bool raised; // lifted temporarily while the desktop is being shown
    readonly NativeWindow marker = new NativeWindow();
    readonly System.Windows.Forms.Timer recheck = new System.Windows.Forms.Timer();
    WinEventProc windowsChanged; // kept in a field so it isn't garbage-collected
    readonly List<IntPtr> eventHooks = new List<IntPtr>();
    int rechecksLeft;
    bool follow = true;  // move to whichever screen has the desktop showing
    int pendingScreen = -1;
    bool fromRight, fromBottom; // the widget's corner, and its distance from it, on any screen
    int cornerX, cornerY;
    bool onTop = true; // false = sit on the desktop beneath other windows

    StatsWidget()
    {
        Text = "Stats Widget";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(18, 26, 38);
        Opacity = 0.86;
        DoubleBuffered = true;
        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;

        ReadCpu();
        ReadRam();
        ApplyGpu(gpu.Read());
        disks = ReadDisks();
        FitHeight();
        Location = LoadSettings();
        RememberCorner();
        TopMost = onTop;
        timer.Interval = RefreshMs;
        timer.Tick += delegate { UpdateStats(); };
        timer.Start();
        spotify = new SpotifyPlayer(SpotifyChanged);
        Load += async delegate { await spotify.Start(); };
        discord = new DiscordClient(Application.StartupPath, DiscordChanged);
        chat = discord.Snapshot();
        Load += delegate { discord.Start(); };
    }

    void SpotifyChanged()
    {
        try { BeginInvoke((Action)delegate { FitHeight(); Invalidate(); }); }
        catch (InvalidOperationException) { } // window is closing
    }

    void DiscordChanged()
    {
        try { BeginInvoke((Action)delegate { chat = discord.Snapshot(); FitHeight(); Invalidate(); }); }
        catch (InvalidOperationException) { } // window is closing
    }

    int S(float v) { return (int)Math.Round(v * scale); }

    int TrayHeight()
    {
        if (!trayOpen) return 0;
        return 13 + (devices.Count == 0 ? 24 : TrayRowH * ((devices.Count + TrayColumns - 1) / TrayColumns));
    }

    int ChatHeight() { return chat.Messages.Count == 0 ? 0 : MessageH * Math.Min(MaxMessages, chat.Messages.Count) + 13; }

    int CallHeight()
    {
        if (!chat.InCall) return 0;
        return 24 + MemberH * Math.Min(MaxMembers + 1, chat.Members.Count) + 13;
    }

    // Runs work away from the window's own thread, so a slow drive, GPU or Bluetooth reply can't
    // freeze the widget. The work returns an action that then updates the window.
    void Background(string job, Func<Action> work)
    {
        if (!busy.Add(job)) return; // still running from last time
        ThreadPool.QueueUserWorkItem(delegate
        {
            Action apply = null;
            try { apply = work(); } catch (Exception) { } // try again next time
            try { BeginInvoke((Action)delegate { busy.Remove(job); if (apply != null) apply(); }); }
            catch (InvalidOperationException) { } // window is closing
        });
    }

    // Runs when the tray opens, then every 30 seconds while it stays open.
    void ListenForBattery()
    {
        Background("listen", delegate
        {
            BluetoothDevices.ListenToDualSense();
            return delegate { if (trayOpen) RefreshDevices(); };
        });
    }

    void RefreshDevices()
    {
        Background("devices", delegate
        {
            List<BluetoothDevice> found = BluetoothDevices.Read();
            return delegate { devices = found; devicesKnown = true; FitHeight(); Invalidate(); };
        });
    }

    void FitHeight()
    {
        int h = 28 + 26 * (2 + disks.Count) + (disks.Count > 0 ? 13 : 0) + (hasGpu ? 13 + 26 * 3 : 0);
        if (spotify != null && spotify.Active) h += 13 + 42;
        h += TrayHeight() + FooterH + ChatHeight() + CallHeight();
        bool anchorBottom = IsHandleCreated && fromBottom; // grow upwards near the bottom of a screen
        int bottom = Bottom;
        Size = new Size(S(270), S(h));
        if (anchorBottom) Top = bottom - Height;
    }

    // ---- Readings ----

    void UpdateStats()
    {
        CheckDesktop();
        if (CoveredByFullscreenApp()) return;
        tick++;
        ReadCpu();
        ReadRam();
        if (gpuRetry > 0) gpuRetry--;
        else Background("gpu", delegate { bool ok = gpu.Read(); return delegate { ApplyGpu(ok); Redraw(); }; });
        if (tick % DiskEveryTicks == 0)
            Background("disks", delegate { List<Row> found = ReadDisks(); return delegate { disks = found; FitHeight(); Redraw(); }; });
        if (trayOpen && tick % TrayEveryTicks == 0) RefreshDevices();
        if (trayOpen && tick % (TrayEveryTicks * 3) == 0) ListenForBattery();
        Redraw();
    }

    // Redraws only when something visible has changed.
    void Redraw()
    {
        StringBuilder sb = new StringBuilder(cpu.Value).Append('|').Append(ram.Value);
        if (hasGpu) sb.Append('|').Append(gpuLoad.Value).Append(gpuTemp.Value).Append(vram.Value);
        foreach (Row d in disks) sb.Append('|').Append(d.Label).Append(d.Value);
        foreach (VipMessage m in chat.Messages) sb.Append('|').Append(Age(m.At));
        string now = sb.ToString();
        if (now != shown) { shown = now; Invalidate(); }
    }

    void ReadCpu()
    {
        long idle, kernel, user;
        if (!GetSystemTimes(out idle, out kernel, out user)) return;
        long total = kernel + user; // kernel time already includes idle time
        long dt = total - lastTotal, di = idle - lastIdle;
        if (lastTotal != 0 && dt > 0)
            cpu.Percent = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 * (dt - di) / dt)));
        lastTotal = total;
        lastIdle = idle;
        cpu.Value = cpu.Percent + "%";
    }

    void ReadRam()
    {
        MEMORYSTATUSEX m = new MEMORYSTATUSEX();
        m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        if (!GlobalMemoryStatusEx(ref m)) return;
        ram.Percent = (int)m.dwMemoryLoad;
        ram.Value = ram.Percent + "%";
    }

    void ApplyGpu(bool ok)
    {
        bool had = hasGpu;
        hasGpu = ok;
        if (hasGpu != had && IsHandleCreated) FitHeight();
        if (!hasGpu) { gpuRetry = 30; return; } // try again in a minute
        gpuLoad.Percent = gpu.Load;
        gpuLoad.Value = gpu.Load + "%";
        gpuTemp.Percent = Math.Min(100, gpu.Temperature);
        gpuTemp.Value = gpu.Temperature + "\u00B0C";
        vram.Percent = (int)Math.Round(100 * gpu.VramUsedGb / gpu.VramTotalGb);
        vram.Value = gpu.VramUsedGb.ToString("0.0") + " / " + gpu.VramTotalGb.ToString("0") + " GB";
    }

    static List<Row> ReadDisks()
    {
        List<Row> list = new List<Row>();
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                double free = d.TotalFreeSpace, size = d.TotalSize, gb = free / (1L << 30);
                list.Add(new Row
                {
                    Label = d.Name.Substring(0, 2),
                    Percent = (int)Math.Round(100 * (size - free) / size),
                    Value = (gb >= 1000 ? (gb / 1024).ToString("0.0") + " TB" : gb.ToString("0") + " GB") + " free"
                });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }

    bool CoveredByFullscreenApp()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == Handle) return false;
        StringBuilder cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        string c = cls.ToString();
        if (c == "Progman" || c == "WorkerW") return false; // the desktop itself
        RECT r;
        if (!GetWindowRect(h, out r)) return false;
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).Contains(Screen.FromControl(this).Bounds);
    }

    // ---- Drawing ----

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int y = S(14);
        if (chat.Messages.Count > 0) DrawChat(g, ref y);
        if (chat.InCall) DrawCall(g, ref y);
        DrawRow(g, cpu, ref y, 95);
        DrawRow(g, ram, ref y, 90);
        if (hasGpu)
        {
            DrawLine(g, ref y);
            DrawRow(g, gpuLoad, ref y, 101); // a busy GPU is normal, so never amber
            DrawRow(g, gpuTemp, ref y, 83);
            DrawRow(g, vram, ref y, 90);
        }
        if (disks.Count > 0)
        {
            DrawLine(g, ref y);
            foreach (Row d in disks) DrawRow(g, d, ref y, 90);
        }
        if (spotify != null && spotify.Active)
        {
            DrawLine(g, ref y);
            int w = Width - S(13) - S(98);
            g.DrawString(spotify.Title, font, textBrush, new RectangleF(S(13), y, w, S(20)), clip);
            g.DrawString(spotify.Artist, font, dimBrush, new RectangleF(S(13), y + S(19), w, S(20)), clip);
            string[] icons = { "\uE892", spotify.Playing ? "\uE769" : "\uE768", "\uE893" };
            for (int i = 0; i < 3; i++) g.DrawString(icons[i], iconFont, textBrush, ButtonRect(i), centre);
            y += S(42);
        }
        if (trayOpen) DrawTray(g, ref y);
        DrawLine(g, ref y);
        Rectangle b = TrayButton, c = ClaudeButton;
        g.DrawString("\uE702", iconFont, textBrush, new Rectangle(b.X, b.Y, S(24), b.Height), centre);
        g.DrawString(trayOpen ? "\uE70D" : "\uE70E", chevronFont, dimBrush, new Rectangle(b.X + S(22), b.Y, S(18), b.Height), centre);
        if (claudeIcon == null) return;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(claudeIcon, new Rectangle(c.X + S(4), c.Y + S(4), S(20), S(20)));
        g.DrawString("Claude", font, textBrush, c.X + S(27), c.Y + S(5));
    }

    static string Age(DateTime at)
    {
        TimeSpan t = DateTime.UtcNow - at;
        if (t.TotalMinutes < 1) return "now";
        if (t.TotalHours < 1) return (int)t.TotalMinutes + "m";
        return t.TotalDays < 1 ? (int)t.TotalHours + "h" : (int)t.TotalDays + "d";
    }

    // Latest message from each VIP. Clicking one clears it.
    void DrawChat(Graphics g, ref int y)
    {
        for (int i = 0; i < Math.Min(MaxMessages, chat.Messages.Count); i++)
        {
            VipMessage m = chat.Messages[i];
            string name = m.Where == "" ? m.Name : m.Name + "  " + m.Where;
            g.DrawString(name, font, barBrush, new RectangleF(S(13), y, Width - S(66), S(18)), clip);
            g.DrawString(Age(m.At), smallFont, dimBrush, new RectangleF(Width - S(53), y + S(2), S(40), S(16)), right);
            g.DrawString(m.Text, font, textBrush, new RectangleF(S(13), y + S(17), Width - S(26), S(35)), wrap);
            y += S(MessageH);
        }
        DrawLine(g, ref y);
    }

    // Shown only while in a call: a green dot means that person is talking.
    void DrawCall(Graphics g, ref int y)
    {
        string state = chat.Deafened ? "Deafened" : chat.Muted ? "Muted" : "";
        g.DrawString("\uE717", iconFont, talkBrush, S(12), y + S(2));
        g.DrawString(chat.Channel, font, textBrush, new RectangleF(S(34), y, Width - S(110), S(18)), clip);
        g.DrawString(state, font, warnBrush, new RectangleF(Width - S(103), y, S(90), S(18)), right);
        y += S(24);
        for (int i = 0; i < Math.Min(MaxMembers + 1, chat.Members.Count); i++)
        {
            if (i == MaxMembers) g.DrawString("+" + (chat.Members.Count - MaxMembers) + " more", smallFont, dimBrush, S(34), y + S(1));
            else
            {
                CallMember m = chat.Members[i];
                g.FillEllipse(m.Speaking ? talkBrush : trackBrush, S(19), y + S(5), S(8), S(8));
                g.DrawString(m.Muted ? m.Name + " (muted)" : m.Name, font, m.Speaking ? textBrush : dimBrush, new RectangleF(S(34), y, Width - S(47), S(18)), clip);
            }
            y += S(MemberH);
        }
        DrawLine(g, ref y);
    }

    Rectangle TrayButton { get { return new Rectangle(S(10), Height - S(38), S(44), S(28)); } }
    Rectangle ClaudeButton { get { return new Rectangle(Width - S(88), Height - S(38), S(78), S(28)); } }

    void DrawTray(Graphics g, ref int y)
    {
        DrawLine(g, ref y);
        if (devices.Count == 0)
        {
            g.DrawString(devicesKnown ? "No Bluetooth devices connected" : "Checking\u2026", font, dimBrush, S(13), y);
            y += S(24);
            return;
        }
        int cell = (Width - S(20)) / TrayColumns, ring = S(38);
        for (int i = 0; i < devices.Count; i++)
        {
            BluetoothDevice d = devices[i];
            int x = S(10) + cell * (i % TrayColumns), top = y + S(TrayRowH) * (i / TrayColumns);
            Rectangle r = new Rectangle(x + (cell - ring) / 2, top + S(3), ring, ring);
            using (Pen track = new Pen(trackBrush, S(3))) g.DrawEllipse(track, r);
            if (d.Battery >= 0)
                using (Pen level = new Pen(d.Battery <= 20 ? warnBrush : barBrush, S(3))) g.DrawArc(level, r, -90, 3.6f * d.Battery);
            g.DrawString(d.Icon, deviceFont, textBrush, r, centre);
            g.DrawString(d.Name, smallFont, textBrush, new RectangleF(x, top + S(45), cell, S(16)), centreClip);
            g.DrawString(d.Battery >= 0 ? d.Battery + "%" : "No reading", smallFont, dimBrush, new RectangleF(x, top + S(60), cell, S(16)), centreClip);
        }
        y += S(TrayRowH) * ((devices.Count + TrayColumns - 1) / TrayColumns);
    }

    // Spotify buttons sit at the bottom right: previous, play/pause, next.
    Rectangle ButtonRect(int i) { return new Rectangle(Width - S(94) + S(28) * i, Height - S(50 + FooterH + TrayHeight()), S(28), S(34)); }

    void DrawLine(Graphics g, ref int y)
    {
        g.DrawLine(linePen, S(16), y + S(4), Width - S(16), y + S(4));
        y += S(13);
    }

    void DrawRow(Graphics g, Row r, ref int y, int warnAt)
    {
        g.DrawString(r.Label, font, dimBrush, S(13), y);
        g.DrawString(r.Value, font, textBrush, new RectangleF(Width - S(103), y, S(90), S(24)), right);
        int x = S(58), w = Width - S(108) - x, by = y + S(8), h = S(5);
        g.FillRectangle(trackBrush, x, by, w, h);
        g.FillRectangle(r.Percent >= warnAt ? warnBrush : barBrush, x, by, w * r.Percent / 100f, h);
        y += S(26);
    }

    // ---- Window behaviour: sits on the desktop, never takes focus ----

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref round, 4);
        if (marker.Handle != IntPtr.Zero) return;
        marker.CreateHandle(new CreateParams { Style = unchecked((int)0x80000000), ExStyle = 0x80 });
        SetWindowPos(marker.Handle, new IntPtr(1), 0, 0, 0, 0, 0x13);
        // Ask Windows to tell us when the active window changes (delivered to this app; nothing is injected).
        windowsChanged = delegate { CheckDesktop(); Recheck(); };
        foreach (uint[] ev in new[] { new uint[] { 3, 3 }, new uint[] { 0x0B, 0x0B }, new uint[] { 0x16, 0x17 } }) // activated; moved or resized; minimised or restored
            eventHooks.Add(SetWinEventHook(ev[0], ev[1], IntPtr.Zero, windowsChanged, 0, 0, 0));
        recheck.Interval = 50;
        recheck.Tick += delegate { if (--rechecksLeft <= 0) recheck.Stop(); CheckDesktop(); };
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        discord.Stop();
        foreach (IntPtr hook in eventHooks) UnhookWinEvent(hook);
        marker.DestroyHandle();
        base.OnFormClosed(e);
    }

    // Win+D lifts the desktop above ordinary windows. A hidden marker window stays at the
    // bottom, so if the desktop is no longer beneath it, the desktop is being shown.
    bool DesktopIsShown()
    {
        for (IntPtr h = GetWindow(marker.Handle, 2); h != IntPtr.Zero; h = GetWindow(h, 2))
            if (IsWindowVisible(h) && FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return false;
        return true;
    }

    // Windows can still be animating when an event arrives, so keep looking for the next second.
    void Recheck()
    {
        rechecksLeft = 20;
        if (!recheck.Enabled) recheck.Start();
    }

    void CheckDesktop()
    {
        CheckShowDesktop();
        FollowDesktop();
    }

    // ---- Following the free screen ----

    void RememberCorner()
    {
        Rectangle a = Screen.FromRectangle(Bounds).WorkingArea;
        fromRight = Left + Width / 2 > a.Left + a.Width / 2;
        fromBottom = Top + Height / 2 > a.Top + a.Height / 2;
        cornerX = Math.Max(0, fromRight ? a.Right - Right : Left - a.Left);
        cornerY = Math.Max(0, fromBottom ? a.Bottom - Bottom : Top - a.Top);
    }

    // Moves to the same corner of the farthest-right screen where that spot isn't covered.
    // If it's covered everywhere, the widget stays where it is.
    void FollowDesktop()
    {
        if (!follow || onTop || dragging) return;
        Screen[] screens = Screen.AllScreens;
        Rectangle[] spots = new Rectangle[screens.Length];
        for (int i = 0; i < screens.Length; i++)
        {
            Rectangle a = screens[i].WorkingArea;
            int x = fromRight ? a.Right - cornerX - Width : a.Left + cornerX;
            int y = fromBottom ? a.Bottom - cornerY - Height : a.Top + cornerY;
            x = Math.Max(a.Left, Math.Min(x, a.Right - Width));
            y = Math.Max(a.Top, Math.Min(y, a.Bottom - Height));
            spots[i] = new Rectangle(x, y, Width, Height);
        }
        int best = PickSpot(spots, AppWindows());
        if (best < 0 || spots[best].Location == Location) { pendingScreen = -1; return; }
        // Wait for a second look before moving, so a window passing by doesn't make it jump.
        if (!raised && pendingScreen != best) { pendingScreen = best; Recheck(); return; }
        pendingScreen = -1;
        Location = spots[best].Location;
    }

    static int PickSpot(Rectangle[] spots, List<Rectangle> windows)
    {
        int best = -1;
        for (int i = 0; i < spots.Length; i++)
        {
            bool covered = false;
            foreach (Rectangle w in windows)
            {
                Rectangle o = Rectangle.Intersect(w, spots[i]);
                if ((long)o.Width * o.Height * 10 > (long)spots[i].Width * spots[i].Height) { covered = true; break; } // over a tenth hidden
            }
            if (!covered && (best < 0 || spots[i].X > spots[best].X)) best = i;
        }
        return best;
    }

    // Visible areas of ordinary app windows in front of the desktop.
    static List<Rectangle> AppWindows()
    {
        List<Rectangle> list = new List<Rectangle>();
        StringBuilder name = new StringBuilder(64);
        EnumWindowsProc each = delegate(IntPtr h, IntPtr unused)
        {
            if (!IsWindowVisible(h)) return true;
            GetClassName(h, name, name.Capacity);
            string c = name.ToString();
            if ((c == "Progman" || c == "WorkerW") && FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return false; // reached the desktop
            if (IsIconic(h) || (GetWindowLong(h, -20) & 0x80) != 0) return true;              // minimised, or a tool window such as an overlay or taskbar
            if (c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow") return true; // Start menu, Alt+Tab and similar
            int cloaked;
            RECT r;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true; // on another virtual desktop, or suspended
            if (DwmGetWindowAttribute(h, 9, out r, 16) != 0 && !GetWindowRect(h, out r)) return true;
            if (r.Right > r.Left && r.Bottom > r.Top) list.Add(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            return true;
        };
        EnumWindows(each, IntPtr.Zero);
        GC.KeepAlive(each);
        return list;
    }

    void CheckShowDesktop()
    {
        bool shown = !onTop && DesktopIsShown();
        if (shown == raised) return;
        raised = shown;
        if (onTop) return;
        SetWindowPos(Handle, new IntPtr(raised ? -1 : 1), 0, 0, 0, 0, 0x13); // topmost or bottom; no move, size or focus
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0046 && !onTop && !raised) // WM_WINDOWPOSCHANGING: stay beneath normal windows
        {
            WINDOWPOS p = (WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(WINDOWPOS));
            p.hwndInsertAfter = new IntPtr(1); // HWND_BOTTOM
            p.flags &= ~0x0004u;               // clear SWP_NOZORDER
            Marshal.StructureToPtr(p, m.LParam, false);
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && TrayButton.Contains(e.Location))
        {
            trayOpen = !trayOpen;
            FitHeight(); Invalidate(); if (trayOpen) { RefreshDevices(); ListenForBattery(); }
            return;
        }
        if (e.Button == MouseButtons.Left && claudeIcon != null && ClaudeButton.Contains(e.Location)) { ClaudeApp.Launch(); return; }
        int row = (e.Y - S(14)) / S(MessageH);
        if (e.Button == MouseButtons.Left && e.Y >= S(14) && row < Math.Min(MaxMessages, chat.Messages.Count)) { discord.Dismiss(chat.Messages[row].Id); return; }
        if (e.Button == MouseButtons.Left && spotify.Active)
            for (int i = 0; i < 3; i++)
                if (ButtonRect(i).Contains(e.Location)) { spotify.Press(i); return; }
        if (e.Button == MouseButtons.Left) { dragging = true; dragFrom = e.Location; }
        else if (e.Button == MouseButtons.Right) ShowMenu(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) Location = new Point(Left + e.X - dragFrom.X, Top + e.Y - dragFrom.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        RememberCorner();
        SaveSettings();
    }

    // Format: x, y, t|b (whether y is the top or bottom edge), top|desktop, follow|fixed
    void SaveSettings()
    {
        bool low = fromBottom;
        try { File.WriteAllText(posFile, Left + "," + (low ? Bottom : Top) + "," + (low ? "b" : "t") + "," + (onTop ? "top" : "desktop") + "," + (follow ? "follow" : "fixed")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ShowMenu(Point at)
    {
        ContextMenu menu = new ContextMenu();
        MenuItem auto = new MenuItem("Start with Windows");
        auto.Checked = StartsWithWindows();
        auto.Click += delegate { SetStartWithWindows(!StartsWithWindows()); };
        MenuItem top = new MenuItem("Keep on top");
        top.Checked = onTop;
        top.Click += delegate { onTop = !onTop; raised = false; TopMost = onTop; SaveSettings(); CheckDesktop(); };
        menu.MenuItems.Add(top);
        MenuItem free = new MenuItem("Follow the free screen");
        free.Checked = follow;
        free.Enabled = !onTop;
        free.Click += delegate { follow = !follow; SaveSettings(); CheckDesktop(); };
        menu.MenuItems.Add(free);
        menu.MenuItems.Add(auto);
        menu.MenuItems.Add("-");
        AddDiscordItems(menu);
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("Exit", delegate { Close(); });
        SetForegroundWindow(Handle); // lets the menu close when you click elsewhere
        menu.Show(this, at);
    }

    void AddDiscordItems(ContextMenu menu)
    {
        if (chat.Status != "") menu.MenuItems.Add(new MenuItem("Discord: " + chat.Status) { Enabled = false });
        if (!chat.Linked)
        {
            menu.MenuItems.Add("Connect Discord", delegate { ConnectDiscord(); });
            return;
        }
        if (!chat.CanReadDms && chat.Status == "") menu.MenuItems.Add("Show VIP DMs without a ping", delegate { discord.Connect(); });
        MenuItem people = new MenuItem("VIP people");
        HashSet<string> listed = new HashSet<string>();
        foreach (KeyValuePair<string, string> v in chat.Vips)
        {
            string key = v.Key;
            listed.Add(key);
            people.MenuItems.Add(new MenuItem(MenuText(v.Value), delegate { discord.RemoveVip(key); }) { Checked = true });
        }
        List<KeyValuePair<string, string>> others = new List<KeyValuePair<string, string>>();
        foreach (VipMessage m in chat.Recent) if (listed.Add(m.Id)) others.Add(new KeyValuePair<string, string>(m.Id, m.Name));
        foreach (CallMember m in chat.Members) if (listed.Add(m.Id)) others.Add(new KeyValuePair<string, string>(m.Id, m.Name));
        if (others.Count > 0 && chat.Vips.Count > 0) people.MenuItems.Add("-");
        foreach (KeyValuePair<string, string> o in others)
        {
            KeyValuePair<string, string> person = o;
            people.MenuItems.Add(MenuText(person.Value), delegate { discord.AddVip(person.Key, person.Value); });
        }
        if (people.MenuItems.Count > 0) people.MenuItems.Add("-");
        people.MenuItems.Add("Add by username\u2026", delegate { AskForVip(); });
        menu.MenuItems.Add(people);
        menu.MenuItems.Add("Disconnect Discord", delegate { discord.Disconnect(); });
    }

    static string MenuText(string name) { return name.Replace("&", "&&"); }

    void ConnectDiscord()
    {
        if (!discord.HasApp)
        {
            string id = Ask("Connect Discord", "Your Discord app's Application ID (see README):", "Connect");
            if (id == null) return;
            if (!discord.SetApp(id))
            {
                MessageBox.Show("That isn't an Application ID. It's a number of 17 to 20 digits, shown under General Information in the Discord Developer Portal.", "Connect Discord");
                return;
            }
        }
        discord.Connect();
    }

    void AskForVip()
    {
        string username = Ask("Add a VIP", "Their Discord username (not display name):", "Add");
        if (username != null) discord.AddVipByUsername(username);
    }

    // Returns null if cancelled.
    string Ask(string title, string question, string ok)
    {
        using (Form f = new Form { Text = title, ClientSize = new Size(S(300), S(96)), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, TopMost = true, Font = font })
        {
            Label label = new Label { Text = question, Location = new Point(S(12), S(10)), AutoSize = true };
            TextBox box = new TextBox { Location = new Point(S(12), S(32)), Width = S(276) };
            Button accept = new Button { Text = ok, DialogResult = DialogResult.OK, Location = new Point(S(132), S(62)), Size = new Size(S(75), S(26)) };
            Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(S(213), S(62)), Size = new Size(S(75), S(26)) };
            f.Controls.AddRange(new Control[] { label, box, accept, cancel });
            f.AcceptButton = accept;
            f.CancelButton = cancel;
            return f.ShowDialog() == DialogResult.OK ? box.Text : null;
        }
    }

    static string RunCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

    static bool StartsWithWindows()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && (k.GetValue(RunName) as string) == RunCommand;
    }

    static void SetStartWithWindows(bool on)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(RunName, RunCommand);
            else k.DeleteValue(RunName, false);
        }
    }

    Point LoadSettings()
    {
        try
        {
            string[] p = File.ReadAllText(posFile).Split(',');
            if (p.Length > 3) onTop = p[3].Trim() != "desktop";
            if (p.Length > 4) follow = p[4].Trim() != "fixed";
            int y = int.Parse(p[1]);
            if (p.Length > 2 && p[2].Trim() == "b") y -= Height;
            Point saved = new Point(int.Parse(p[0]), y);
            foreach (Screen s in Screen.AllScreens)
                if (s.WorkingArea.Contains(new Rectangle(saved, new Size(S(40), S(40))))) return saved;
        }
        catch (Exception) { } // missing or unreadable: use the default
        Rectangle a = Screen.PrimaryScreen.WorkingArea;
        return new Point(a.Right - Width - S(24), a.Top + S(24));
    }

    [STAThread]
    static void Main()
    {
        bool first;
        using (Mutex mutex = new Mutex(true, "StatsWidget.SingleInstance", out first))
        {
            if (!first) return;
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.Run(new StatsWidget());
        }
    }

    // ---- Windows API ----

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong totalPhys, availPhys, totalPage, availPage, totalVirtual, availVirtual, availExtended;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    delegate bool EnumWindowsProc(IntPtr h, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc each, IntPtr param);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
}
