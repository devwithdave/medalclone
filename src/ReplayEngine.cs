using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MedalClone
{
    public class EncodedVideoPacket
    {
        public byte[] Data;
        public long TimestampHns;
        public long DurationHns;
        public bool IsKeyFrame;
    }

    public class ClipSavedEventArgs : EventArgs
    {
        public string FilePath;
        public double DurationSeconds;
        public long FileSizeBytes;
        public string TargetName;
        public bool IsManualRecording;
    }

    public class ReplayEngine : IDisposable
    {
        private AppConfig _config;
        private Thread _captureThread;
        private volatile bool _running;
        private volatile bool _savingClip;

        private readonly Stopwatch _masterClock = new Stopwatch();
        private AudioCaptureMixer _audioMixer;

        // Circular Replay Buffer state
        private readonly object _bufferLock = new object();
        private readonly List<EncodedVideoPacket> _videoBuffer = new List<EncodedVideoPacket>(4096);
        private readonly List<AudioChunk> _audioBuffer = new List<AudioChunk>(4096);
        private long _bufferedVideoBytes;
        private long _bufferedAudioBytes;
        private byte[] _h264SequenceHeader;
        private int _currentOutWidth = 1920;
        private int _currentOutHeight = 1080;
        private int _currentFps = 60;
        private int _currentBitrate = 15000000;

        // Manual recording state
        private readonly object _manualRecLock = new object();
        private bool _isManualRecording;
        private readonly List<EncodedVideoPacket> _manualVideoPackets = new List<EncodedVideoPacket>();
        private readonly List<AudioChunk> _manualAudioChunks = new List<AudioChunk>();
        private long _manualRecStartHns;
        private string _manualRecTargetName = "Desktop";

        // Live telemetry for UI
        public volatile float CurrentFps;
        public volatile string ActiveTargetName = "Desktop";
        public volatile string CapturePathStatus = "Initializing...";
        public volatile string StatusText = "Idle";
        public volatile string LastError = "";
        public bool IsRunning { get { return _running; } }
        public bool IsSavingClip { get { return _savingClip; } }
        public bool IsManualRecording { get { lock (_manualRecLock) return _isManualRecording; } }

        public event EventHandler<ClipSavedEventArgs> OnClipSaved;
        public event EventHandler<string> OnStatusChanged;

        public ReplayEngine(AppConfig config)
        {
            _config = config.Clone();
        }

        public float SystemPeakLevel { get { return _audioMixer != null ? _audioMixer.SystemPeakLevel : 0f; } }
        public float AppPeakLevel { get { return _audioMixer != null ? _audioMixer.AppPeakLevel : 0f; } }
        public float MicPeakLevel { get { return _audioMixer != null ? _audioMixer.MicPeakLevel : 0f; } }
        public int ActiveAppStreamCount { get { return _audioMixer != null ? _audioMixer.ActiveAppStreamCount : 0; } }

        public void GetBufferStats(out double secondsBuffered, out long totalMemoryBytes, out double manualRecSeconds)
        {
            lock (_bufferLock)
            {
                totalMemoryBytes = _bufferedVideoBytes + _bufferedAudioBytes;
                if (_videoBuffer.Count >= 2)
                {
                    long spanHns = _videoBuffer[_videoBuffer.Count - 1].TimestampHns - _videoBuffer[0].TimestampHns + _videoBuffer[0].DurationHns;
                    secondsBuffered = Math.Max(0.0, Math.Min(_config.ClipLengthSeconds, spanHns / 10000000.0));
                }
                else
                {
                    secondsBuffered = 0.0;
                }
            }
            lock (_manualRecLock)
            {
                if (_isManualRecording)
                    manualRecSeconds = Math.Max(0.0, (GetClockHns() - _manualRecStartHns) / 10000000.0);
                else
                    manualRecSeconds = 0.0;
            }
        }

        public long GetClockHns()
        {
            return (long)(_masterClock.Elapsed.TotalSeconds * 10000000.0);
        }

        public void UpdateLiveAudioSettings(AppConfig updated)
        {
            // Update all settings that can be applied seamlessly without resetting the video encoder
            _config.TargetMode = updated.TargetMode;
            _config.CaptureBackend = updated.CaptureBackend;
            _config.SpecificWindowProcess = updated.SpecificWindowProcess;
            _config.SpecificWindowTitle = updated.SpecificWindowTitle;
            _config.CropToWindowInGameMode = updated.CropToWindowInGameMode;
            _config.CaptureMouseCursor = updated.CaptureMouseCursor;
            _config.ClipLengthSeconds = updated.ClipLengthSeconds;
            _config.AudioBitrateKbps = updated.AudioBitrateKbps;

            _config.SystemAudioVolumePercent = updated.SystemAudioVolumePercent;
            _config.AppAudioVolumePercent = updated.AppAudioVolumePercent;
            _config.MicVolumePercent = updated.MicVolumePercent;
            _config.MicMuted = updated.MicMuted;
            _config.EnableSystemAudio = updated.EnableSystemAudio;
            _config.EnableAppAudio = updated.EnableAppAudio;
            _config.EnableMicAudio = updated.EnableMicAudio;
            _config.IsolationMode = updated.IsolationMode;
            _config.AppAudioProcesses = updated.AppAudioProcesses;

            _config.SaveFolder = updated.SaveFolder;
            _config.PlaySoundOnClip = updated.PlaySoundOnClip;
            _config.ShowNotificationOnClip = updated.ShowNotificationOnClip;

            if (_audioMixer != null)
                _audioMixer.UpdateLiveVolumesAndMute(updated);
        }

        public void RestartWithConfig(AppConfig newConfig)
        {
            bool wasRunning = _running;
            Stop();
            _config = newConfig.Clone();
            if (wasRunning) Start();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;

            lock (_bufferLock)
            {
                _videoBuffer.Clear();
                _audioBuffer.Clear();
                _bufferedVideoBytes = 0;
                _bufferedAudioBytes = 0;
            }

            _masterClock.Restart();
            _audioMixer = new AudioCaptureMixer(_config, GetClockHns, OnAudioChunkCaptured);
            _audioMixer.Start();

            _captureThread = new Thread(CaptureAndEncodeLoop)
            {
                IsBackground = true,
                Name = "MedalClone_VideoCapture",
                Priority = ThreadPriority.AboveNormal
            };
            _captureThread.Start();
            SetStatus("Buffering Instant Replay");
        }

        public void Stop()
        {
            if (!_running) return;
            if (IsManualRecording)
            {
                StopManualRecording();
            }
            _running = false;
            if (_audioMixer != null)
            {
                _audioMixer.Stop();
                _audioMixer.Dispose();
                _audioMixer = null;
            }
            if (_captureThread != null && _captureThread.IsAlive)
            {
                _captureThread.Join(2000);
            }
            CurrentFps = 0;
            SetStatus("Paused");
        }

        private void SetStatus(string status)
        {
            StatusText = status;
            var handler = OnStatusChanged;
            if (handler != null)
            {
                try { handler(this, status); } catch { }
            }
        }

        private void OnAudioChunkCaptured(AudioChunk chunk)
        {
            if (!_running) return;
            lock (_bufferLock)
            {
                _audioBuffer.Add(chunk);
                _bufferedAudioBytes += chunk.PcmData.Length;
            }
            lock (_manualRecLock)
            {
                if (_isManualRecording && chunk.TimestampHns >= _manualRecStartHns)
                {
                    _manualAudioChunks.Add(chunk);
                }
            }
        }

        private void AddVideoPacketToBuffer(EncodedVideoPacket pkt)
        {
            long maxKeepHns = (_config.ClipLengthSeconds + 3L) * 10000000L;
            long cutoffHns = pkt.TimestampHns - maxKeepHns;

            lock (_bufferLock)
            {
                _videoBuffer.Add(pkt);
                _bufferedVideoBytes += pkt.Data.Length;

                // Find the latest keyframe at or before cutoffHns so we can safely trim everything before it
                if (_videoBuffer.Count > 60 && _videoBuffer[0].TimestampHns < cutoffHns)
                {
                    int trimCount = 0;
                    for (int i = 1; i < _videoBuffer.Count; i++)
                    {
                        if (_videoBuffer[i].TimestampHns > cutoffHns)
                            break;
                        if (_videoBuffer[i].IsKeyFrame)
                            trimCount = i;
                    }
                    if (trimCount > 0)
                    {
                        for (int i = 0; i < trimCount; i++)
                            _bufferedVideoBytes -= _videoBuffer[i].Data.Length;
                        _videoBuffer.RemoveRange(0, trimCount);

                        long earliestVideoTs = _videoBuffer[0].TimestampHns;
                        int audioTrim = 0;
                        while (audioTrim < _audioBuffer.Count && _audioBuffer[audioTrim].TimestampHns + _audioBuffer[audioTrim].DurationHns < earliestVideoTs)
                        {
                            _bufferedAudioBytes -= _audioBuffer[audioTrim].PcmData.Length;
                            audioTrim++;
                        }
                        if (audioTrim > 0)
                            _audioBuffer.RemoveRange(0, audioTrim);
                    }
                }
            }

            lock (_manualRecLock)
            {
                if (_isManualRecording)
                {
                    if (_manualVideoPackets.Count == 0 && !pkt.IsKeyFrame)
                    {
                        // Wait for keyframe
                    }
                    else
                    {
                        _manualVideoPackets.Add(pkt);
                    }
                }
            }
        }

        public bool TriggerInstantClipSave()
        {
            if (!_running || _savingClip) return false;

            List<EncodedVideoPacket> vSlice;
            List<AudioChunk> aSlice;
            byte[] seqHeader;
            int w, h, fps, bitrate, audioBitrate;
            string saveFolder, targetName;
            bool playSound;

            lock (_bufferLock)
            {
                if (_videoBuffer.Count < 2) return false;

                long latestTs = _videoBuffer[_videoBuffer.Count - 1].TimestampHns;
                long desiredStartTs = latestTs - (_config.ClipLengthSeconds * 10000000L);

                // Find keyframe at or just before desiredStartTs (or earliest keyframe available)
                int startIdx = 0;
                for (int i = _videoBuffer.Count - 1; i >= 0; i--)
                {
                    if (_videoBuffer[i].IsKeyFrame)
                    {
                        startIdx = i;
                        if (_videoBuffer[i].TimestampHns <= desiredStartTs)
                            break;
                    }
                }

                vSlice = new List<EncodedVideoPacket>(_videoBuffer.Count - startIdx);
                for (int i = startIdx; i < _videoBuffer.Count; i++)
                    vSlice.Add(_videoBuffer[i]);

                long actualStartTs = vSlice[0].TimestampHns;
                aSlice = new List<AudioChunk>();
                for (int i = 0; i < _audioBuffer.Count; i++)
                {
                    if (_audioBuffer[i].TimestampHns + _audioBuffer[i].DurationHns >= actualStartTs &&
                        _audioBuffer[i].TimestampHns <= latestTs + 500000L)
                    {
                        aSlice.Add(_audioBuffer[i]);
                    }
                }

                seqHeader = _h264SequenceHeader;
                w = _currentOutWidth;
                h = _currentOutHeight;
                fps = _currentFps;
                bitrate = _currentBitrate;
                audioBitrate = _config.AudioBitrateKbps;
                saveFolder = _config.SaveFolder;
                targetName = SanitizeFileNamePart(ActiveTargetName);
                playSound = _config.PlaySoundOnClip;
            }

            _savingClip = true;
            SetStatus("Saving Clip...");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    SavePacketsToMp4(vSlice, aSlice, seqHeader, w, h, fps, bitrate, audioBitrate, saveFolder, targetName, false, playSound);
                }
                finally
                {
                    _savingClip = false;
                    SetStatus(_running ? "Buffering Instant Replay" : "Paused");
                }
            });
            return true;
        }

        public void ToggleManualRecording()
        {
            if (!_running) return;
            bool stopNow = false;
            lock (_manualRecLock)
            {
                if (_isManualRecording)
                {
                    stopNow = true;
                }
                else
                {
                    _manualVideoPackets.Clear();
                    _manualAudioChunks.Clear();
                    // Seed with the most recent keyframe from buffer so recording starts immediately
                    lock (_bufferLock)
                    {
                        for (int i = _videoBuffer.Count - 1; i >= 0; i--)
                        {
                            if (_videoBuffer[i].IsKeyFrame)
                            {
                                _manualRecStartHns = _videoBuffer[i].TimestampHns;
                                for (int j = i; j < _videoBuffer.Count; j++)
                                    _manualVideoPackets.Add(_videoBuffer[j]);
                                for (int j = 0; j < _audioBuffer.Count; j++)
                                {
                                    if (_audioBuffer[j].TimestampHns >= _manualRecStartHns)
                                        _manualAudioChunks.Add(_audioBuffer[j]);
                                }
                                break;
                            }
                        }
                        if (_manualVideoPackets.Count == 0)
                            _manualRecStartHns = GetClockHns();
                    }
                    _manualRecTargetName = SanitizeFileNamePart(ActiveTargetName);
                    _isManualRecording = true;
                    if (_config.PlaySoundOnClip) PlaySynthesizedChime(true, false);
                    SetStatus("Recording Manual Clip...");
                }
            }
            if (stopNow)
            {
                StopManualRecording();
            }
        }

        public void StopManualRecording()
        {
            List<EncodedVideoPacket> vSlice = null;
            List<AudioChunk> aSlice = null;
            string targetName = "Desktop";

            lock (_manualRecLock)
            {
                if (!_isManualRecording) return;
                _isManualRecording = false;
                vSlice = new List<EncodedVideoPacket>(_manualVideoPackets);
                aSlice = new List<AudioChunk>(_manualAudioChunks);
                targetName = _manualRecTargetName;
                _manualVideoPackets.Clear();
                _manualAudioChunks.Clear();
            }

            SetStatus("Buffering Instant Replay");
            if (vSlice != null && vSlice.Count >= 2)
            {
                byte[] seqHeader;
                int w, h, fps, bitrate, audioBitrate;
                string saveFolder;
                bool playSound;
                lock (_bufferLock)
                {
                    seqHeader = _h264SequenceHeader;
                    w = _currentOutWidth;
                    h = _currentOutHeight;
                    fps = _currentFps;
                    bitrate = _currentBitrate;
                    audioBitrate = _config.AudioBitrateKbps;
                    saveFolder = _config.SaveFolder;
                    playSound = _config.PlaySoundOnClip;
                }

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    SavePacketsToMp4(vSlice, aSlice, seqHeader, w, h, fps, bitrate, audioBitrate, saveFolder, targetName, true, playSound);
                });
            }
        }

        private void SavePacketsToMp4(
            List<EncodedVideoPacket> vPackets,
            List<AudioChunk> aChunks,
            byte[] seqHeader,
            int width, int height, int fps, int videoBitrate, int audioBitrateKbps,
            string saveFolder, string targetName, bool isManualRec, bool playSound)
        {
            string fullPath = null;
            bool success = false;
            NativeInterop.MFStartup(0x00020070, 0);
            try
            {
                if (vPackets == null || vPackets.Count == 0) return;
                if (string.IsNullOrEmpty(saveFolder))
                    saveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MedalClone");
                if (!Directory.Exists(saveFolder))
                    Directory.CreateDirectory(saveFolder);

                string prefix = isManualRec ? "Rec" : "Clip";
                string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                string fileName = string.Format("{0}_{1}_{2}.mp4", prefix, targetName, timestamp);
                fullPath = Path.Combine(saveFolder, fileName);

                int suffix = 1;
                while (File.Exists(fullPath))
                {
                    fileName = string.Format("{0}_{1}_{2}_{3}.mp4", prefix, targetName, timestamp, suffix++);
                    fullPath = Path.Combine(saveFolder, fileName);
                }

                NativeInterop.IMFSinkWriter writer;
                int hr = NativeInterop.MFCreateSinkWriterFromURL(fullPath, IntPtr.Zero, IntPtr.Zero, out writer);
                if (hr != 0 || writer == null)
                {
                    LastError = "MFCreateSinkWriterFromURL failed: 0x" + hr.ToString("X8");
                    return;
                }

                try
                {
                    // 1. Configure H.264 Passthrough Video Stream
                    NativeInterop.IMFMediaType videoType;
                    NativeInterop.MFCreateMediaType(out videoType);
                    videoType.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Video);
                    videoType.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFVideoFormat_H264);
                    videoType.SetUINT32(ref NativeInterop.MF_MT_AVG_BITRATE, (uint)videoBitrate);
                    videoType.SetUINT64(ref NativeInterop.MF_MT_FRAME_SIZE, ((ulong)(uint)width << 32) | (uint)height);
                    videoType.SetUINT64(ref NativeInterop.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
                    videoType.SetUINT64(ref NativeInterop.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
                    videoType.SetUINT32(ref NativeInterop.MF_MT_INTERLACE_MODE, 2);
                    if (seqHeader != null && seqHeader.Length > 0)
                    {
                        Guid MF_MT_MPEG_SEQUENCE_HEADER = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
                        videoType.SetBlob(ref MF_MT_MPEG_SEQUENCE_HEADER, seqHeader, seqHeader.Length);
                    }

                    uint videoStreamIdx;
                    writer.AddStream(videoType, out videoStreamIdx);
                    writer.SetInputMediaType(videoStreamIdx, videoType, IntPtr.Zero);

                    // 2. Configure AAC Audio Stream (48kHz, 16-bit Stereo PCM -> AAC)
                    NativeInterop.IMFMediaType aacOut, pcmIn;
                    NativeInterop.MFCreateMediaType(out aacOut);
                    aacOut.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Audio);
                    aacOut.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFAudioFormat_AAC);
                    aacOut.SetUINT32(ref NativeInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
                    aacOut.SetUINT32(ref NativeInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, 48000);
                    aacOut.SetUINT32(ref NativeInterop.MF_MT_AUDIO_NUM_CHANNELS, 2);
                    uint aacBytesPerSec = (uint)((audioBitrateKbps * 1000) / 8);
                    if (aacBytesPerSec != 16000 && aacBytesPerSec != 20000 && aacBytesPerSec != 24000)
                        aacBytesPerSec = 20000;
                    aacOut.SetUINT32(ref NativeInterop.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, aacBytesPerSec);

                    NativeInterop.MFCreateMediaType(out pcmIn);
                    pcmIn.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Audio);
                    pcmIn.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFAudioFormat_PCM);
                    pcmIn.SetUINT32(ref NativeInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
                    pcmIn.SetUINT32(ref NativeInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, 48000);
                    pcmIn.SetUINT32(ref NativeInterop.MF_MT_AUDIO_NUM_CHANNELS, 2);
                    pcmIn.SetUINT32(ref NativeInterop.MF_MT_AUDIO_BLOCK_ALIGNMENT, 4);
                    pcmIn.SetUINT32(ref NativeInterop.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 48000 * 4);

                    uint audioStreamIdx;
                    writer.AddStream(aacOut, out audioStreamIdx);
                    writer.SetInputMediaType(audioStreamIdx, pcmIn, IntPtr.Zero);

                    writer.BeginWriting();

                    long baseTs = vPackets[0].TimestampHns;

                    // Prepare audio list (ensure at least 1 chunk if empty)
                    var audioList = (aChunks != null && aChunks.Count > 0) ? aChunks : new List<AudioChunk>
                    {
                        new AudioChunk { PcmData = new byte[3840], TimestampHns = baseTs, DurationHns = 200000L }
                    };

                    // CRITICAL: Interleave Video and Audio samples by timestamp!
                    // IMFSinkWriter deadlocks if one stream gets >3 seconds ahead of the other stream.
                    int vIdx = 0;
                    int aIdx = 0;
                    long audioRunningTs = 0;

                    while (vIdx < vPackets.Count || aIdx < audioList.Count)
                    {
                        long nextVideoTs = long.MaxValue;
                        if (vIdx < vPackets.Count)
                        {
                            nextVideoTs = Math.Max(0L, vPackets[vIdx].TimestampHns - baseTs);
                        }

                        long nextAudioTs = (aIdx < audioList.Count) ? audioRunningTs : long.MaxValue;

                        if (nextVideoTs <= nextAudioTs && vIdx < vPackets.Count)
                        {
                            var pkt = vPackets[vIdx];
                            long relTs = nextVideoTs;
                            long dur = pkt.DurationHns;
                            if (vIdx + 1 < vPackets.Count)
                            {
                                long nextRelTs = Math.Max(relTs + 10000L, vPackets[vIdx + 1].TimestampHns - baseTs);
                                dur = nextRelTs - relTs;
                            }

                            NativeInterop.IMFSample sample;
                            NativeInterop.MFCreateSample(out sample);
                            NativeInterop.IMFMediaBuffer buf;
                            NativeInterop.MFCreateMemoryBuffer(pkt.Data.Length, out buf);
                            IntPtr p; int ml, cl;
                            buf.Lock(out p, out ml, out cl);
                            Marshal.Copy(pkt.Data, 0, p, pkt.Data.Length);
                            buf.Unlock();
                            buf.SetCurrentLength(pkt.Data.Length);

                            sample.AddBuffer(buf);
                            sample.SetSampleTime(relTs);
                            sample.SetSampleDuration(dur);
                            if (pkt.IsKeyFrame)
                                sample.SetUINT32(ref NativeInterop.MFSampleExtension_CleanPoint, 1);

                            writer.WriteSample(videoStreamIdx, sample);
                            Marshal.ReleaseComObject(buf);
                            Marshal.ReleaseComObject(sample);
                            vIdx++;
                        }
                        else if (aIdx < audioList.Count)
                        {
                            var chk = audioList[aIdx];
                            NativeInterop.IMFSample sample;
                            NativeInterop.MFCreateSample(out sample);
                            NativeInterop.IMFMediaBuffer buf;
                            NativeInterop.MFCreateMemoryBuffer(chk.PcmData.Length, out buf);
                            IntPtr p; int ml, cl;
                            buf.Lock(out p, out ml, out cl);
                            Marshal.Copy(chk.PcmData, 0, p, chk.PcmData.Length);
                            buf.Unlock();
                            buf.SetCurrentLength(chk.PcmData.Length);

                            sample.AddBuffer(buf);
                            sample.SetSampleTime(audioRunningTs);
                            sample.SetSampleDuration(chk.DurationHns);
                            audioRunningTs += chk.DurationHns;

                            writer.WriteSample(audioStreamIdx, sample);
                            Marshal.ReleaseComObject(buf);
                            Marshal.ReleaseComObject(sample);
                            aIdx++;
                        }
                    }

                    int finHr = writer.Finalize_();
                    success = (finHr == 0);
                    if (!success)
                        LastError = "Finalize failed: 0x" + finHr.ToString("X8");

                    Marshal.ReleaseComObject(videoType);
                    Marshal.ReleaseComObject(aacOut);
                    Marshal.ReleaseComObject(pcmIn);
                }
                finally
                {
                    Marshal.ReleaseComObject(writer);
                }

                if (success && fullPath != null && File.Exists(fullPath))
                {
                    var fi = new FileInfo(fullPath);
                    if (fi.Length > 256)
                    {
                        if (playSound)
                        {
                            PlaySynthesizedChime(false, true);
                        }

                        double durSec = (vPackets[vPackets.Count - 1].TimestampHns - vPackets[0].TimestampHns + vPackets[0].DurationHns) / 10000000.0;
                        var handler = OnClipSaved;
                        if (handler != null)
                        {
                            handler(this, new ClipSavedEventArgs
                            {
                                FilePath = fullPath,
                                DurationSeconds = durSec,
                                FileSizeBytes = fi.Length,
                                TargetName = targetName,
                                IsManualRecording = isManualRec
                            });
                        }
                    }
                    else
                    {
                        try { fi.Delete(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (!success && fullPath != null && File.Exists(fullPath))
                {
                    try { File.Delete(fullPath); } catch { }
                }
            }
            finally
            {
                NativeInterop.MFShutdown();
            }
        }

        private void CaptureAndEncodeLoop()
        {
            NativeInterop.MFStartup(0x00020070, 0);

            IntPtr pFactory = IntPtr.Zero;
            IntPtr pAdapter = IntPtr.Zero;
            IntPtr pOutput = IntPtr.Zero;
            IntPtr pDev = IntPtr.Zero;
            IntPtr pCtx = IntPtr.Zero;
            IntPtr pFrameTex = IntPtr.Zero;
            NativeInterop.IDXGIOutputDuplication dupl = null;
            WgcCaptureSession wgc = null;
            NativeInterop.IMFDXGIDeviceManager dxgiMgr = null;
            NativeInterop.IMFTransform vpMft = null;
            NativeInterop.IMFTransform h264Mft = null;

            IntPtr hdcScreen = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hbmDib = IntPtr.Zero;
            IntPtr hbmOld = IntPtr.Zero;
            IntPtr pDibBits = IntPtr.Zero;

            try
            {
                // 1. Select target Monitor
                List<MonitorInfo> monitors = AppConfig.EnumerateMonitors();
                MonitorInfo mon = monitors[0];
                if (!string.IsNullOrEmpty(_config.SelectedMonitorDevice))
                {
                    foreach (var m in monitors)
                    {
                        if (string.Equals(m.DeviceName, _config.SelectedMonitorDevice, StringComparison.OrdinalIgnoreCase))
                        {
                            mon = m;
                            break;
                        }
                    }
                }

                int srcW = Math.Max(64, mon.Width);
                int srcH = Math.Max(64, mon.Height);

                // Calculate output resolution (even dimensions)
                int outH = _config.OutputHeight <= 0 ? srcH : Math.Min(srcH, _config.OutputHeight);
                int outW = (int)Math.Round((double)srcW * outH / srcH);
                outW = (outW / 2) * 2;
                outH = (outH / 2) * 2;
                if (outW < 320) outW = 320;
                if (outH < 240) outH = 240;

                int fps = Math.Max(15, Math.Min(120, _config.Fps));
                int bitrate = Math.Max(2, Math.Min(100, _config.VideoBitrateMbps)) * 1000000;

                lock (_bufferLock)
                {
                    _currentOutWidth = outW;
                    _currentOutHeight = outH;
                    _currentFps = fps;
                    _currentBitrate = bitrate;
                }

                // 2. Initialize DXGI Adapter, Output, and D3D11 Device on that exact Adapter
                // Note: Do NOT call Marshal.ReleaseComObject on shared RCWs while their underlying IntPtrs are still in use!
                Guid iidFactory = typeof(NativeInterop.IDXGIFactory1).GUID;
                if (NativeInterop.CreateDXGIFactory1(ref iidFactory, out pFactory) == 0 && pFactory != IntPtr.Zero)
                {
                    var factory = (NativeInterop.IDXGIFactory1)Marshal.GetObjectForIUnknown(pFactory);
                    if (factory.EnumAdapters1((uint)mon.AdapterIndex, out pAdapter) == 0 && pAdapter != IntPtr.Zero)
                    {
                        var adapter = (NativeInterop.IDXGIAdapter1)Marshal.GetObjectForIUnknown(pAdapter);
                        adapter.EnumOutputs((uint)mon.OutputIndex, out pOutput);
                    }
                }

                int fl;
                int hr = NativeInterop.D3D11CreateDevice(
                    pAdapter,
                    pAdapter != IntPtr.Zero ? 0 : 1, // 0 = UNKNOWN when adapter specified, 1 = HARDWARE when null
                    IntPtr.Zero,
                    0x20, // D3D11_CREATE_DEVICE_BGRA_SUPPORT
                    null, 0, 7,
                    out pDev, out fl, out pCtx);

                if (hr != 0 || pDev == IntPtr.Zero)
                {
                    NativeInterop.D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, null, 0, 7, out pDev, out fl, out pCtx);
                }

                var mt = (NativeInterop.ID3D10Multithread)Marshal.GetObjectForIUnknown(pDev);
                mt.SetMultithreadProtected(true);

                var d3dDev = (NativeInterop.ID3D11Device)Marshal.GetObjectForIUnknown(pDev);
                var texDesc = new NativeInterop.D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)srcW,
                    Height = (uint)srcH,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                    SampleDesc = new NativeInterop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = 0,
                    BindFlags = 8 | 32, // SHADER_RESOURCE | RENDER_TARGET
                    CPUAccessFlags = 0,
                    MiscFlags = 0
                };
                d3dDev.CreateTexture2D(ref texDesc, IntPtr.Zero, out pFrameTex);

                IntPtr vtableCtx = Marshal.ReadIntPtr(pCtx);
                var copyResource = (NativeInterop.CopyResourceDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtableCtx, 47 * IntPtr.Size), typeof(NativeInterop.CopyResourceDelegate));
                var updateSubresource = (NativeInterop.UpdateSubresourceDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtableCtx, 48 * IntPtr.Size), typeof(NativeInterop.UpdateSubresourceDelegate));

                int lastDuplHr = 0;
                uint curTexW = (uint)srcW;
                uint curTexH = (uint)srcH;
                uint curTexFmt = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
                long nextDuplRetryMs = 0;
                if (pOutput != IntPtr.Zero)
                {
                    if (!TryCreateDuplication(pOutput, pDev, out dupl, out lastDuplHr))
                        nextDuplRetryMs = _masterClock.ElapsedMilliseconds + 1000;
                }

                // Set up GDI DIBSection for SpecificWindow capture and initial/fallback capture
                hdcScreen = NativeInterop.GetDC(IntPtr.Zero);
                hdcMem = NativeInterop.CreateCompatibleDC(hdcScreen);
                NativeInterop.SetStretchBltMode(hdcMem, 4); // HALFTONE
                var bmi = new NativeInterop.BITMAPINFO
                {
                    biSize = 40,
                    biWidth = srcW,
                    biHeight = -srcH, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };
                hbmDib = NativeInterop.CreateDIBSection(hdcScreen, ref bmi, 0, out pDibBits, IntPtr.Zero, 0);
                hbmOld = NativeInterop.SelectObject(hdcMem, hbmDib);

                // Seed pFrameTex with initial screen contents so even if the desktop is static on frame 0, it's never blank
                if (hdcScreen != IntPtr.Zero && pDibBits != IntPtr.Zero)
                {
                    NativeInterop.BitBlt(hdcMem, 0, 0, srcW, srcH, hdcScreen, mon.Left, mon.Top, NativeInterop.SRCCOPY);
                    updateSubresource(pCtx, pFrameTex, 0, IntPtr.Zero, pDibBits, (uint)(srcW * 4), 0);
                }

                // 3. Initialize GPU VideoProcessorMFT & Low-Latency H264 Encoder MFT
                uint resetToken;
                NativeInterop.MFCreateDXGIDeviceManager(out resetToken, out dxgiMgr);
                dxgiMgr.ResetDevice(pDev, resetToken);

                vpMft = (NativeInterop.IMFTransform)Activator.CreateInstance(Type.GetTypeFromCLSID(NativeInterop.CLSID_VideoProcessorMFT));
                IntPtr pDxgiMgr = Marshal.GetIUnknownForObject(dxgiMgr);
                vpMft.ProcessMessage(0x00000002, pDxgiMgr); // MFT_MESSAGE_SET_D3D_MANAGER
                Marshal.Release(pDxgiMgr);

                NativeInterop.IMFMediaType vpIn, vpOut;
                NativeInterop.MFCreateMediaType(out vpIn);
                vpIn.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Video);
                vpIn.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFVideoFormat_ARGB32);
                vpIn.SetUINT64(ref NativeInterop.MF_MT_FRAME_SIZE, ((ulong)(uint)srcW << 32) | (uint)srcH);
                vpIn.SetUINT64(ref NativeInterop.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
                vpIn.SetUINT64(ref NativeInterop.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
                vpIn.SetUINT32(ref NativeInterop.MF_MT_INTERLACE_MODE, 2);

                NativeInterop.MFCreateMediaType(out vpOut);
                vpOut.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Video);
                vpOut.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFVideoFormat_NV12);
                vpOut.SetUINT64(ref NativeInterop.MF_MT_FRAME_SIZE, ((ulong)(uint)outW << 32) | (uint)outH);
                vpOut.SetUINT64(ref NativeInterop.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
                vpOut.SetUINT64(ref NativeInterop.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
                vpOut.SetUINT32(ref NativeInterop.MF_MT_INTERLACE_MODE, 2);

                vpMft.SetInputType(0, vpIn, 0);
                vpMft.SetOutputType(0, vpOut, 0);
                vpMft.ProcessMessage(0x10000000, IntPtr.Zero); // BEGIN_STREAMING
                vpMft.ProcessMessage(0x10000003, IntPtr.Zero); // START_OF_STREAM

                h264Mft = (NativeInterop.IMFTransform)Activator.CreateInstance(Type.GetTypeFromCLSID(NativeInterop.CLSID_CMSH264EncoderMFT));
                var codecApi = h264Mft as NativeInterop.ICodecAPI;
                if (codecApi != null)
                {
                    var vTrue = new NativeInterop.VARIANT { vt = 11, boolVal = -1 };
                    codecApi.SetValue(ref NativeInterop.CODECAPI_AVLowLatencyMode, ref vTrue);
                    var vSpeed = new NativeInterop.VARIANT { vt = 19, uintVal = 33 }; // Fast encoding preset
                    codecApi.SetValue(ref NativeInterop.CODECAPI_AVEncCommonQualityVsSpeed, ref vSpeed);
                }

                NativeInterop.IMFMediaType h264Out;
                NativeInterop.MFCreateMediaType(out h264Out);
                h264Out.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Video);
                h264Out.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref NativeInterop.MFVideoFormat_H264);
                h264Out.SetUINT32(ref NativeInterop.MF_MT_AVG_BITRATE, (uint)bitrate);
                h264Out.SetUINT64(ref NativeInterop.MF_MT_FRAME_SIZE, ((ulong)(uint)outW << 32) | (uint)outH);
                h264Out.SetUINT64(ref NativeInterop.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
                h264Out.SetUINT64(ref NativeInterop.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
                h264Out.SetUINT32(ref NativeInterop.MF_MT_INTERLACE_MODE, 2);
                h264Out.SetUINT32(ref NativeInterop.MF_MT_MAX_KEYFRAME_SPACING, (uint)fps); // Keyframe every 1 second

                h264Mft.SetOutputType(0, h264Out, 0);
                h264Mft.SetInputType(0, vpOut, 0);
                h264Mft.ProcessMessage(0x10000000, IntPtr.Zero);
                h264Mft.ProcessMessage(0x10000003, IntPtr.Zero);

                // Extract H264 SPS/PPS sequence header for SinkWriter passthrough
                UpdateSequenceHeaderFromMft(h264Mft);

                Marshal.ReleaseComObject(vpIn);
                Marshal.ReleaseComObject(vpOut);
                Marshal.ReleaseComObject(h264Out);

                NativeInterop.MFT_OUTPUT_STREAM_INFO vpOsi, h264Osi;
                vpMft.GetOutputStreamInfo(0, out vpOsi);
                h264Mft.GetOutputStreamInfo(0, out h264Osi);
                bool vpProvidesSamples = (vpOsi.dwFlags & 0x100) != 0;

                // 4. Main Frame Capture & Encoding Loop
                long frameDurationHns = 10000000L / fps;
                double frameIntervalMs = 1000.0 / fps;
                double nextFrameMs = 0;
                int fpsCounter = 0;
                int sourceNewFrameCounter = 0;
                int sourceNewFps = 0;
                string baseCaptureLabel = "Initializing...";
                long fpsTimerMs = _masterClock.ElapsedMilliseconds;
                int targetCheckCounter = 999; // Check immediately on frame 0!
                IntPtr cachedSpecificHwnd = IntPtr.Zero;
                bool hasAcquiredAtLeastOneDuplFrame = false;
                bool hasAcquiredWgcFrame = false;
                long nextWgcRetryMs = 0;
                bool lastWgcCursor = _config.CaptureMouseCursor;
                uint selfPid = (uint)Process.GetCurrentProcess().Id;

                while (_running)
                {
                    double nowMs = _masterClock.Elapsed.TotalMilliseconds;
                    if (nowMs < nextFrameMs)
                    {
                        int sleepMs = (int)(nextFrameMs - nowMs);
                        if (sleepMs > 1) Thread.Sleep(sleepMs - 1);
                        else Thread.SpinWait(150);
                        continue;
                    }
                    nextFrameMs += frameIntervalMs;
                    if (nowMs - nextFrameMs > 100.0)
                        nextFrameMs = nowMs + frameIntervalMs;

                    long sampleTsHns = GetClockHns();

                    try
                    {
                        // Periodically update active window / game target info (~2 times per second)
                        targetCheckCounter++;
                        if (targetCheckCounter >= fps / 2)
                        {
                            targetCheckCounter = 0;
                            UpdateTargetWindowAndGamePid(ref cachedSpecificHwnd);
                        }

                        bool capturedCustomWindow = false;
                        bool capturedByWgc = false;

                        if (_config.CaptureBackend == CaptureBackendMode.WindowsGraphicsCapture)
                        {
                            IntPtr desiredTarget = mon.MonitorHandle;
                            bool desiredIsWindow = false;

                            if (_config.TargetMode == CaptureTargetMode.SpecificWindow)
                            {
                                if (cachedSpecificHwnd != IntPtr.Zero && NativeInterop.IsWindow(cachedSpecificHwnd) && !NativeInterop.IsIconic(cachedSpecificHwnd))
                                {
                                    desiredTarget = cachedSpecificHwnd;
                                    desiredIsWindow = true;
                                }
                            }
                            else if (_config.TargetMode == CaptureTargetMode.ForegroundGame)
                            {
                                IntPtr fgHwnd = NativeInterop.GetForegroundWindow();
                                if (fgHwnd != IntPtr.Zero && NativeInterop.IsWindow(fgHwnd) && !NativeInterop.IsIconic(fgHwnd))
                                {
                                    uint fgPid = 0;
                                    NativeInterop.GetWindowThreadProcessId(fgHwnd, out fgPid);
                                    if (fgPid != 0 && fgPid != selfPid && !IsShellWindowProcess(fgPid))
                                    {
                                        NativeInterop.RECT wrc;
                                        if (NativeInterop.DwmGetWindowAttribute(fgHwnd, NativeInterop.DWMWA_EXTENDED_FRAME_BOUNDS, out wrc, Marshal.SizeOf(typeof(NativeInterop.RECT))) != 0)
                                            NativeInterop.GetWindowRect(fgHwnd, out wrc);
                                        if (wrc.Width > 64 && wrc.Height > 64)
                                        {
                                            desiredTarget = fgHwnd;
                                            desiredIsWindow = true;
                                        }
                                    }
                                }
                            }

                            if (wgc != null && (wgc.TargetHandle != desiredTarget || wgc.IsWindowTarget != desiredIsWindow))
                            {
                                wgc.Dispose();
                                wgc = null;
                                hasAcquiredWgcFrame = false;
                                nextWgcRetryMs = 0;
                            }

                            if (wgc == null && desiredTarget != IntPtr.Zero && _masterClock.ElapsedMilliseconds >= nextWgcRetryMs)
                            {
                                var candidate = new WgcCaptureSession();
                                if (candidate.TryStart(pDev, desiredTarget, desiredIsWindow, _config.CaptureMouseCursor))
                                {
                                    wgc = candidate;
                                    hasAcquiredWgcFrame = false;
                                    lastWgcCursor = _config.CaptureMouseCursor;
                                    baseCaptureLabel = desiredIsWindow ? "WGC Win" : "WGC Mon";
                                    CapturePathStatus = string.Format("{0} starting...", baseCaptureLabel);
                                }
                                else
                                {
                                    lastDuplHr = candidate.LastHr;
                                    candidate.Dispose();
                                    nextWgcRetryMs = _masterClock.ElapsedMilliseconds + 1000;
                                }
                            }

                            if (wgc != null && wgc.IsActive)
                            {
                                bool wantCursor = _config.CaptureMouseCursor;
                                if (wantCursor != lastWgcCursor)
                                {
                                    wgc.SetCursorEnabled(wantCursor);
                                    lastWgcCursor = wantCursor;
                                }

                                bool gotFrame = wgc.TryAcquireLatestFrame((pWgcTex, cw, ch) =>
                                {
                                    IntPtr vtableTex = Marshal.ReadIntPtr(pWgcTex);
                                    var getDesc = (NativeInterop.GetDescDelegate)Marshal.GetDelegateForFunctionPointer(
                                        Marshal.ReadIntPtr(vtableTex, 10 * IntPtr.Size), typeof(NativeInterop.GetDescDelegate));
                                    NativeInterop.D3D11_TEXTURE2D_DESC wDesc;
                                    getDesc(pWgcTex, out wDesc);

                                    if (wDesc.Width != curTexW || wDesc.Height != curTexH || wDesc.Format != curTexFmt)
                                    {
                                        if (ReconfigureFrameTextureAndVpInput(d3dDev, vpMft, ref pFrameTex, wDesc.Width, wDesc.Height, wDesc.Format, fps))
                                        {
                                            curTexW = wDesc.Width;
                                            curTexH = wDesc.Height;
                                            curTexFmt = wDesc.Format;
                                        }
                                    }

                                    copyResource(pCtx, pFrameTex, pWgcTex);
                                    hasAcquiredWgcFrame = true;
                                    sourceNewFrameCounter++;
                                    baseCaptureLabel = string.Format("WGC {0} {1}x{2}", wgc.IsWindowTarget ? "Win" : "Mon", curTexW, curTexH);
                                    CapturePathStatus = string.Format("{0} ({1} fps)", baseCaptureLabel, sourceNewFps);
                                });

                                if (gotFrame || hasAcquiredWgcFrame)
                                {
                                    capturedByWgc = true;
                                }
                                else if (wgc.LastHr < 0)
                                {
                                    wgc.Dispose();
                                    wgc = null;
                                    hasAcquiredWgcFrame = false;
                                    nextWgcRetryMs = _masterClock.ElapsedMilliseconds + 1000;
                                }
                                else
                                {
                                    // Session is active and waiting for its first frame
                                    capturedByWgc = true;
                                }
                            }
                        }
                        else if (wgc != null)
                        {
                            wgc.Dispose();
                            wgc = null;
                            hasAcquiredWgcFrame = false;
                        }

                        // Check if we should crop/capture a specific non-fullscreen window via GDI/PrintWindow
                        if (!capturedByWgc && (_config.TargetMode == CaptureTargetMode.SpecificWindow ||
                            (_config.TargetMode == CaptureTargetMode.ForegroundGame && _config.CropToWindowInGameMode)))
                        {
                            IntPtr targetHwnd = _config.TargetMode == CaptureTargetMode.SpecificWindow
                                ? cachedSpecificHwnd
                                : NativeInterop.GetForegroundWindow();

                            if (targetHwnd != IntPtr.Zero && NativeInterop.IsWindow(targetHwnd) && !NativeInterop.IsIconic(targetHwnd))
                            {
                                NativeInterop.RECT wrc;
                                if (NativeInterop.DwmGetWindowAttribute(targetHwnd, NativeInterop.DWMWA_EXTENDED_FRAME_BOUNDS, out wrc, Marshal.SizeOf(typeof(NativeInterop.RECT))) != 0)
                                    NativeInterop.GetWindowRect(targetHwnd, out wrc);

                                // If the window is fullscreen or borderless-fullscreen on our target monitor,
                                // DXGI Desktop Duplication is MUCH faster and captures DirectX 12 / Vulkan flip surfaces directly!
                                bool isFullscreenOnMonitor =
                                    Math.Abs(wrc.Left - mon.Left) <= 16 &&
                                    Math.Abs(wrc.Top - mon.Top) <= 16 &&
                                    wrc.Width >= srcW - 32 &&
                                    wrc.Height >= srcH - 32;

                                if (!isFullscreenOnMonitor && wrc.Width > 64 && wrc.Height > 64)
                                {
                                    if (curTexW != (uint)srcW || curTexH != (uint)srcH || curTexFmt != 87)
                                    {
                                        if (ReconfigureFrameTextureAndVpInput(d3dDev, vpMft, ref pFrameTex, (uint)srcW, (uint)srcH, 87, fps))
                                        {
                                            curTexW = (uint)srcW;
                                            curTexH = (uint)srcH;
                                            curTexFmt = 87;
                                        }
                                    }
                                    NativeInterop.StretchBlt(hdcMem, 0, 0, srcW, srcH, hdcScreen, wrc.Left, wrc.Top, wrc.Width, wrc.Height, NativeInterop.SRCCOPY);
                                    if (_config.CaptureMouseCursor)
                                        DrawCursorOnGdi(hdcMem, wrc.Left, wrc.Top, srcW, srcH, wrc.Width, wrc.Height);
                                    updateSubresource(pCtx, pFrameTex, 0, IntPtr.Zero, pDibBits, (uint)(srcW * 4), 0);
                                    sourceNewFrameCounter++;
                                    baseCaptureLabel = string.Format("GDI Window {0}x{1}", wrc.Width, wrc.Height);
                                    CapturePathStatus = string.Format("{0} ({1} fps)", baseCaptureLabel, sourceNewFps);
                                    capturedCustomWindow = true;
                                }
                            }
                        }

                        if (!capturedByWgc && !capturedCustomWindow)
                        {
                            bool duplFrameUpdated = false;
                            if (dupl == null && pOutput != IntPtr.Zero && _masterClock.ElapsedMilliseconds >= nextDuplRetryMs)
                            {
                                if (TryCreateDuplication(pOutput, pDev, out dupl, out lastDuplHr))
                                    hasAcquiredAtLeastOneDuplFrame = false;
                                else
                                    nextDuplRetryMs = _masterClock.ElapsedMilliseconds + 1000;
                            }

                            if (dupl != null)
                            {
                                NativeInterop.DXGI_OUTDUPL_FRAME_INFO fi;
                                IntPtr pRes;
                                int ahr = dupl.AcquireNextFrame(0, out fi, out pRes);
                                if (ahr == 0)
                                {
                                    if (pRes != IntPtr.Zero)
                                    {
                                        // CRITICAL: pRes is IDXGIResource*. Must QueryInterface for IID_ID3D11Texture2D before CopyResource!
                                        IntPtr pDesktopTex;
                                        if (Marshal.QueryInterface(pRes, ref NativeInterop.IID_ID3D11Texture2D, out pDesktopTex) == 0 && pDesktopTex != IntPtr.Zero)
                                        {
                                            IntPtr vtableTex = Marshal.ReadIntPtr(pDesktopTex);
                                            var getDesc = (NativeInterop.GetDescDelegate)Marshal.GetDelegateForFunctionPointer(
                                                Marshal.ReadIntPtr(vtableTex, 10 * IntPtr.Size), typeof(NativeInterop.GetDescDelegate));
                                            NativeInterop.D3D11_TEXTURE2D_DESC dDesc;
                                            getDesc(pDesktopTex, out dDesc);

                                            if (dDesc.Width != curTexW || dDesc.Height != curTexH || dDesc.Format != curTexFmt)
                                            {
                                                if (ReconfigureFrameTextureAndVpInput(d3dDev, vpMft, ref pFrameTex, dDesc.Width, dDesc.Height, dDesc.Format, fps))
                                                {
                                                    curTexW = dDesc.Width;
                                                    curTexH = dDesc.Height;
                                                    curTexFmt = dDesc.Format;
                                                }
                                            }

                                            copyResource(pCtx, pFrameTex, pDesktopTex);
                                            Marshal.Release(pDesktopTex);
                                            hasAcquiredAtLeastOneDuplFrame = true;
                                            duplFrameUpdated = true;
                                            sourceNewFrameCounter++;

                                            string fmtLabel = (curTexFmt == 10 || curTexFmt == 24) ? "HDR" : (curTexFmt == 87 ? "SDR" : "FMT " + curTexFmt);
                                            string protSuffix = fi.ProtectedContentMaskedOut != 0 ? " [Protected]" : "";
                                            baseCaptureLabel = string.Format("DXGI {0}x{1} {2}{3}", curTexW, curTexH, fmtLabel, protSuffix);
                                            CapturePathStatus = string.Format("{0} ({1} fps)", baseCaptureLabel, sourceNewFps);
                                        }
                                        Marshal.Release(pRes);
                                    }
                                    dupl.ReleaseFrame();
                                    if (hasAcquiredAtLeastOneDuplFrame)
                                        duplFrameUpdated = true;
                                }
                                else if (ahr == unchecked((int)0x887A0027)) // DXGI_ERROR_WAIT_TIMEOUT
                                {
                                    // Screen did not change since last frame
                                    if (hasAcquiredAtLeastOneDuplFrame)
                                        duplFrameUpdated = true;
                                }
                                else if (ahr == unchecked((int)0x887A0026) || // DXGI_ERROR_ACCESS_LOST
                                         ahr == unchecked((int)0x80070005) || // E_ACCESSDENIED
                                         ahr == unchecked((int)0x887A0004) || // DXGI_ERROR_UNSUPPORTED
                                         ahr == unchecked((int)0x887A0028))   // DXGI_ERROR_SESSION_DISCONNECTED
                                {
                                    lastDuplHr = ahr;
                                    try { Marshal.ReleaseComObject(dupl); } catch { }
                                    dupl = null;
                                    hasAcquiredAtLeastOneDuplFrame = false;
                                    nextDuplRetryMs = _masterClock.ElapsedMilliseconds + 1000;
                                }
                            }

                            if (!duplFrameUpdated)
                            {
                                // Fallback to GDI BitBlt when DXGI duplication hasn't delivered a frame yet or is unavailable
                                if (curTexW != (uint)srcW || curTexH != (uint)srcH || curTexFmt != 87)
                                {
                                    if (ReconfigureFrameTextureAndVpInput(d3dDev, vpMft, ref pFrameTex, (uint)srcW, (uint)srcH, 87, fps))
                                    {
                                        curTexW = (uint)srcW;
                                        curTexH = (uint)srcH;
                                        curTexFmt = 87;
                                    }
                                }
                                NativeInterop.BitBlt(hdcMem, 0, 0, srcW, srcH, hdcScreen, mon.Left, mon.Top, NativeInterop.SRCCOPY);
                                if (_config.CaptureMouseCursor)
                                    DrawCursorOnGdi(hdcMem, mon.Left, mon.Top, srcW, srcH, srcW, srcH);
                                updateSubresource(pCtx, pFrameTex, 0, IntPtr.Zero, pDibBits, (uint)(srcW * 4), 0);
                                sourceNewFrameCounter++;
                                baseCaptureLabel = "GDI Fallback (DXGI 0x" + lastDuplHr.ToString("X8") + ")";
                                CapturePathStatus = string.Format("{0} ({1} fps)", baseCaptureLabel, sourceNewFps);
                            }
                        }

                        // 5. Pass pFrameTex into GPU VideoProcessorMFT -> H264MFT
                        NativeInterop.IMFMediaBuffer surfBuf;
                        if (NativeInterop.MFCreateDXGISurfaceBuffer(ref NativeInterop.IID_ID3D11Texture2D, pFrameTex, 0, false, out surfBuf) == 0 && surfBuf != null)
                        {
                            NativeInterop.IMFSample inSample;
                            NativeInterop.MFCreateSample(out inSample);
                            inSample.AddBuffer(surfBuf);
                            inSample.SetSampleTime(sampleTsHns);
                            inSample.SetSampleDuration(frameDurationHns);

                            vpMft.ProcessInput(0, inSample, 0);
                            Marshal.ReleaseComObject(surfBuf);
                            Marshal.ReleaseComObject(inSample);

                            NativeInterop.MFT_OUTPUT_DATA_BUFFER vpOdb = new NativeInterop.MFT_OUTPUT_DATA_BUFFER();
                            NativeInterop.IMFSample vpOutSample = null;
                            NativeInterop.IMFMediaBuffer vpOutBuf = null;
                            if (!vpProvidesSamples)
                            {
                                NativeInterop.MFCreateSample(out vpOutSample);
                                NativeInterop.MFCreateMemoryBuffer((int)Math.Max(vpOsi.cbSize, (uint)(outW * outH * 3 / 2)), out vpOutBuf);
                                vpOutSample.AddBuffer(vpOutBuf);
                                vpOdb.pSample = Marshal.GetIUnknownForObject(vpOutSample);
                            }

                            uint vpStatus;
                            int vphr = vpMft.ProcessOutput(0, 1, ref vpOdb, out vpStatus);
                            if (vpProvidesSamples && vpOdb.pSample != IntPtr.Zero)
                            {
                                vpOutSample = (NativeInterop.IMFSample)Marshal.GetObjectForIUnknown(vpOdb.pSample);
                                Marshal.Release(vpOdb.pSample);
                            }
                            else if (vpOdb.pSample != IntPtr.Zero)
                            {
                                Marshal.Release(vpOdb.pSample);
                            }
                            if (vpOdb.pEvents != IntPtr.Zero) Marshal.Release(vpOdb.pEvents);

                            if (vphr == 0 && vpOutSample != null)
                            {
                                vpOutSample.SetSampleTime(sampleTsHns);
                                vpOutSample.SetSampleDuration(frameDurationHns);
                                h264Mft.ProcessInput(0, vpOutSample, 0);

                                // Drain any ready H264 packets
                                while (true)
                                {
                                    NativeInterop.IMFSample hOutSample;
                                    NativeInterop.MFCreateSample(out hOutSample);
                                    NativeInterop.IMFMediaBuffer hOutBuf;
                                    NativeInterop.MFCreateMemoryBuffer((int)Math.Max(h264Osi.cbSize, 512 * 1024), out hOutBuf);
                                    hOutSample.AddBuffer(hOutBuf);

                                    NativeInterop.MFT_OUTPUT_DATA_BUFFER hOdb = new NativeInterop.MFT_OUTPUT_DATA_BUFFER
                                    {
                                        pSample = Marshal.GetIUnknownForObject(hOutSample)
                                    };
                                    uint hStatus;
                                    int hohr = h264Mft.ProcessOutput(0, 1, ref hOdb, out hStatus);
                                    Marshal.Release(hOdb.pSample);
                                    if (hOdb.pEvents != IntPtr.Zero) Marshal.Release(hOdb.pEvents);

                                    if (hohr == unchecked((int)0xC00D6D61)) // MF_E_TRANSFORM_STREAM_CHANGE
                                    {
                                        NativeInterop.IMFMediaType newOutType;
                                        if (h264Mft.GetOutputAvailableType(0, 0, out newOutType) == 0 && newOutType != null)
                                        {
                                            h264Mft.SetOutputType(0, newOutType, 0);
                                            Marshal.ReleaseComObject(newOutType);
                                            UpdateSequenceHeaderFromMft(h264Mft);
                                        }
                                        Marshal.ReleaseComObject(hOutBuf);
                                        Marshal.ReleaseComObject(hOutSample);
                                        continue;
                                    }

                                    if (hohr == 0)
                                    {
                                        if (_h264SequenceHeader == null)
                                            UpdateSequenceHeaderFromMft(h264Mft);

                                        NativeInterop.IMFMediaBuffer cbuf;
                                        hOutSample.ConvertToContiguousBuffer(out cbuf);
                                        IntPtr ptr; int ml, cl;
                                        cbuf.Lock(out ptr, out ml, out cl);
                                        byte[] nalData = new byte[cl];
                                        Marshal.Copy(ptr, nalData, 0, cl);
                                        cbuf.Unlock();

                                        uint clean = 0;
                                        hOutSample.GetUINT32(ref NativeInterop.MFSampleExtension_CleanPoint, out clean);

                                        AddVideoPacketToBuffer(new EncodedVideoPacket
                                        {
                                            Data = nalData,
                                            TimestampHns = sampleTsHns,
                                            DurationHns = frameDurationHns,
                                            IsKeyFrame = (clean != 0)
                                        });

                                        Marshal.ReleaseComObject(cbuf);
                                        Marshal.ReleaseComObject(hOutBuf);
                                        Marshal.ReleaseComObject(hOutSample);
                                    }
                                    else
                                    {
                                        Marshal.ReleaseComObject(hOutBuf);
                                        Marshal.ReleaseComObject(hOutSample);
                                        break;
                                    }
                                }
                            }

                            if (vpOutBuf != null) Marshal.ReleaseComObject(vpOutBuf);
                            if (vpOutSample != null) Marshal.ReleaseComObject(vpOutSample);
                        }
                    }
                    catch (Exception ex)
                    {
                        LastError = ex.Message;
                    }

                    fpsCounter++;
                    long elapsedFpsMs = _masterClock.ElapsedMilliseconds - fpsTimerMs;
                    if (elapsedFpsMs >= 1000)
                    {
                        CurrentFps = (float)(fpsCounter * 1000.0 / elapsedFpsMs);
                        sourceNewFps = (int)Math.Round(sourceNewFrameCounter * 1000.0 / elapsedFpsMs);
                        CapturePathStatus = string.Format("{0} ({1} fps)", baseCaptureLabel, sourceNewFps);
                        fpsCounter = 0;
                        sourceNewFrameCounter = 0;
                        fpsTimerMs = _masterClock.ElapsedMilliseconds;
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
            finally
            {
                if (hbmOld != IntPtr.Zero && hdcMem != IntPtr.Zero) NativeInterop.SelectObject(hdcMem, hbmOld);
                if (hbmDib != IntPtr.Zero) NativeInterop.DeleteObject(hbmDib);
                if (hdcMem != IntPtr.Zero) NativeInterop.DeleteDC(hdcMem);
                if (hdcScreen != IntPtr.Zero) NativeInterop.ReleaseDC(IntPtr.Zero, hdcScreen);

                if (h264Mft != null) try { Marshal.ReleaseComObject(h264Mft); } catch { }
                if (vpMft != null) try { Marshal.ReleaseComObject(vpMft); } catch { }
                if (dxgiMgr != null) try { Marshal.ReleaseComObject(dxgiMgr); } catch { }
                if (wgc != null) try { wgc.Dispose(); } catch { }
                if (dupl != null) try { Marshal.ReleaseComObject(dupl); } catch { }
                if (pFrameTex != IntPtr.Zero) Marshal.Release(pFrameTex);
                if (pCtx != IntPtr.Zero) Marshal.Release(pCtx);
                if (pDev != IntPtr.Zero) Marshal.Release(pDev);
                if (pOutput != IntPtr.Zero) Marshal.Release(pOutput);
                if (pAdapter != IntPtr.Zero) Marshal.Release(pAdapter);
                if (pFactory != IntPtr.Zero) Marshal.Release(pFactory);

                NativeInterop.MFShutdown();
            }
        }

        private static bool IsShellWindowProcess(uint pid)
        {
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName;
                    return string.Equals(name, "explorer", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(name, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(name, "SearchHost", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(name, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryCreateDuplication(IntPtr pOutput, IntPtr pDev, out NativeInterop.IDXGIOutputDuplication dupl, out int lastHr)
        {
            dupl = null;
            lastHr = 0;
            if (pOutput == IntPtr.Zero || pDev == IntPtr.Zero)
                return false;

            // Prefer IDXGIOutput5::DuplicateOutput1 so HDR (10-bit/FP16) and SDR frames are accepted natively
            try
            {
                Guid iidOut5 = typeof(NativeInterop.IDXGIOutput5).GUID;
                IntPtr pOut5;
                if (Marshal.QueryInterface(pOutput, ref iidOut5, out pOut5) == 0 && pOut5 != IntPtr.Zero)
                {
                    try
                    {
                        var out5 = (NativeInterop.IDXGIOutput5)Marshal.GetObjectForIUnknown(pOut5);
                        uint[] supportedFormats = new uint[] { 87, 10, 24 }; // B8G8R8A8_UNORM, R16G16B16A16_FLOAT, R10G10B10A2_UNORM
                        int hr5 = out5.DuplicateOutput1(pDev, 0, (uint)supportedFormats.Length, supportedFormats, out dupl);
                        lastHr = hr5;
                        if (hr5 == 0 && dupl != null)
                            return true;
                    }
                    finally
                    {
                        Marshal.Release(pOut5);
                    }
                }
            }
            catch { }

            try
            {
                var out1 = (NativeInterop.IDXGIOutput1)Marshal.GetObjectForIUnknown(pOutput);
                int hr1 = out1.DuplicateOutput(pDev, out dupl);
                lastHr = hr1;
                return (hr1 == 0 && dupl != null);
            }
            catch (Exception ex)
            {
                lastHr = Marshal.GetHRForException(ex);
                return false;
            }
        }

        private static bool ReconfigureFrameTextureAndVpInput(
            NativeInterop.ID3D11Device d3dDev,
            NativeInterop.IMFTransform vpMft,
            ref IntPtr pFrameTex,
            uint width, uint height, uint dxgiFormat, int fps)
        {
            if (width == 0 || height == 0) return false;

            Guid mfSubtype;
            if (dxgiFormat == 10)
                mfSubtype = NativeInterop.MFVideoFormat_A16B16G16R16F;
            else if (dxgiFormat == 24)
                mfSubtype = NativeInterop.MFVideoFormat_A2R10G10B10;
            else
                mfSubtype = NativeInterop.MFVideoFormat_ARGB32;

            var texDesc = new NativeInterop.D3D11_TEXTURE2D_DESC
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleDesc = new NativeInterop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = 0,
                BindFlags = 8 | 32, // SHADER_RESOURCE | RENDER_TARGET
                CPUAccessFlags = 0,
                MiscFlags = 0
            };

            IntPtr pNewTex;
            if (d3dDev.CreateTexture2D(ref texDesc, IntPtr.Zero, out pNewTex) != 0 || pNewTex == IntPtr.Zero)
                return false;

            NativeInterop.IMFMediaType vpIn;
            NativeInterop.MFCreateMediaType(out vpIn);
            vpIn.SetGUID(ref NativeInterop.MF_MT_MAJOR_TYPE, ref NativeInterop.MFMediaType_Video);
            vpIn.SetGUID(ref NativeInterop.MF_MT_SUBTYPE, ref mfSubtype);
            vpIn.SetUINT64(ref NativeInterop.MF_MT_FRAME_SIZE, ((ulong)width << 32) | height);
            vpIn.SetUINT64(ref NativeInterop.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
            vpIn.SetUINT64(ref NativeInterop.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
            vpIn.SetUINT32(ref NativeInterop.MF_MT_INTERLACE_MODE, 2);

            int hr = vpMft.SetInputType(0, vpIn, 0);
            if (hr != 0)
            {
                vpMft.ProcessMessage(0x00000000, IntPtr.Zero); // MFT_MESSAGE_COMMAND_FLUSH
                vpMft.ProcessMessage(0x10000002, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_END_OF_STREAM
                hr = vpMft.SetInputType(0, vpIn, 0);
                vpMft.ProcessMessage(0x10000000, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
                vpMft.ProcessMessage(0x10000003, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
            }
            Marshal.ReleaseComObject(vpIn);

            if (hr != 0)
            {
                Marshal.Release(pNewTex);
                return false;
            }

            if (pFrameTex != IntPtr.Zero)
                Marshal.Release(pFrameTex);
            pFrameTex = pNewTex;
            return true;
        }

        private void UpdateSequenceHeaderFromMft(NativeInterop.IMFTransform h264Mft)
        {
            try
            {
                NativeInterop.IMFMediaType curH264Type;
                if (h264Mft.GetOutputCurrentType(0, out curH264Type) == 0 && curH264Type != null)
                {
                    Guid MF_MT_MPEG_SEQUENCE_HEADER = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
                    uint blobSize;
                    if (curH264Type.GetBlobSize(ref MF_MT_MPEG_SEQUENCE_HEADER, out blobSize) == 0 && blobSize > 0)
                    {
                        byte[] seq = new byte[blobSize];
                        uint copied;
                        curH264Type.GetBlob(ref MF_MT_MPEG_SEQUENCE_HEADER, seq, blobSize, out copied);
                        lock (_bufferLock) _h264SequenceHeader = seq;
                    }
                    Marshal.ReleaseComObject(curH264Type);
                }
            }
            catch { }
        }

        private void UpdateTargetWindowAndGamePid(ref IntPtr cachedSpecificHwnd)
        {
            try
            {
                uint selfPid = (uint)Process.GetCurrentProcess().Id;
                if (_config.TargetMode == CaptureTargetMode.DesktopMonitor || _config.TargetMode == CaptureTargetMode.ForegroundGame)
                {
                    IntPtr fg = NativeInterop.GetForegroundWindow();
                    uint fgPid = 0;
                    if (fg != IntPtr.Zero) NativeInterop.GetWindowThreadProcessId(fg, out fgPid);
                    if (fgPid != 0 && fgPid != selfPid)
                    {
                        if (_audioMixer != null) _audioMixer.SetTargetGameProcessId(fgPid);
                        try
                        {
                            using (Process p = Process.GetProcessById((int)fgPid))
                            {
                                string pn = p.ProcessName;
                                if (!string.IsNullOrEmpty(pn) &&
                                    !string.Equals(pn, "explorer", StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(pn, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                                {
                                    ActiveTargetName = pn;
                                }
                                else if (_config.TargetMode == CaptureTargetMode.DesktopMonitor)
                                {
                                    ActiveTargetName = "Desktop";
                                }
                            }
                        }
                        catch
                        {
                            if (_config.TargetMode == CaptureTargetMode.DesktopMonitor)
                                ActiveTargetName = "Desktop";
                        }
                    }
                    else if (_config.TargetMode == CaptureTargetMode.DesktopMonitor)
                    {
                        ActiveTargetName = "Desktop";
                    }
                }
                else if (_config.TargetMode == CaptureTargetMode.SpecificWindow)
                {
                    string wantProc = (_config.SpecificWindowProcess ?? "").Trim();
                    if (wantProc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        wantProc = wantProc.Substring(0, wantProc.Length - 4);

                    if (!string.IsNullOrEmpty(wantProc))
                    {
                        ActiveTargetName = wantProc;
                        IntPtr foundHwnd = IntPtr.Zero;
                        uint foundPid = 0;

                        var visibleList = AppConfig.EnumerateVisibleWindows();
                        foreach (var w in visibleList)
                        {
                            if (string.Equals(w.ProcessName, wantProc, StringComparison.OrdinalIgnoreCase))
                            {
                                foundHwnd = w.Handle;
                                foundPid = w.ProcessId;
                                break;
                            }
                        }

                        if (foundHwnd == IntPtr.Zero)
                        {
                            Process[] procs = Process.GetProcessesByName(wantProc);
                            foreach (var p in procs)
                            {
                                if (p.MainWindowHandle != IntPtr.Zero)
                                {
                                    foundHwnd = p.MainWindowHandle;
                                    foundPid = (uint)p.Id;
                                }
                                p.Dispose();
                            }
                        }

                        if (foundHwnd != IntPtr.Zero)
                        {
                            cachedSpecificHwnd = foundHwnd;
                            if (_audioMixer != null) _audioMixer.SetTargetGameProcessId(foundPid);
                        }
                    }
                }
            }
            catch { }
        }

        private static void DrawCursorOnGdi(IntPtr hdcDest, int srcLeft, int srcTop, int dstW, int dstH, int srcW, int srcH)
        {
            try
            {
                var ci = new NativeInterop.CURSORINFO { cbSize = Marshal.SizeOf(typeof(NativeInterop.CURSORINFO)) };
                if (NativeInterop.GetCursorInfo(ref ci) && (ci.flags & NativeInterop.CURSOR_SHOWING) != 0)
                {
                    int relX = ci.ptScreenPos.X - srcLeft;
                    int relY = ci.ptScreenPos.Y - srcTop;
                    if (relX >= 0 && relX < srcW && relY >= 0 && relY < srcH)
                    {
                        int drawX = (int)((long)relX * dstW / srcW);
                        int drawY = (int)((long)relY * dstH / srcH);
                        NativeInterop.DrawIconEx(hdcDest, drawX, drawY, ci.hCursor, 0, 0, 0, IntPtr.Zero, NativeInterop.DI_NORMAL);
                    }
                }
            }
            catch { }
        }

        private static string SanitizeFileNamePart(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "Desktop";
            var sb = new StringBuilder();
            foreach (char c in input)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                    sb.Append(c);
            }
            string res = sb.ToString();
            return string.IsNullOrEmpty(res) ? "Desktop" : res;
        }

        public static void PlaySynthesizedChime(bool isStartRec, bool isClipSaved)
        {
            try
            {
                int sampleRate = 44100;
                int durationMs = isClipSaved ? 220 : 140;
                int numSamples = (sampleRate * durationMs) / 1000;
                int dataBytes = numSamples * 2;

                using (var ms = new MemoryStream(44 + dataBytes))
                using (var bw = new BinaryWriter(ms))
                {
                    // WAV header
                    bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                    bw.Write(36 + dataBytes);
                    bw.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                    bw.Write(16);
                    bw.Write((short)1); // PCM
                    bw.Write((short)1); // Mono
                    bw.Write(sampleRate);
                    bw.Write(sampleRate * 2);
                    bw.Write((short)2);
                    bw.Write((short)16);
                    bw.Write(Encoding.ASCII.GetBytes("data"));
                    bw.Write(dataBytes);

                    double f1 = isClipSaved ? 587.33 : (isStartRec ? 523.25 : 440.0); // D5 or C5/A4
                    double f2 = isClipSaved ? 880.00 : (isStartRec ? 659.25 : 349.23); // A5 or E5/F4

                    for (int i = 0; i < numSamples; i++)
                    {
                        double t = (double)i / sampleRate;
                        double freq = (i < numSamples / 2) ? f1 : f2;
                        double env = Math.Sin(Math.PI * ((i % (numSamples / 2)) / (double)(numSamples / 2)));
                        short val = (short)(Math.Sin(2.0 * Math.PI * freq * t) * 5500 * env);
                        bw.Write(val);
                    }
                    ms.Position = 0;
                    using (var sp = new SoundPlayer(ms))
                    {
                        sp.Play();
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
