// WasapiRecorder.cs
// 纯 C# Windows Core Audio (MMDeviceAPI / WASAPI) 音频采集器（零 NuGet、免驱动）
// 支持：
//   - 枚举系统播放设备（Loopback 内录）与录音设备（麦克风）
//   - auto 模式：默认系统声卡内录（eRender / eMultimedia），初始化失败或持续无声自动回退至默认麦克风（eCapture / eConsole）
//   - 实时 RMS 音量电平回调与 16kHz 单声道 16-bit PCM WAV 快照导出
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ContextToolbox
{
    internal class AudioDeviceInfo
    {
        public string Id;
        public string Name;
        public bool IsLoopback;
        public bool IsDefault;

        public override string ToString()
        {
            string tag = IsLoopback ? "[声卡] " : "[麦克风] ";
            return tag + (Name ?? Id ?? "未知设备") + (IsDefault ? " (系统默认)" : "");
        }
    }

    internal enum AudioSourceMode
    {
        AutoLoopbackFirst = 0,
        LoopbackOnly = 1,
        MicOnly = 2
    }

    internal class AudioCaptureEventArgs
    {
        public double ElapsedSec;
        public double BufferedSec;
        public float LevelNormalized; // 0..1
        public bool IsLoopback;
        public string DeviceName;
        public bool FellBackToMic;
        public string StatusText;
    }

    internal sealed class WasapiRecorder : IDisposable
    {
        public const int TargetSampleRate = 16000;
        const float SilenceRmsThreshold = 0.00178f; // ~ -55 dBFS

        readonly object _bufLock = new object();
        readonly List<short> _pcmSamples = new List<short>(TargetSampleRate * 16);

        Thread _worker;
        CancellationTokenSource _cts;
        volatile bool _running;
        volatile bool _activeIsLoopback;
        volatile bool _fellBackToMic;
        string _activeDeviceName = "";
        double _elapsedSec;
        float _levelNormalized;
        double _resamplePos;
        bool _disposed;

        public bool IsRunning { get { return _running; } }
        public bool ActiveIsLoopback { get { return _activeIsLoopback; } }
        public bool FellBackToMic { get { return _fellBackToMic; } }
        public string ActiveDeviceName { get { return _activeDeviceName; } }

        public event Action<AudioCaptureEventArgs> OnProgress;
        public event Action<string> OnStatus;
        public event Action<bool, string> OnCompleted; // (ok, errorMessage)

        public double BufferedDurationSec
        {
            get { lock (_bufLock) return _pcmSamples.Count / (double)TargetSampleRate; }
        }

        public static List<AudioDeviceInfo> EnumerateDevices()
        {
            var result = new List<AudioDeviceInfo>();
            var t = new Thread(() =>
            {
                try
                {
                    EnumerateFlow(EDataFlow.eRender, true, result);
                    EnumerateFlow(EDataFlow.eCapture, false, result);
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Warn("WasapiRecorder", "枚举音频设备失败", ex);
                }
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join(2500);
            return result;
        }

        static void EnumerateFlow(EDataFlow flow, bool isLoopback, List<AudioDeviceInfo> outList)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice defaultDev = null;
            IMMDeviceCollection coll = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                string defaultId = "";
                try
                {
                    ERole role = isLoopback ? ERole.eMultimedia : ERole.eConsole;
                    if (enumerator.GetDefaultAudioEndpoint(flow, role, out defaultDev) == 0 && defaultDev != null)
                        defaultDev.GetId(out defaultId);
                }
                catch { }
                finally
                {
                    ReleaseCom(defaultDev);
                    defaultDev = null;
                }

                if (enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out coll) != 0 || coll == null)
                    return;

                uint count;
                coll.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        if (coll.Item(i, out dev) != 0 || dev == null) continue;
                        string id;
                        dev.GetId(out id);
                        string name = GetFriendlyName(dev);
                        outList.Add(new AudioDeviceInfo
                        {
                            Id = id ?? "",
                            Name = string.IsNullOrEmpty(name) ? (isLoopback ? "播放设备" : "录音设备") : name,
                            IsLoopback = isLoopback,
                            IsDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(defaultId, id, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    finally
                    {
                        ReleaseCom(dev);
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(coll);
                ReleaseCom(enumerator);
            }
        }

        public void Start(
            AudioSourceMode mode,
            string preferredLoopbackId,
            string preferredMicId,
            bool autoFallbackMic,
            double silenceFallbackSec,
            double maxDurationSec)
        {
            Stop();
            lock (_bufLock)
            {
                _pcmSamples.Clear();
                _resamplePos = 0;
            }
            _fellBackToMic = false;
            _elapsedSec = 0;
            _levelNormalized = 0;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            double maxSec = Math.Max(3.0, Math.Min(30.0, maxDurationSec));
            double silSec = Math.Max(0.8, Math.Min(8.0, silenceFallbackSec));

            _running = true;
            _worker = new Thread(() => RunCaptureThread(mode, preferredLoopbackId, preferredMicId, autoFallbackMic, silSec, maxSec, ct));
            _worker.IsBackground = true;
            _worker.SetApartmentState(ApartmentState.MTA);
            _worker.Start();
        }

        public void Stop()
        {
            var cts = _cts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            var w = _worker;
            if (w != null && w.IsAlive && w != Thread.CurrentThread)
            {
                w.Join(1200);
            }
            _worker = null;
            _running = false;
            if (cts != null)
            {
                try { cts.Dispose(); } catch { }
                _cts = null;
            }
        }

        public bool WriteWavSnapshot(string destPath)
        {
            short[] copy;
            lock (_bufLock)
            {
                if (_pcmSamples.Count == 0) return false;
                copy = _pcmSamples.ToArray();
            }

            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            int dataBytes = copy.Length * 2;
            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);                          // PCM chunk size
                bw.Write((short)1);                    // PCM format
                bw.Write((short)1);                    // Mono
                bw.Write(TargetSampleRate);            // 16000 Hz
                bw.Write(TargetSampleRate * 2);        // Byte rate
                bw.Write((short)2);                    // Block align
                bw.Write((short)16);                   // Bits per sample
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                byte[] raw = new byte[dataBytes];
                Buffer.BlockCopy(copy, 0, raw, 0, dataBytes);
                bw.Write(raw);
            }
            return true;
        }

        void RunCaptureThread(
            AudioSourceMode mode,
            string preferredLoopbackId,
            string preferredMicId,
            bool autoFallbackMic,
            double silenceFallbackSec,
            double maxDurationSec,
            CancellationToken ct)
        {
            bool allowFallback = (mode == AudioSourceMode.AutoLoopbackFirst && autoFallbackMic);
            bool tryLoopback = (mode != AudioSourceMode.MicOnly);
            bool ok = false;
            string finalErr = "";

            try
            {
                if (tryLoopback)
                {
                    bool fallbackNeeded;
                    string err;
                    EmitStatus("正在连接系统声卡内录...");
                    ok = CaptureSingleDevice(
                        true,
                        preferredLoopbackId,
                        allowFallback,
                        silenceFallbackSec,
                        maxDurationSec,
                        ct,
                        out fallbackNeeded,
                        out err);

                    if (ok || ct.IsCancellationRequested)
                    {
                        finalErr = err;
                        return;
                    }

                    if (!fallbackNeeded || !allowFallback)
                    {
                        finalErr = string.IsNullOrEmpty(err) ? "系统声卡内录失败" : err;
                        return;
                    }

                    _fellBackToMic = true;
                    lock (_bufLock)
                    {
                        _pcmSamples.Clear();
                        _resamplePos = 0;
                    }
                    EmitStatus(string.IsNullOrEmpty(err)
                        ? "系统声卡当前无声，已自动切换至麦克风..."
                        : (err + "，已自动切换至麦克风..."));
                }

                if (!ct.IsCancellationRequested)
                {
                    bool dummyFallback;
                    string err;
                    if (!tryLoopback) EmitStatus("正在连接麦克风...");
                    ok = CaptureSingleDevice(
                        false,
                        preferredMicId,
                        false,
                        silenceFallbackSec,
                        maxDurationSec,
                        ct,
                        out dummyFallback,
                        out err);
                    finalErr = err;
                }
            }
            catch (Exception ex)
            {
                ok = false;
                finalErr = ex.Message;
            }
            finally
            {
                _running = false;
                var cb = OnCompleted;
                if (cb != null)
                {
                    try { cb(ok, finalErr); } catch { }
                }
            }
        }

        bool CaptureSingleDevice(
            bool isLoopback,
            string preferredId,
            bool detectSilenceFallback,
            double silenceFallbackSec,
            double maxDurationSec,
            CancellationToken ct,
            out bool shouldFallbackToMic,
            out string errorMsg)
        {
            shouldFallbackToMic = false;
            errorMsg = "";

            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient audioClient = null;
            IAudioCaptureClient captureClient = null;
            IntPtr pwfx = IntPtr.Zero;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                EDataFlow flow = isLoopback ? EDataFlow.eRender : EDataFlow.eCapture;
                ERole role = isLoopback ? ERole.eMultimedia : ERole.eConsole;

                if (!string.IsNullOrEmpty(preferredId))
                {
                    int hrSel = enumerator.GetDevice(preferredId, out device);
                    if (hrSel != 0 || device == null)
                    {
                        device = null;
                        enumerator.GetDefaultAudioEndpoint(flow, role, out device);
                    }
                }
                else
                {
                    int hrDef = enumerator.GetDefaultAudioEndpoint(flow, role, out device);
                    if (hrDef != 0 || device == null)
                    {
                        shouldFallbackToMic = isLoopback;
                        errorMsg = isLoopback ? "未检测到默认播放设备" : "未检测到可用麦克风";
                        return false;
                    }
                }

                if (device == null)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = isLoopback ? "未检测到默认播放设备" : "未检测到可用麦克风";
                    return false;
                }

                _activeIsLoopback = isLoopback;
                _activeDeviceName = GetFriendlyName(device);
                if (string.IsNullOrEmpty(_activeDeviceName))
                    _activeDeviceName = isLoopback ? "系统声卡" : "麦克风";

                Guid iidAudioClient = typeof(IAudioClient).GUID;
                object clientObj;
                int hrAct = device.Activate(ref iidAudioClient, CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (hrAct != 0 || clientObj == null)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = string.Format("{0}激活失败 (0x{1:X8})", isLoopback ? "系统声卡" : "麦克风", hrAct);
                    return false;
                }
                audioClient = (IAudioClient)clientObj;

                int hrFmt = audioClient.GetMixFormat(out pwfx);
                if (hrFmt != 0 || pwfx == IntPtr.Zero)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = string.Format("读取音频格式失败 (0x{0:X8})", hrFmt);
                    return false;
                }

                WaveFormatInfo fmt = ParseMixFormat(pwfx);
                if (fmt.SampleRate <= 0 || fmt.Channels <= 0 || fmt.BlockAlign <= 0)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = "不支持的声卡采样格式";
                    return false;
                }

                uint flags = isLoopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
                long bufDuration = 10000000L; // 1.0 秒缓冲区
                int hrInit = audioClient.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, bufDuration, 0, pwfx, IntPtr.Zero);
                if (hrInit != 0)
                {
                    shouldFallbackToMic = isLoopback;
                    if (hrInit == unchecked((int)0x8889000A))
                        errorMsg = "声卡当前处于独占模式";
                    else
                        errorMsg = string.Format("{0}初始化失败 (0x{1:X8})", isLoopback ? "声卡内录" : "麦克风", hrInit);
                    return false;
                }

                Guid iidCapture = typeof(IAudioCaptureClient).GUID;
                object capObj;
                int hrSvc = audioClient.GetService(ref iidCapture, out capObj);
                if (hrSvc != 0 || capObj == null)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = "获取音频采集接口失败";
                    return false;
                }
                captureClient = (IAudioCaptureClient)capObj;

                int hrStart = audioClient.Start();
                if (hrStart != 0)
                {
                    shouldFallbackToMic = isLoopback;
                    errorMsg = string.Format("启动采集失败 (0x{0:X8})", hrStart);
                    return false;
                }

                EmitStatus(string.Format("正在采集：{0}{1}",
                    isLoopback ? "[声卡内录] " : "[麦克风] ", _activeDeviceName));

                var sw = Stopwatch.StartNew();
                bool heardSignal = false;
                double lastUiTick = -1.0;

                while (!ct.IsCancellationRequested)
                {
                    double elapsed = sw.Elapsed.TotalSeconds;
                    _elapsedSec = elapsed;

                    uint packetFrames = 0;
                    int hrNext = captureClient.GetNextPacketSize(out packetFrames);
                    if (hrNext == unchecked((int)0x88890004)) // AUDCLNT_E_DEVICE_INVALIDATED
                    {
                        shouldFallbackToMic = isLoopback;
                        errorMsg = "播放设备已断开或切换";
                        return false;
                    }

                    bool gotFrames = false;
                    while (hrNext == 0 && packetFrames > 0 && !ct.IsCancellationRequested)
                    {
                        IntPtr pData;
                        uint framesRead;
                        uint bufFlags;
                        ulong devPos;
                        ulong qpcPos;
                        int hrGet = captureClient.GetBuffer(out pData, out framesRead, out bufFlags, out devPos, out qpcPos);
                        if (hrGet != 0)
                        {
                            if (hrGet == unchecked((int)0x88890004))
                            {
                                shouldFallbackToMic = isLoopback;
                                errorMsg = "播放设备已断开或切换";
                                return false;
                            }
                            break;
                        }

                        try
                        {
                            gotFrames = true;
                            bool isSilentFlag = (bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                            float rms = ProcessPacket(pData, (int)framesRead, isSilentFlag, fmt);
                            if (!isSilentFlag && rms > SilenceRmsThreshold)
                                heardSignal = true;

                            float db = rms > 0.00001f ? (float)(20.0 * Math.Log10(rms)) : -60f;
                            float norm = (db + 60f) / 60f;
                            if (norm < 0f) norm = 0f;
                            if (norm > 1f) norm = 1f;
                            _levelNormalized = norm;
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(framesRead);
                        }

                        hrNext = captureClient.GetNextPacketSize(out packetFrames);
                    }

                    if (!gotFrames)
                    {
                        // 衰减电平条显示
                        _levelNormalized = _levelNormalized * 0.78f;
                        // Loopback 在完全无输出时不发包：只有已开始录到过声音时才补齐静音维持时间轴
                        if (heardSignal && !detectSilenceFallback)
                        {
                            // 等待下一包即可，不强塞假数据以免重采样偏移
                        }
                    }

                    if (detectSilenceFallback && !heardSignal && elapsed >= silenceFallbackSec)
                    {
                        shouldFallbackToMic = true;
                        errorMsg = "";
                        return false;
                    }

                    double bufSec = BufferedDurationSec;
                    if (elapsed - lastUiTick >= 0.08)
                    {
                        lastUiTick = elapsed;
                        var pCb = OnProgress;
                        if (pCb != null)
                        {
                            pCb(new AudioCaptureEventArgs
                            {
                                ElapsedSec = elapsed,
                                BufferedSec = bufSec,
                                LevelNormalized = _levelNormalized,
                                IsLoopback = isLoopback,
                                DeviceName = _activeDeviceName,
                                FellBackToMic = _fellBackToMic,
                                StatusText = string.Format("正在采集{0} ({1:F1}s / {2:F0}s)",
                                    isLoopback ? "系统声卡" : "麦克风", Math.Min(elapsed, maxDurationSec), maxDurationSec)
                            });
                        }
                    }

                    if (elapsed >= maxDurationSec || bufSec >= maxDurationSec)
                    {
                        return BufferedDurationSec >= 1.5;
                    }

                    Thread.Sleep(20);
                }

                return BufferedDurationSec >= 1.5;
            }
            catch (Exception ex)
            {
                shouldFallbackToMic = isLoopback;
                errorMsg = ex.Message;
                return false;
            }
            finally
            {
                if (audioClient != null)
                {
                    try { audioClient.Stop(); } catch { }
                }
                if (pwfx != IntPtr.Zero)
                {
                    try { Marshal.FreeCoTaskMem(pwfx); } catch { }
                }
                ReleaseCom(captureClient);
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
            }
        }

        float ProcessPacket(IntPtr pData, int frames, bool isSilent, WaveFormatInfo fmt)
        {
            if (frames <= 0) return 0f;

            float[] mono = new float[frames];
            double sumSq = 0.0;

            if (!isSilent && pData != IntPtr.Zero)
            {
                int ch = fmt.Channels;
                int align = fmt.BlockAlign;
                int bytesPerSample = fmt.BitsPerSample / 8;
                int totalBytes = frames * align;
                byte[] buf = new byte[totalBytes];
                Marshal.Copy(pData, buf, 0, totalBytes);

                for (int i = 0; i < frames; i++)
                {
                    int frameOff = i * align;
                    double acc = 0.0;
                    for (int c = 0; c < ch; c++)
                    {
                        int off = frameOff + c * bytesPerSample;
                        float sample = ReadNormalizedSample(buf, off, fmt);
                        acc += sample;
                    }
                    float m = (float)(acc / ch);
                    if (m > 1f) m = 1f;
                    else if (m < -1f) m = -1f;
                    mono[i] = m;
                    sumSq += m * m;
                }
            }

            double ratio = fmt.SampleRate / (double)TargetSampleRate;
            lock (_bufLock)
            {
                double pos = _resamplePos;
                while (pos < frames)
                {
                    int i0 = (int)pos;
                    int i1 = i0 + 1;
                    if (i1 >= frames) i1 = frames - 1;
                    double frac = pos - i0;
                    float v = (float)(mono[i0] + frac * (mono[i1] - mono[i0]));
                    int pcmVal = (int)Math.Round(v * 32767.0f);
                    if (pcmVal > 32767) pcmVal = 32767;
                    else if (pcmVal < -32768) pcmVal = -32768;
                    _pcmSamples.Add((short)pcmVal);
                    pos += ratio;
                }
                _resamplePos = pos - frames;
            }

            return frames > 0 ? (float)Math.Sqrt(sumSq / frames) : 0f;
        }

        static float ReadNormalizedSample(byte[] buf, int off, WaveFormatInfo fmt)
        {
            if (fmt.IsFloat)
            {
                if (fmt.BitsPerSample == 32 && off + 4 <= buf.Length)
                    return BitConverter.ToSingle(buf, off);
                if (fmt.BitsPerSample == 64 && off + 8 <= buf.Length)
                    return (float)BitConverter.ToDouble(buf, off);
                return 0f;
            }

            if (fmt.BitsPerSample == 16 && off + 2 <= buf.Length)
                return BitConverter.ToInt16(buf, off) / 32768.0f;
            if (fmt.BitsPerSample == 24 && off + 3 <= buf.Length)
            {
                int v = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
                return v / 8388608.0f;
            }
            if (fmt.BitsPerSample == 32 && off + 4 <= buf.Length)
                return BitConverter.ToInt32(buf, off) / 2147483648.0f;
            if (fmt.BitsPerSample == 8 && off + 1 <= buf.Length)
                return (buf[off] - 128) / 128.0f;
            return 0f;
        }

        struct WaveFormatInfo
        {
            public int Channels;
            public int SampleRate;
            public int BlockAlign;
            public int BitsPerSample;
            public bool IsFloat;
        }

        static WaveFormatInfo ParseMixFormat(IntPtr pwfx)
        {
            var info = new WaveFormatInfo();
            ushort tag = (ushort)Marshal.ReadInt16(pwfx, 0);
            info.Channels = (ushort)Marshal.ReadInt16(pwfx, 2);
            info.SampleRate = Marshal.ReadInt32(pwfx, 4);
            info.BlockAlign = (ushort)Marshal.ReadInt16(pwfx, 12);
            info.BitsPerSample = (ushort)Marshal.ReadInt16(pwfx, 14);
            ushort cbSize = (ushort)Marshal.ReadInt16(pwfx, 16);

            if (tag == 3) // WAVE_FORMAT_IEEE_FLOAT
            {
                info.IsFloat = true;
            }
            else if (tag == 0xFFFE && cbSize >= 22) // WAVE_FORMAT_EXTENSIBLE
            {
                byte[] guidBytes = new byte[16];
                Marshal.Copy(IntPtr.Add(pwfx, 24), guidBytes, 0, 16);
                var sub = new Guid(guidBytes);
                info.IsFloat = (sub == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);
            }
            else
            {
                info.IsFloat = false;
            }
            return info;
        }

        static string GetFriendlyName(IMMDevice dev)
        {
            if (dev == null) return "";
            IPropertyStore store = null;
            PropVariant pv = new PropVariant();
            try
            {
                if (dev.OpenPropertyStore(STGM_READ, out store) != 0 || store == null) return "";
                PropertyKey pkey = PKEY_Device_FriendlyName;
                if (store.GetValue(ref pkey, out pv) != 0) return "";
                if (pv.vt == VT_LPWSTR && pv.p != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.p) ?? "";
            }
            catch { }
            finally
            {
                try { PropVariantClear(ref pv); } catch { }
                ReleaseCom(store);
            }
            return "";
        }

        void EmitStatus(string text)
        {
            var cb = OnStatus;
            if (cb != null)
            {
                try { cb(text); } catch { }
            }
        }

        static void ReleaseCom(object obj)
        {
            if (obj != null)
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        // ---------------------------------------------------------------- COM Constants & Interfaces
        const uint DEVICE_STATE_ACTIVE = 0x00000001;
        const uint CLSCTX_ALL = 23;
        const uint STGM_READ = 0;
        const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
        const ushort VT_LPWSTR = 31;

        static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
        static readonly PropertyKey PKEY_Device_FriendlyName = new PropertyKey
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pvar);

        enum EDataFlow
        {
            eRender = 0,
            eCapture = 1,
            eAll = 2
        }

        enum ERole
        {
            eConsole = 0,
            eMultimedia = 1,
            eCommunications = 2
        }

        enum AUDCLNT_SHAREMODE
        {
            AUDCLNT_SHAREMODE_SHARED = 0,
            AUDCLNT_SHAREMODE_EXCLUSIVE = 1
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropVariant
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr p;
            public IntPtr p2;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorComObject { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant propvar);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            [PreserveSig] int Initialize(AUDCLNT_SHAREMODE shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(AUDCLNT_SHAREMODE shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint numFramesRead);
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }
    }
}
