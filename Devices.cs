// Connected Bluetooth devices with battery level, and the Claude desktop app shortcut.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class BluetoothDevice
{
    public string Name;
    public string Icon;      // Segoe MDL2 Assets glyph
    public int Battery = -1; // -1 = the device doesn't report it to Windows
}

// Reads what Windows already knows about paired devices. It never scans, connects or pairs.
// Never send requests to devices for battery: doing so made a Keychron K8 unpair itself.
// The only device opened is a DualSense, and only to listen (see ListenToDualSense).
static class BluetoothDevices
{
    static PropKey NameKey = new PropKey("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
    static PropKey ConnectedKey = new PropKey("83da6326-97a6-4088-9453-a1923f573b29", 15);
    static PropKey BatteryKey = new PropKey("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);

    public static List<BluetoothDevice> Read()
    {
        Dictionary<string, BluetoothDevice> connected = new Dictionary<string, BluetoothDevice>();
        Dictionary<string, int> battery = new Dictionary<string, int>();
        Dictionary<string, uint> classes = ReadClasses();
        foreach (string bus in new[] { "BTHENUM", "BTHLE" })
            foreach (string id in DeviceIds(bus))
            {
                // Headsets report battery on a service entry, so match entries by device address.
                Match m = Regex.Match(id, @"\\DEV_([0-9A-F]{12})|&([0-9A-F]{12})_C[0-9A-F]{8}$", RegexOptions.IgnoreCase);
                uint node;
                if (!m.Success || CM_Locate_DevNodeW(out node, id, 0) != 0) continue;
                string address = (m.Groups[1].Value + m.Groups[2].Value).ToUpperInvariant();
                byte[] b = Property(node, BatteryKey);
                if (b != null && b.Length > 0 && b[0] <= 100) battery[address] = b[0];
                if (!m.Groups[1].Success || connected.ContainsKey(address)) continue;
                byte[] c = Property(node, ConnectedKey);
                if (c == null || c.Length == 0 || c[0] == 0) continue;
                byte[] n = Property(node, NameKey);
                string name = n == null ? "Bluetooth device" : Encoding.Unicode.GetString(n).TrimEnd('\0');
                uint cls;
                classes.TryGetValue(address, out cls);
                connected[address] = new BluetoothDevice { Name = name, Icon = IconFor(cls, name) };
            }
        foreach (KeyValuePair<string, BluetoothDevice> d in connected)
        {
            int level;
            if (battery.TryGetValue(d.Key, out level)) d.Value.Battery = level;
            else lock (heard) if (heard.TryGetValue(d.Key, out level)) d.Value.Battery = level;
        }
        return new List<BluetoothDevice>(connected.Values);
    }

    static readonly Dictionary<string, int> heard = new Dictionary<string, int>();

    // Listens for one report the controller is already broadcasting. Sends nothing, so the battery
    // level is only there when Steam or a game has already put the controller in full mode.
    // Can wait up to a second, so call it from a background thread.
    public static void ListenToDualSense()
    {
        Dictionary<string, int> found = new Dictionary<string, int>();
        foreach (string id in DeviceIds("HID"))
        {
            // Sony DualSense and DualSense Edge over Bluetooth only; every other device is skipped unopened.
            if (!Regex.IsMatch(id, @"^HID\\\{00001124-[^}]*\}_VID&0002054C_PID&(0CE6|0DF2)", RegexOptions.IgnoreCase)) continue;
            uint node, parent;
            StringBuilder parentId = new StringBuilder(260);
            if (CM_Locate_DevNodeW(out node, id, 0) != 0 || CM_Get_Parent(out parent, node, 0) != 0) continue;
            if (CM_Get_Device_IDW(parent, parentId, parentId.Capacity, 0) != 0) continue;
            Match m = Regex.Match(parentId.ToString(), "&([0-9A-F]{12})_C[0-9A-F]{8}$", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            int level = Listen(@"\\?\" + id.Replace('\\', '#') + "#{4d1e55b2-f16f-11cf-88cb-001111000030}");
            if (level >= 0) found[m.Groups[1].Value.ToUpperInvariant()] = level;
        }
        lock (heard)
        {
            heard.Clear();
            foreach (KeyValuePair<string, int> f in found) heard[f.Key] = f.Value;
        }
    }

    static int Listen(string path)
    {
        using (SafeFileHandle h = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero)) // read-only, shared
        {
            if (h.IsInvalid) return -1;
            using (FileStream f = new FileStream(h, FileAccess.Read, 1, true))
            {
                byte[] report = new byte[547];
                Task<int> read = f.ReadAsync(report, 0, report.Length);
                return read.Wait(1000) ? DecodeDualSense(report, read.Result) : -1;
            }
        }
    }

    // Battery percentage from a full Bluetooth report (0x31), or -1 if it isn't one or is damaged.
    static int DecodeDualSense(byte[] report, int length)
    {
        if (length < 78 || report[0] != 0x31) return -1;
        uint crc = 0xFFFFFFFF;
        for (int i = -1; i < 74; i++)
        {
            crc ^= i < 0 ? (byte)0xA1 : report[i];
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        if (~crc != BitConverter.ToUInt32(report, 74)) return -1;
        int level = report[54] & 0x0F, state = report[54] >> 4;
        if (state == 2) return 100;            // fully charged
        if (state > 2 || level > 10) return -1; // charging fault or unknown
        return Math.Min(100, level * 10 + 5);  // the controller reports in steps of 10
    }

    const string Keyboard = "\uE765", Mouse = "\uE962", Headphones = "\uE7F6", Gamepad = "\uE7FC",
                 Phone = "\uE8EA", Computer = "\uE977", Generic = "\uE702";

    // Uses the standard Bluetooth "class of device" number, then falls back to the name.
    static string IconFor(uint cls, string name)
    {
        uint major = (cls >> 8) & 0x1F, minor = (cls >> 2) & 0x3F;
        if (major == 1) return Computer;
        if (major == 2) return Phone;
        if (major == 4) return Headphones;
        if (major == 5)
        {
            if ((minor & 0xF) == 1 || (minor & 0xF) == 2) return Gamepad;
            if ((minor & 0x10) != 0) return Keyboard;
            if ((minor & 0x20) != 0) return Mouse;
        }
        string n = name.ToLowerInvariant();
        if (Regex.IsMatch(n, "keyboard|keychron")) return Keyboard;
        if (Regex.IsMatch(n, "mouse|trackball")) return Mouse;
        if (Regex.IsMatch(n, "controller|gamepad|dualsense|dualshock|xbox")) return Gamepad;
        if (Regex.IsMatch(n, "headphone|headset|earbud|buds|airpods|speaker")) return Headphones;
        if (Regex.IsMatch(n, "phone")) return Phone;
        return Generic;
    }

    static string[] DeviceIds(string bus)
    {
        const uint flags = 0x101; // this bus only, present devices only
        uint len;
        if (CM_Get_Device_ID_List_SizeW(out len, bus, flags) != 0 || len < 2) return new string[0];
        char[] buf = new char[len];
        if (CM_Get_Device_ID_ListW(bus, buf, len, flags) != 0) return new string[0];
        return new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
    }

    static byte[] Property(uint node, PropKey key)
    {
        uint type, size = 512;
        byte[] buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(node, ref key, out type, buf, ref size, 0) != 0) return null;
        Array.Resize(ref buf, (int)size);
        return buf;
    }

    static Dictionary<string, uint> ReadClasses()
    {
        Dictionary<string, uint> map = new Dictionary<string, uint>();
        SearchParams p = new SearchParams { Connected = 1 }; // Inquiry stays 0: no radio scan
        p.Size = Marshal.SizeOf(typeof(SearchParams));
        DeviceInfo d = new DeviceInfo();
        d.Size = Marshal.SizeOf(typeof(DeviceInfo));
        IntPtr find = BluetoothFindFirstDevice(ref p, ref d);
        if (find == IntPtr.Zero) return map;
        do map[d.Address.ToString("X12")] = d.Class;
        while (BluetoothFindNextDevice(find, ref d));
        BluetoothFindDeviceClose(find);
        return map;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropKey
    {
        public Guid Id;
        public uint Pid;
        public PropKey(string id, uint pid) { Id = new Guid(id); Pid = pid; }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct SearchParams
    {
        public int Size, Authenticated, Remembered, Unknown, Connected, Inquiry;
        public byte Timeout;
        public IntPtr Radio;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DeviceInfo
    {
        public int Size;
        public ulong Address;
        public uint Class;
        public int Connected, Remembered, Authenticated;
        public ulong Seen1, Seen2, Used1, Used2;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Get_DevNode_PropertyW(uint node, ref PropKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CM_Get_Device_IDW(uint node, StringBuilder id, int len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("BluetoothApis.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr BluetoothFindFirstDevice(ref SearchParams p, ref DeviceInfo d);
    [DllImport("BluetoothApis.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool BluetoothFindNextDevice(IntPtr find, ref DeviceInfo d);
    [DllImport("BluetoothApis.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool BluetoothFindDeviceClose(IntPtr find);
}

static class ClaudeApp
{
    const string Shortcut = @"shell:AppsFolder\Claude_pzs8sxrjxfjjc!Claude";

    public static void Launch()
    {
        try { Process.Start("explorer.exe", Shortcut).Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    // The installed app's own icon, or null if Claude isn't installed.
    public static Bitmap LoadIcon()
    {
        IntPtr pidl;
        uint attrs;
        if (SHParseDisplayName(Shortcut, IntPtr.Zero, out pidl, 0, out attrs) != 0) return null;
        try
        {
            ShellFileInfo info = new ShellFileInfo();
            SHGetFileInfoW(pidl, 0, ref info, (uint)Marshal.SizeOf(typeof(ShellFileInfo)), 0x108); // icon, from an item ID
            if (info.Icon == IntPtr.Zero) return null;
            using (Icon icon = Icon.FromHandle(info.Icon))
            {
                Bitmap copy = icon.ToBitmap();
                DestroyIcon(info.Icon);
                return copy;
            }
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellFileInfo
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHParseDisplayName(string name, IntPtr ctx, out IntPtr pidl, uint want, out uint got);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfoW(IntPtr pidl, uint attrs, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
}
