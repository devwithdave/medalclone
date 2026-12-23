using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MedalClone
{
    public class AudioChunk
    {
        public byte[] PcmData;
        public long TimestampHns;
        public long DurationHns;
    }

    internal class WasapiStream : IDisposable
    {
        public NativeInterop.IAudioClient Client;
        public NativeInterop.IAudioCaptureClient Capture;
        public uint TargetPid;
        public string Tag;
        private readonly Queue<byte> _ring = new Queue<byte>(48000 * 4);
        private readonly object _lock = new object();
        private bool _disposed;

        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private const int MaxRingBytes = 48000 * 4 / 2; // 500ms max internal queue

        public static WasapiStream CreateEndpointStream(string deviceId, bool isCaptureMic, string tag)
        {
            try
            {
                var enumerator = (NativeInterop.IMMDeviceEnumerator)new NativeInterop.MMDeviceEnumeratorComObject();
                NativeInterop.IMMDevice device = null;
                int hr;
                if (string.IsNullOrEmpty(deviceId))
                {
                    hr = enumerator.GetDefaultAudioEndpoint(isCaptureMic ? 1 : 0, 0, out device);
                }
                else
                {
                    hr = enumerator.GetDevice(deviceId, out device);
                    if (hr != 0 || device == null)
                        hr = enumerator.GetDefaultAudioEndpoint(isCaptureMic ? 1 : 0, 0, out device);
                }
                Marshal.ReleaseComObject(enumerator);
                if (hr != 0 || device == null) return null;

                Guid iidAudioClient = typeof(NativeInterop.IAudioClient).GUID;
                object oac;
                hr = device.Activate(ref iidAudioClient, 1, IntPtr.Zero, out oac);
                Marshal.ReleaseComObject(device);
                if (hr != 0 || oac == null) return null;

                var ac = (NativeInterop.IAudioClient)oac;
                uint flags = 0x80000000 | 0x08000000; // AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
                if (!isCaptureMic) flags |= 0x00020000; // AUDCLNT_STREAMFLAGS_LOOPBACK

                var wfx = CreateStandardWaveFormat();
                hr = ac.Initialize(0, flags, 10000000, 0, ref wfx, IntPtr.Zero);
                if (hr != 0)
                {
                    Marshal.ReleaseComObject(ac);
                    return null;
                }

                Guid iidCapture = typeof(NativeInterop.IAudioCaptureClient).GUID;
                object ocap;
                hr = ac.GetService(ref iidCapture, out ocap);
                if (hr != 0 || ocap == null)
                {
                    Marshal.ReleaseComObject(ac);
                    return null;
                }

                var cap = (NativeInterop.IAudioCaptureClient)ocap;
                ac.Start();
                return new WasapiStream { Client = ac, Capture = cap, Tag = tag };
            }
            catch
            {
                return null;
            }
        }

        public static WasapiStream CreateProcessLoopbackStream(uint processId, bool includeProcessTree, string tag)
        {
            if (processId == 0) return null;
            IntPtr pParms = IntPtr.Zero;
            IntPtr pPropVar = IntPtr.Zero;
            try
            {
                var parms = new NativeInterop.AUDIOCLIENT_ACTIVATION_PARAMS
                {
                    ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                    ProcessLoopbackParams = new NativeInterop.AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                    {
                        TargetProcessId = processId,
                        ProcessLoopbackMode = includeProcessTree ? 0 : 1
                    }
                };
                int size = Marshal.SizeOf(parms);
                pParms = Marshal.AllocCoTaskMem(size);
                Marshal.StructureToPtr(parms, pParms, false);

                var propVar = new NativeInterop.PROPVARIANT_BLOB
                {
                    vt = 65, // VT_BLOB
                    cbSize = (uint)size,
                    pBlobData = pParms
                };
                pPropVar = Marshal.AllocCoTaskMem(Marshal.SizeOf(propVar));
                Marshal.StructureToPtr(propVar, pPropVar, false);

                Guid iidAC = typeof(NativeInterop.IAudioClient).GUID;
                var handler = new NativeInterop.AudioActivationHandler();
                NativeInterop.IActivateAudioInterfaceAsyncOperation op;
                int hr = NativeInterop.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iidAC, pPropVar, handler, out op);
                if (hr != 0) return null;

                if (!handler.DoneEvent.WaitOne(2000) || handler.ActivateResult != 0 || handler.ActivatedInterface == null)
                    return null;

                var ac = (NativeInterop.IAudioClient)handler.ActivatedInterface;
                uint flags = 0x00020000 | 0x80000000 | 0x08000000; // LOOPBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
                var wfx = CreateStandardWaveFormat();
                hr = ac.Initialize(0, flags, 10000000, 0, ref wfx, IntPtr.Zero);
                if (hr != 0)
                {
                    Marshal.ReleaseComObject(ac);
                    return null;
                }

                Guid iidCapture = typeof(NativeInterop.IAudioCaptureClient).GUID;
                object ocap;
                hr = ac.GetService(ref iidCapture, out ocap);
                if (hr != 0 || ocap == null)
                {
                    Marshal.ReleaseComObject(ac);
                    return null;
                }

                var cap = (NativeInterop.IAudioCaptureClient)ocap;
                ac.Start();
                return new WasapiStream { Client = ac, Capture = cap, TargetPid = processId, Tag = tag };
            }
            catch
            {
                return null;
            }
            finally
            {
                if (pPropVar != IntPtr.Zero) Marshal.FreeCoTaskMem(pPropVar);
                if (pParms != IntPtr.Zero) Marshal.FreeCoTaskMem(pParms);
            }
        }

        private static NativeInterop.WAVEFORMATEX CreateStandardWaveFormat()
        {
            return new NativeInterop.WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = 2,
                nSamplesPerSec = 48000,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = 48000 * 4,
                cbSize = 0
            };
        }

        public void PollAvailablePackets()
        {
            if (_disposed || Capture == null) return;
            try
            {
                uint packetLength;
                while (Capture.GetNextPacketSize(out packetLength) == 0 && packetLength > 0)
                {
                    IntPtr pData;
                    uint numFrames;
                    uint flags;
                    ulong devPos, qpcPos;
                    int hr = Capture.GetBuffer(out pData, out numFrames, out flags, out devPos, out qpcPos);
                    if (hr != 0) break;

                    int byteCount = (int)(numFrames * 4);
                    if (byteCount > 0)
                    {
                        byte[] temp = new byte[byteCount];
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && pData != IntPtr.Zero)
                        {
                            Marshal.Copy(pData, temp, 0, byteCount);
                        }
                        lock (_lock)
                        {
                            for (int i = 0; i < byteCount; i++)
                                _ring.Enqueue(temp[i]);
                            while (_ring.Count > MaxRingBytes)
                            {
                                // Drop in multiples of 4 bytes (1 stereo frame)
                                _ring.Dequeue(); _ring.Dequeue(); _ring.Dequeue(); _ring.Dequeue();
                            }
                        }
                    }
                    Capture.ReleaseBuffer(numFrames);
                }
            }
            catch { }
        }

        public int ReadBytes(byte[] dest, int count)
        {
            lock (_lock)
            {
                int avail = (_ring.Count / 4) * 4;
                int toRead = Math.Min(count, avail);
                for (int i = 0; i < toRead; i++)
                    dest[i] = _ring.Dequeue();
                for (int i = toRead; i < count; i++)
                    dest[i] = 0;
                return toRead;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (Client != null) Client.Stop(); } catch { }
            try { if (Capture != null) Marshal.ReleaseComObject(Capture); } catch { }
            try { if (Client != null) Marshal.ReleaseComObject(Client); } catch { }
            Capture = null;
            Client = null;
        }
    }

    internal class AudioCaptureMixer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public IntPtr AffinityMask;
            public IntPtr BasePriority;
            public UIntPtr UniqueProcessId;
            public UIntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle, int processInformationClass,
            out PROCESS_BASIC_INFORMATION processInformation,
            int processInformationLength, out int returnLength);

        private AppConfig _config;
        private readonly Action<AudioChunk> _onChunkReady;
        private readonly Func<long> _getClockHns;
        private Thread _thread;
        private volatile bool _running;

        private WasapiStream _systemStream;
        private WasapiStream _secondaryDeviceStream;
        private readonly Dictionary<uint, WasapiStream> _appProcessStreams = new Dictionary<uint, WasapiStream>();
        private WasapiStream _micStream;

        private uint _currentGamePid;
        private uint _isolatedExcludePid;

        // Live Peak levels (0.0f .. 1.0f) for UI meters
        public volatile float SystemPeakLevel;
        public volatile float AppPeakLevel;
        public volatile float MicPeakLevel;
        public volatile int ActiveAppStreamCount;

        public AudioCaptureMixer(AppConfig config, Func<long> getClockHns, Action<AudioChunk> onChunkReady)
        {
            _config = config.Clone();
            _getClockHns = getClockHns;
            _onChunkReady = onChunkReady;
        }

        public void UpdateLiveVolumesAndMute(AppConfig updated)
        {
            _config.SystemAudioVolumePercent = updated.SystemAudioVolumePercent;
            _config.AppAudioVolumePercent = updated.AppAudioVolumePercent;
            _config.MicVolumePercent = updated.MicVolumePercent;
            _config.MicMuted = updated.MicMuted;
            _config.EnableSystemAudio = updated.EnableSystemAudio;
            _config.EnableAppAudio = updated.EnableAppAudio;
            _config.EnableMicAudio = updated.EnableMicAudio;
            _config.IsolationMode = updated.IsolationMode;
            _config.AppAudioProcesses = updated.AppAudioProcesses;
        }

        public void SetTargetGameProcessId(uint pid)
        {
            _currentGamePid = pid;
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(MixerLoop)
            {
                IsBackground = true,
                Name = "MedalClone_AudioMixer",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            if (_thread != null && _thread.IsAlive)
            {
                _thread.Join(1000);
            }
            DisposeAllStreams();
        }

        private static uint GetParentPid(Process proc)
        {
            try
            {
                PROCESS_BASIC_INFORMATION pbi;
                int retLen;
                if (NtQueryInformationProcess(proc.Handle, 0, out pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out retLen) == 0)
                {
                    return (uint)pbi.InheritedFromUniqueProcessId.ToUInt64();
                }
            }
            catch { }
            return 0;
        }

        private List<uint> FindRootAppPids(List<string> processNames)
        {
            var rootPids = new List<uint>();
            if (processNames == null || processNames.Count == 0) return rootPids;

            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            foreach (string name in processNames)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(name);
                    if (procs == null || procs.Length == 0) continue;

                    var pidSet = new HashSet<uint>();
                    foreach (var p in procs)
                    {
                        if ((uint)p.Id != selfPid)
                            pidSet.Add((uint)p.Id);
                    }

                    foreach (var p in procs)
                    {
                        uint pid = (uint)p.Id;
                        if (pid == selfPid) { p.Dispose(); continue; }
                        uint parentPid = GetParentPid(p);
                        // If parent is not another instance of the same process name, it's a root process for that tree!
                        if (!pidSet.Contains(parentPid))
                        {
                            rootPids.Add(pid);
                        }
                        p.Dispose();
                    }
                }
                catch { }
            }
            return rootPids;
        }

        private void RefreshStreamsIfNeeded(bool forceRefreshApps)
        {
            List<string> configuredApps = _config.GetParsedAppAudioProcessNames();
            List<uint> desiredAppPids = forceRefreshApps ? FindRootAppPids(configuredApps) : null;

            if (desiredAppPids != null)
            {
                // Remove dead or unselected process streams
                var toRemove = new List<uint>();
                foreach (var kv in _appProcessStreams)
                {
                    if (!desiredAppPids.Contains(kv.Key))
                    {
                        kv.Value.Dispose();
                        toRemove.Add(kv.Key);
                    }
                }
                foreach (uint k in toRemove) _appProcessStreams.Remove(k);

                // Add newly found process streams
                foreach (uint pid in desiredAppPids)
                {
                    if (!_appProcessStreams.ContainsKey(pid))
                    {
                        var s = WasapiStream.CreateProcessLoopbackStream(pid, true, "App_" + pid);
                        if (s != null) _appProcessStreams[pid] = s;
                    }
                }
            }

            // Secondary Output Device (e.g., Headset Chat channel for Discord)
            if (!string.IsNullOrEmpty(_config.SecondaryAudioDeviceId))
            {
                if (_secondaryDeviceStream == null)
                    _secondaryDeviceStream = WasapiStream.CreateEndpointStream(_config.SecondaryAudioDeviceId, false, "SecondaryOutput");
            }
            else if (_secondaryDeviceStream != null)
            {
                _secondaryDeviceStream.Dispose();
                _secondaryDeviceStream = null;
            }

            ActiveAppStreamCount = _appProcessStreams.Count + (_secondaryDeviceStream != null ? 1 : 0);

            // System / Game Audio Stream
            if (_config.IsolationMode == AudioIsolationMode.GameAndSelectedAppsOnly)
            {
                uint targetPid = _currentGamePid;
                if (_systemStream != null && _systemStream.TargetPid != targetPid)
                {
                    _systemStream.Dispose();
                    _systemStream = null;
                }
                if (_systemStream == null && targetPid != 0)
                {
                    _systemStream = WasapiStream.CreateProcessLoopbackStream(targetPid, true, "Game_" + targetPid);
                }
            }
            else
            {
                // AllSystemAudio mode:
                // If user is using default output device AND has a single isolated App Audio process tree (e.g. Discord.exe),
                // we can use EXCLUDE_TARGET_PROCESS_TREE for that PID so Discord volume/mute is 100% independent without doubling!
                uint excludePid = 0;
                if (string.IsNullOrEmpty(_config.SystemAudioDeviceId) && _appProcessStreams.Count > 0)
                {
                    foreach (uint pid in _appProcessStreams.Keys) { excludePid = pid; break; }
                }

                if (_systemStream == null || _isolatedExcludePid != excludePid)
                {
                    if (_systemStream != null) { _systemStream.Dispose(); _systemStream = null; }
                    _isolatedExcludePid = excludePid;
                    if (excludePid != 0)
                    {
                        _systemStream = WasapiStream.CreateProcessLoopbackStream(excludePid, false, "SystemExclude_" + excludePid);
                    }
                    if (_systemStream == null)
                    {
                        _isolatedExcludePid = 0;
                        _systemStream = WasapiStream.CreateEndpointStream(_config.SystemAudioDeviceId, false, "SystemLoopback");
                    }
                }
            }

            // Microphone Stream
            if (_micStream == null)
            {
                _micStream = WasapiStream.CreateEndpointStream(_config.MicDeviceId, true, "Mic");
            }
        }

        private void MixerLoop()
        {
            const int ChunkMs = 20;
            const int SamplesPerChunk = (48000 * ChunkMs) / 1000; // 960 stereo frames
            const int StereoShortsPerChunk = SamplesPerChunk * 2; // 1920 shorts
            const int BytesPerChunk = StereoShortsPerChunk * 2;   // 3840 bytes
            const long ChunkDurationHns = ChunkMs * 10000L;       // 200,000 hns

            byte[] sysBuf = new byte[BytesPerChunk];
            byte[] appBuf = new byte[BytesPerChunk];
            byte[] appTempBuf = new byte[BytesPerChunk];
            byte[] micBuf = new byte[BytesPerChunk];

            RefreshStreamsIfNeeded(true);
            var sw = Stopwatch.StartNew();
            long nextTickMs = ChunkMs;
            int refreshCounter = 0;

            while (_running)
            {
                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs < nextTickMs)
                {
                    int sleepMs = (int)(nextTickMs - nowMs);
                    if (sleepMs > 1) Thread.Sleep(sleepMs - 1);
                    else Thread.SpinWait(200);
                    continue;
                }
                nextTickMs += ChunkMs;
                if (nowMs - nextTickMs > 100)
                    nextTickMs = nowMs + ChunkMs;

                long chunkTimestampHns = _getClockHns() - ChunkDurationHns;
                if (chunkTimestampHns < 0) chunkTimestampHns = 0;

                // Periodically refresh process loopback streams every ~2 seconds (100 ticks)
                refreshCounter++;
                if (refreshCounter >= 100)
                {
                    refreshCounter = 0;
                    RefreshStreamsIfNeeded(true);
                }
                else if (_config.IsolationMode == AudioIsolationMode.GameAndSelectedAppsOnly &&
                         (_systemStream == null || _systemStream.TargetPid != _currentGamePid))
                {
                    RefreshStreamsIfNeeded(false);
                }

                // 1. Poll & Read System/Game Audio
                Array.Clear(sysBuf, 0, BytesPerChunk);
                if (_systemStream != null)
                {
                    _systemStream.PollAvailablePackets();
                    _systemStream.ReadBytes(sysBuf, BytesPerChunk);
                }

                // 2. Poll & Read Application Audio (Process Loopback streams + optional Secondary Device)
                Array.Clear(appBuf, 0, BytesPerChunk);
                foreach (var kv in _appProcessStreams)
                {
                    kv.Value.PollAvailablePackets();
                    int read = kv.Value.ReadBytes(appTempBuf, BytesPerChunk);
                    if (read > 0) AccumulatePcm(appBuf, appTempBuf, BytesPerChunk);
                }
                if (_secondaryDeviceStream != null)
                {
                    _secondaryDeviceStream.PollAvailablePackets();
                    int read = _secondaryDeviceStream.ReadBytes(appTempBuf, BytesPerChunk);
                    if (read > 0) AccumulatePcm(appBuf, appTempBuf, BytesPerChunk);
                }

                // 3. Poll & Read Microphone Audio
                Array.Clear(micBuf, 0, BytesPerChunk);
                if (_micStream != null)
                {
                    _micStream.PollAvailablePackets();
                    _micStream.ReadBytes(micBuf, BytesPerChunk);
                }

                // Compute volumes & mix into final chunk
                float sysVol = _config.EnableSystemAudio ? (_config.SystemAudioVolumePercent / 100.0f) : 0.0f;
                float appVol = _config.EnableAppAudio ? (_config.AppAudioVolumePercent / 100.0f) : 0.0f;
                float micVol = (_config.EnableMicAudio && !_config.MicMuted) ? (_config.MicVolumePercent / 100.0f) : 0.0f;

                byte[] mixed = new byte[BytesPerChunk];
                int maxSys = 0, maxApp = 0, maxMic = 0;

                for (int i = 0; i < BytesPerChunk; i += 2)
                {
                    short sSys = (short)(sysBuf[i] | (sysBuf[i + 1] << 8));
                    short sApp = (short)(appBuf[i] | (appBuf[i + 1] << 8));
                    short sMic = (short)(micBuf[i] | (micBuf[i + 1] << 8));

                    int absSys = sSys == short.MinValue ? 32767 : Math.Abs(sSys);
                    int absApp = sApp == short.MinValue ? 32767 : Math.Abs(sApp);
                    int absMic = sMic == short.MinValue ? 32767 : Math.Abs(sMic);
                    if (absSys > maxSys) maxSys = absSys;
                    if (absApp > maxApp) maxApp = absApp;
                    if (absMic > maxMic) maxMic = absMic;

                    int mixedSample = (int)(sSys * sysVol + sApp * appVol + sMic * micVol);
                    if (mixedSample > 32767) mixedSample = 32767;
                    else if (mixedSample < -32768) mixedSample = -32768;

                    mixed[i] = (byte)(mixedSample & 0xFF);
                    mixed[i + 1] = (byte)((mixedSample >> 8) & 0xFF);
                }

                SystemPeakLevel = Math.Min(1.0f, (maxSys / 32767.0f) * sysVol);
                AppPeakLevel = Math.Min(1.0f, (maxApp / 32767.0f) * appVol);
                MicPeakLevel = Math.Min(1.0f, (maxMic / 32767.0f) * micVol);

                if (_onChunkReady != null)
                {
                    _onChunkReady(new AudioChunk
                    {
                        PcmData = mixed,
                        TimestampHns = chunkTimestampHns,
                        DurationHns = ChunkDurationHns
                    });
                }
            }
        }

        private static void AccumulatePcm(byte[] acc, byte[] add, int byteLen)
        {
            for (int i = 0; i < byteLen; i += 2)
            {
                short s1 = (short)(acc[i] | (acc[i + 1] << 8));
                short s2 = (short)(add[i] | (add[i + 1] << 8));
                int sum = s1 + s2;
                if (sum > 32767) sum = 32767;
                else if (sum < -32768) sum = -32768;
                acc[i] = (byte)(sum & 0xFF);
                acc[i + 1] = (byte)((sum >> 8) & 0xFF);
            }
        }

        private void DisposeAllStreams()
        {
            if (_systemStream != null) { _systemStream.Dispose(); _systemStream = null; }
            if (_secondaryDeviceStream != null) { _secondaryDeviceStream.Dispose(); _secondaryDeviceStream = null; }
            foreach (var kv in _appProcessStreams) kv.Value.Dispose();
            _appProcessStreams.Clear();
            if (_micStream != null) { _micStream.Dispose(); _micStream = null; }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
