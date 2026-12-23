using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MedalClone
{
    public enum CaptureTargetMode
    {
        DesktopMonitor = 0,
        ForegroundGame = 1,
        SpecificWindow = 2
    }

    public enum CaptureBackendMode
    {
        DxgiDesktopDuplication = 0,
        WindowsGraphicsCapture = 1
    }

    public enum AudioIsolationMode
    {
        AllSystemAudio = 0,          // Captures all desktop audio (plus isolates configured apps if separate volume/exclusion is needed)
        GameAndSelectedAppsOnly = 1  // Captures ONLY the target game/window process + configured apps (e.g. Discord.exe)
    }

    public class MonitorInfo
    {
        public int AdapterIndex;
        public int OutputIndex;
        public string AdapterName;
        public string DeviceName;
        public int Left, Top, Right, Bottom;
        public IntPtr MonitorHandle;
        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }

        public override string ToString()
        {
            string cleanDev = DeviceName != null ? DeviceName.Replace("\\\\.\\", "") : "DISPLAY";
            return string.Format("{0}: {1}x{2} ({3})", cleanDev, Width, Height, AdapterName);
        }
    }

    public class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public bool IsDefault;

        public override string ToString()
        {
            return Name;
        }
    }

    public class WindowTargetInfo
    {
        public IntPtr Handle;
        public uint ProcessId;
        public string ProcessName;
        public string Title;

        public override string ToString()
        {
            return string.Format("[{0}.exe] {1}", ProcessName, Title);
        }
    }

    public class AppConfig
    {
        // Capture Target
        public CaptureTargetMode TargetMode = CaptureTargetMode.DesktopMonitor;
        public CaptureBackendMode CaptureBackend = CaptureBackendMode.WindowsGraphicsCapture;
        public string SelectedMonitorDevice = ""; // empty = primary/first
        public string SpecificWindowProcess = "";
        public string SpecificWindowTitle = "";
        public bool CropToWindowInGameMode = false;
        public bool CaptureMouseCursor = true;

        // Replay Buffer & Quality
        public int ClipLengthSeconds = 30;      // e.g. 15, 30, 45, 60, 90, 120, 180, 300
        public int OutputHeight = 1080;         // 0 = Native, 720, 1080, 1440
        public int Fps = 60;                    // 30, 60, 120
        public int VideoBitrateMbps = 15;       // 5 .. 80 Mbps
        public int AudioBitrateKbps = 160;      // 128, 160, 192 kbps

        // Audio Settings
        public bool EnableSystemAudio = true;
        public string SystemAudioDeviceId = ""; // empty = Default Output Device
        public int SystemAudioVolumePercent = 100; // 0 .. 200%
        public AudioIsolationMode IsolationMode = AudioIsolationMode.AllSystemAudio;

        // Configurable Application Audio (e.g., Discord)
        public bool EnableAppAudio = true;
        public string AppAudioProcesses = "Discord"; // Comma-separated process names, e.g. "Discord, TeamSpeak3"
        public string SecondaryAudioDeviceId = "";   // Optional secondary output device (e.g. Headset Chat channel)
        public int AppAudioVolumePercent = 100;      // 0 .. 200%

        // Microphone Capture
        public bool EnableMicAudio = true;
        public string MicDeviceId = "";         // empty = Default Microphone
        public int MicVolumePercent = 100;      // 0 .. 200%
        public bool MicMuted = false;

        // Hotkeys (Win32 MOD_* flags and Virtual-Key codes)
        public uint ClipHotkeyModifiers = 0;
        public Keys ClipHotkeyKey = Keys.F8;

        public uint RecordHotkeyModifiers = 0;
        public Keys RecordHotkeyKey = Keys.F9;

        public uint MuteMicHotkeyModifiers = 0;
        public Keys MuteMicHotkeyKey = Keys.F10;

        // Storage & App Behavior
        public string SaveFolder = "";
        public bool PlaySoundOnClip = true;
        public bool ShowNotificationOnClip = true;
        public bool MinimizeToTrayOnClose = true;
        public bool StartMinimizedToTray = false;
        public bool AutoStartBuffer = true;

        public AppConfig()
        {
            SaveFolder = GetDefaultSaveFolder();
        }

        public static string GetDefaultSaveFolder()
        {
            string videosDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(videosDir))
                videosDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(videosDir, "MedalClone");
        }

        public string GetEffectiveSaveFolder()
        {
            if (string.IsNullOrWhiteSpace(SaveFolder))
                SaveFolder = GetDefaultSaveFolder();
            return SaveFolder;
        }

        public static string GetConfigFilePath()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(exeDir, "MedalClone.settings.ini");
        }

        public AppConfig Clone()
        {
            return (AppConfig)this.MemberwiseClone();
        }

        public List<string> GetParsedAppAudioProcessNames()
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(AppAudioProcesses)) return result;
            string[] parts = AppAudioProcesses.Split(new char[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in parts)
            {
                string clean = raw.Trim();
                if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    clean = clean.Substring(0, clean.Length - 4).Trim();
                if (!string.IsNullOrEmpty(clean) && !result.Contains(clean))
                    result.Add(clean);
            }
            return result;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# MedalClone Configuration");
                sb.AppendLine("TargetMode=" + (int)TargetMode);
                sb.AppendLine("CaptureBackend=" + (int)CaptureBackend);
                sb.AppendLine("SelectedMonitorDevice=" + (SelectedMonitorDevice ?? ""));
                sb.AppendLine("SpecificWindowProcess=" + (SpecificWindowProcess ?? ""));
                sb.AppendLine("SpecificWindowTitle=" + (SpecificWindowTitle ?? ""));
                sb.AppendLine("CropToWindowInGameMode=" + CropToWindowInGameMode);
                sb.AppendLine("CaptureMouseCursor=" + CaptureMouseCursor);

                sb.AppendLine("ClipLengthSeconds=" + ClipLengthSeconds);
                sb.AppendLine("OutputHeight=" + OutputHeight);
                sb.AppendLine("Fps=" + Fps);
                sb.AppendLine("VideoBitrateMbps=" + VideoBitrateMbps);
                sb.AppendLine("AudioBitrateKbps=" + AudioBitrateKbps);

                sb.AppendLine("EnableSystemAudio=" + EnableSystemAudio);
                sb.AppendLine("SystemAudioDeviceId=" + (SystemAudioDeviceId ?? ""));
                sb.AppendLine("SystemAudioVolumePercent=" + SystemAudioVolumePercent);
                sb.AppendLine("IsolationMode=" + (int)IsolationMode);

                sb.AppendLine("EnableAppAudio=" + EnableAppAudio);
                sb.AppendLine("AppAudioProcesses=" + (AppAudioProcesses ?? ""));
                sb.AppendLine("SecondaryAudioDeviceId=" + (SecondaryAudioDeviceId ?? ""));
                sb.AppendLine("AppAudioVolumePercent=" + AppAudioVolumePercent);

                sb.AppendLine("EnableMicAudio=" + EnableMicAudio);
                sb.AppendLine("MicDeviceId=" + (MicDeviceId ?? ""));
                sb.AppendLine("MicVolumePercent=" + MicVolumePercent);
                sb.AppendLine("MicMuted=" + MicMuted);

                sb.AppendLine("ClipHotkeyModifiers=" + ClipHotkeyModifiers);
                sb.AppendLine("ClipHotkeyKey=" + (int)ClipHotkeyKey);
                sb.AppendLine("RecordHotkeyModifiers=" + RecordHotkeyModifiers);
                sb.AppendLine("RecordHotkeyKey=" + (int)RecordHotkeyKey);
                sb.AppendLine("MuteMicHotkeyModifiers=" + MuteMicHotkeyModifiers);
                sb.AppendLine("MuteMicHotkeyKey=" + (int)MuteMicHotkeyKey);

                sb.AppendLine("SaveFolder=" + (SaveFolder ?? ""));
                sb.AppendLine("PlaySoundOnClip=" + PlaySoundOnClip);
                sb.AppendLine("ShowNotificationOnClip=" + ShowNotificationOnClip);
                sb.AppendLine("MinimizeToTrayOnClose=" + MinimizeToTrayOnClose);
                sb.AppendLine("StartMinimizedToTray=" + StartMinimizedToTray);
                sb.AppendLine("AutoStartBuffer=" + AutoStartBuffer);

                File.WriteAllText(GetConfigFilePath(), sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static AppConfig Load()
        {
            var cfg = new AppConfig();
            try
            {
                string path = GetConfigFilePath();
                if (!File.Exists(path)) return cfg;

                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    int iv; uint uv; bool bv;
                    switch (key)
                    {
                        case "TargetMode":
                            if (int.TryParse(val, out iv) && iv >= 0 && iv <= 2) cfg.TargetMode = (CaptureTargetMode)iv;
                            break;
                        case "CaptureBackend":
                            if (int.TryParse(val, out iv) && iv >= 0 && iv <= 1) cfg.CaptureBackend = (CaptureBackendMode)iv;
                            break;
                        case "SelectedMonitorDevice": cfg.SelectedMonitorDevice = val; break;
                        case "SpecificWindowProcess": cfg.SpecificWindowProcess = val; break;
                        case "SpecificWindowTitle": cfg.SpecificWindowTitle = val; break;
                        case "CropToWindowInGameMode": if (bool.TryParse(val, out bv)) cfg.CropToWindowInGameMode = bv; break;
                        case "CaptureMouseCursor": if (bool.TryParse(val, out bv)) cfg.CaptureMouseCursor = bv; break;

                        case "ClipLengthSeconds": if (int.TryParse(val, out iv)) cfg.ClipLengthSeconds = Math.Max(5, Math.Min(600, iv)); break;
                        case "OutputHeight": if (int.TryParse(val, out iv)) cfg.OutputHeight = iv; break;
                        case "Fps": if (int.TryParse(val, out iv)) cfg.Fps = Math.Max(15, Math.Min(120, iv)); break;
                        case "VideoBitrateMbps": if (int.TryParse(val, out iv)) cfg.VideoBitrateMbps = Math.Max(2, Math.Min(100, iv)); break;
                        case "AudioBitrateKbps": if (int.TryParse(val, out iv)) cfg.AudioBitrateKbps = iv; break;

                        case "EnableSystemAudio": if (bool.TryParse(val, out bv)) cfg.EnableSystemAudio = bv; break;
                        case "SystemAudioDeviceId": cfg.SystemAudioDeviceId = val; break;
                        case "SystemAudioVolumePercent": if (int.TryParse(val, out iv)) cfg.SystemAudioVolumePercent = Math.Max(0, Math.Min(200, iv)); break;
                        case "IsolationMode":
                            if (int.TryParse(val, out iv) && iv >= 0 && iv <= 1) cfg.IsolationMode = (AudioIsolationMode)iv;
                            break;

                        case "EnableAppAudio": if (bool.TryParse(val, out bv)) cfg.EnableAppAudio = bv; break;
                        case "AppAudioProcesses": cfg.AppAudioProcesses = val; break;
                        case "SecondaryAudioDeviceId": cfg.SecondaryAudioDeviceId = val; break;
                        case "AppAudioVolumePercent": if (int.TryParse(val, out iv)) cfg.AppAudioVolumePercent = Math.Max(0, Math.Min(200, iv)); break;

                        case "EnableMicAudio": if (bool.TryParse(val, out bv)) cfg.EnableMicAudio = bv; break;
                        case "MicDeviceId": cfg.MicDeviceId = val; break;
                        case "MicVolumePercent": if (int.TryParse(val, out iv)) cfg.MicVolumePercent = Math.Max(0, Math.Min(200, iv)); break;
                        case "MicMuted": if (bool.TryParse(val, out bv)) cfg.MicMuted = bv; break;

                        case "ClipHotkeyModifiers": if (uint.TryParse(val, out uv)) cfg.ClipHotkeyModifiers = uv; break;
                        case "ClipHotkeyKey": if (int.TryParse(val, out iv)) cfg.ClipHotkeyKey = (Keys)iv; break;
                        case "RecordHotkeyModifiers": if (uint.TryParse(val, out uv)) cfg.RecordHotkeyModifiers = uv; break;
                        case "RecordHotkeyKey": if (int.TryParse(val, out iv)) cfg.RecordHotkeyKey = (Keys)iv; break;
                        case "MuteMicHotkeyModifiers": if (uint.TryParse(val, out uv)) cfg.MuteMicHotkeyModifiers = uv; break;
                        case "MuteMicHotkeyKey": if (int.TryParse(val, out iv)) cfg.MuteMicHotkeyKey = (Keys)iv; break;

                        case "SaveFolder": if (!string.IsNullOrEmpty(val)) cfg.SaveFolder = val; break;
                        case "PlaySoundOnClip": if (bool.TryParse(val, out bv)) cfg.PlaySoundOnClip = bv; break;
                        case "ShowNotificationOnClip": if (bool.TryParse(val, out bv)) cfg.ShowNotificationOnClip = bv; break;
                        case "MinimizeToTrayOnClose": if (bool.TryParse(val, out bv)) cfg.MinimizeToTrayOnClose = bv; break;
                        case "StartMinimizedToTray": if (bool.TryParse(val, out bv)) cfg.StartMinimizedToTray = bv; break;
                        case "AutoStartBuffer": if (bool.TryParse(val, out bv)) cfg.AutoStartBuffer = bv; break;
                    }
                }
            }
            catch { }
            return cfg;
        }

        public static string FormatHotkey(uint modifiers, Keys key)
        {
            if (key == Keys.None) return "None";
            var parts = new List<string>();
            if ((modifiers & NativeInterop.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((modifiers & NativeInterop.MOD_ALT) != 0) parts.Add("Alt");
            if ((modifiers & NativeInterop.MOD_SHIFT) != 0) parts.Add("Shift");
            if ((modifiers & NativeInterop.MOD_WIN) != 0) parts.Add("Win");
            parts.Add(key.ToString());
            return string.Join(" + ", parts.ToArray());
        }

        public static bool GetStartWithWindows()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (rk == null) return false;
                    object val = rk.GetValue("MedalClone");
                    return val != null;
                }
            }
            catch { return false; }
        }

        public static void SetStartWithWindows(bool enable)
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk == null) return;
                    if (enable)
                    {
                        string exePath = Application.ExecutablePath;
                        rk.SetValue("MedalClone", "\"" + exePath + "\" --tray");
                    }
                    else
                    {
                        rk.DeleteValue("MedalClone", false);
                    }
                }
            }
            catch { }
        }

        public static List<MonitorInfo> EnumerateMonitors()
        {
            var list = new List<MonitorInfo>();
            try
            {
                Guid factoryGuid = typeof(NativeInterop.IDXGIFactory1).GUID;
                IntPtr pFactory;
                if (NativeInterop.CreateDXGIFactory1(ref factoryGuid, out pFactory) == 0 && pFactory != IntPtr.Zero)
                {
                    var factory = (NativeInterop.IDXGIFactory1)Marshal.GetObjectForIUnknown(pFactory);
                    for (uint a = 0; ; a++)
                    {
                        IntPtr pAdapter;
                        if (factory.EnumAdapters1(a, out pAdapter) != 0 || pAdapter == IntPtr.Zero) break;
                        var adapter = (NativeInterop.IDXGIAdapter1)Marshal.GetObjectForIUnknown(pAdapter);
                        NativeInterop.DXGI_ADAPTER_DESC1 adesc;
                        adapter.GetDesc1(out adesc);

                        for (uint o = 0; ; o++)
                        {
                            IntPtr pOutput;
                            if (adapter.EnumOutputs(o, out pOutput) != 0 || pOutput == IntPtr.Zero) break;
                            var output1 = (NativeInterop.IDXGIOutput1)Marshal.GetObjectForIUnknown(pOutput);
                            NativeInterop.DXGI_OUTPUT_DESC odesc;
                            if (output1.GetDesc(out odesc) == 0 && odesc.AttachedToDesktop != 0)
                            {
                                list.Add(new MonitorInfo
                                {
                                    AdapterIndex = (int)a,
                                    OutputIndex = (int)o,
                                    AdapterName = adesc.Description,
                                    DeviceName = odesc.DeviceName,
                                    Left = odesc.Left,
                                    Top = odesc.Top,
                                    Right = odesc.Right,
                                    Bottom = odesc.Bottom,
                                    MonitorHandle = odesc.Monitor
                                });
                            }
                            Marshal.ReleaseComObject(output1);
                            Marshal.Release(pOutput);
                        }
                        Marshal.ReleaseComObject(adapter);
                        Marshal.Release(pAdapter);
                    }
                    Marshal.ReleaseComObject(factory);
                    Marshal.Release(pFactory);
                }
            }
            catch { }

            if (list.Count == 0)
            {
                foreach (Screen scr in Screen.AllScreens)
                {
                    list.Add(new MonitorInfo
                    {
                        AdapterIndex = 0,
                        OutputIndex = list.Count,
                        AdapterName = "Display",
                        DeviceName = scr.DeviceName,
                        Left = scr.Bounds.Left,
                        Top = scr.Bounds.Top,
                        Right = scr.Bounds.Right,
                        Bottom = scr.Bounds.Bottom
                    });
                }
            }
            return list;
        }

        public static List<AudioDeviceInfo> EnumerateAudioDevices(bool captureDevices)
        {
            var list = new List<AudioDeviceInfo>();
            list.Add(new AudioDeviceInfo
            {
                Id = "",
                Name = captureDevices ? "Default Microphone (System Default)" : "Default Output (Speakers / Headphones)",
                IsDefault = true
            });

            try
            {
                var enumerator = (NativeInterop.IMMDeviceEnumerator)new NativeInterop.MMDeviceEnumeratorComObject();
                NativeInterop.PROPERTYKEY PKEY_Device_FriendlyName = new NativeInterop.PROPERTYKEY
                {
                    fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
                    pid = 14
                };

                int flow = captureDevices ? 1 : 0; // 0 = eRender, 1 = eCapture
                NativeInterop.IMMDeviceCollection col;
                if (enumerator.EnumAudioEndpoints(flow, 1, out col) == 0 && col != null)
                {
                    uint count;
                    col.GetCount(out count);
                    for (uint i = 0; i < count; i++)
                    {
                        NativeInterop.IMMDevice dev;
                        if (col.Item(i, out dev) == 0 && dev != null)
                        {
                            string id;
                            dev.GetId(out id);
                            NativeInterop.IPropertyStore props;
                            string friendlyName = "Audio Device " + i;
                            if (dev.OpenPropertyStore(0, out props) == 0 && props != null)
                            {
                                NativeInterop.PROPVARIANT pv;
                                if (props.GetValue(ref PKEY_Device_FriendlyName, out pv) == 0 && pv.p != IntPtr.Zero)
                                {
                                    friendlyName = Marshal.PtrToStringUni(pv.p);
                                }
                                Marshal.ReleaseComObject(props);
                            }
                            list.Add(new AudioDeviceInfo
                            {
                                Id = id,
                                Name = friendlyName,
                                IsDefault = false
                            });
                            Marshal.ReleaseComObject(dev);
                        }
                    }
                    Marshal.ReleaseComObject(col);
                }
                Marshal.ReleaseComObject(enumerator);
            }
            catch { }

            return list;
        }

        public static List<WindowTargetInfo> EnumerateVisibleWindows()
        {
            var result = new List<WindowTargetInfo>();
            uint selfPid = (uint)Process.GetCurrentProcess().Id;

            NativeInterop.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeInterop.IsWindowVisible(hWnd)) return true;
                int len = NativeInterop.GetWindowTextLength(hWnd);
                if (len <= 0) return true;

                int cloaked = 0;
                NativeInterop.DwmGetWindowAttribute(hWnd, NativeInterop.DWMWA_CLOAKED, out cloaked, sizeof(int));
                if (cloaked != 0) return true;

                NativeInterop.RECT rc;
                NativeInterop.GetWindowRect(hWnd, out rc);
                if (rc.Width < 120 || rc.Height < 90) return true;

                uint pid;
                NativeInterop.GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0 || pid == selfPid) return true;

                var sb = new StringBuilder(len + 2);
                NativeInterop.GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString().Trim();
                if (string.IsNullOrEmpty(title) || title == "Program Manager" || title == "Windows Input Experience") return true;

                string procName = "App";
                try
                {
                    using (Process p = Process.GetProcessById((int)pid))
                    {
                        procName = p.ProcessName;
                    }
                }
                catch { return true; }

                result.Add(new WindowTargetInfo
                {
                    Handle = hWnd,
                    ProcessId = pid,
                    ProcessName = procName,
                    Title = title
                });
                return true;
            }, IntPtr.Zero);

            return result;
        }
    }
}
