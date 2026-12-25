// Data sources for the widget: NVIDIA GPU readings and Spotify's now-playing info.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

// Reads GPU stats through NVML, the library installed with the NVIDIA driver.
class Gpu
{
    public int Load, Temperature;
    public double VramUsedGb, VramTotalGb;
    IntPtr device;
    bool open;

    public bool Read()
    {
        try
        {
            if (!open)
            {
                if (nvmlInit_v2() != 0) return false;
                open = true;
                if (nvmlDeviceGetHandleByIndex_v2(0, out device) != 0) return Fail();
            }
            Utilization u;
            Memory m;
            uint t;
            if (nvmlDeviceGetUtilizationRates(device, out u) != 0) return Fail();
            if (nvmlDeviceGetTemperature(device, 0, out t) != 0) return Fail();
            if (nvmlDeviceGetMemoryInfo(device, out m) != 0 || m.Total == 0) return Fail();
            Load = (int)u.Gpu;
            Temperature = (int)t;
            VramUsedGb = m.Used / (double)(1L << 30);
            VramTotalGb = m.Total / (double)(1L << 30);
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    // Close the library after an error (such as a driver update) so a later read starts afresh.
    bool Fail()
    {
        nvmlShutdown();
        open = false;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)] struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] struct Memory { public ulong Total, Free, Used; }

    const string Nvml = "nvml.dll";
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlInit_v2();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlShutdown();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr d);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetUtilizationRates(IntPtr d, out Utilization u);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetTemperature(IntPtr d, int sensor, out uint t);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetMemoryInfo(IntPtr d, out Memory m);
}

// Follows Spotify through Windows' own media controls. Event-driven: no polling, login or network.
class SpotifyPlayer
{
    public bool Active, Playing;
    public string Title = "", Artist = "";
    readonly Action changed; // may be called from any thread
    GlobalSystemMediaTransportControlsSessionManager manager;
    GlobalSystemMediaTransportControlsSession session;

    public SpotifyPlayer(Action changed) { this.changed = changed; }

    public async Task Start()
    {
        try
        {
            manager = await Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
            manager.SessionsChanged += delegate { FindSession(); };
            FindSession();
        }
        catch (Exception) { } // media controls unavailable: the row stays hidden
    }

    // Turns a Windows async operation into a .NET task.
    static Task<T> Wait<T>(IAsyncOperation<T> op)
    {
        TaskCompletionSource<T> done = new TaskCompletionSource<T>();
        op.Completed = delegate(IAsyncOperation<T> o, AsyncStatus status)
        {
            try { done.TrySetResult(o.GetResults()); }
            catch (Exception e) { done.TrySetException(e); }
        };
        return done.Task;
    }

    void FindSession()
    {
        try
        {
            GlobalSystemMediaTransportControlsSession found = null;
            foreach (GlobalSystemMediaTransportControlsSession s in manager.GetSessions())
                if (s.SourceAppUserModelId.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0) { found = s; break; }
            session = found;
            if (found != null)
            {
                found.MediaPropertiesChanged += delegate { Load(found); };
                found.PlaybackInfoChanged += delegate { Load(found); };
            }
            Load(found);
        }
        catch (Exception) { }
    }

    async void Load(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            if (s == null) { Active = false; changed(); return; }
            GlobalSystemMediaTransportControlsSessionMediaProperties p = await Wait(s.TryGetMediaPropertiesAsync());
            if (s != session || p == null) return;
            Title = p.Title ?? "";
            Artist = p.Artist ?? "";
            Playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            Active = Title != "";
            changed();
        }
        catch (Exception) { } // Spotify closed mid-read: SessionsChanged follows
    }

    // 0 = previous, 1 = play/pause, 2 = next
    public async void Press(int button)
    {
        GlobalSystemMediaTransportControlsSession s = session;
        if (s == null) return;
        try
        {
            if (button == 0) await Wait(s.TrySkipPreviousAsync());
            else if (button == 1) await Wait(s.TryTogglePlayPauseAsync());
            else await Wait(s.TrySkipNextAsync());
        }
        catch (Exception) { }
    }
}
