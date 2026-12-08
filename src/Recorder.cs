using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Blurt
{
    interface IRecorder
    {
        /// <summary>Current input level 0..1 (for the overlay).</summary>
        float Level { get; }
        void Start();
        /// <summary>Stops and returns everything recorded (16 kHz mono).</summary>
        float[] Stop();
        void Cancel();
    }

    /// <summary>Microphone capture via the classic waveIn API: 16 kHz mono 16-bit, 50 ms buffers.</summary>
    sealed class MicRecorder : IRecorder
    {
        [StructLayout(LayoutKind.Sequential)]
        struct WaveFormat { public short tag, channels; public int rate, bytesPerSec; public short align, bits, extra; }

        const int CALLBACK_EVENT = 0x50000, WHDR_DONE = 1, HDR_SIZE = 48, BUFFERS = 16, BUFFER_SAMPLES = Audio.Rate / 20;
        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, int dev, ref WaveFormat fmt, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        IntPtr wave;
        readonly IntPtr[] hdrs = new IntPtr[BUFFERS];
        readonly IntPtr[] data = new IntPtr[BUFFERS];
        readonly AutoResetEvent signal = new AutoResetEvent(false);
        readonly List<short> samples = new List<short>(Audio.Rate * 30);
        readonly short[] chunk = new short[BUFFER_SAMPLES];
        Thread pump;
        volatile bool stopping;
        int next;
        volatile float level;

        public float Level => level;

        public MicRecorder()
        {
            for (int i = 0; i < BUFFERS; i++)
            {
                hdrs[i] = Marshal.AllocHGlobal(HDR_SIZE);
                data[i] = Marshal.AllocHGlobal(BUFFER_SAMPLES * 2);
            }
        }

        public void Start()
        {
            if (wave != IntPtr.Zero) Cancel();
            samples.Clear(); next = 0; level = 0; stopping = false;
            var fmt = new WaveFormat { tag = 1, channels = 1, rate = Audio.Rate, bits = 16, align = 2, bytesPerSec = Audio.Rate * 2 };
            int rc = waveInOpen(out wave, -1 /* WAVE_MAPPER = default mic */, ref fmt, signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
            if (rc != 0) { wave = IntPtr.Zero; throw new InvalidOperationException(rc == 2 || rc == 6 ? "No microphone found." : $"Could not open the microphone (error {rc})."); }
            for (int i = 0; i < BUFFERS; i++)
            {
                var h = hdrs[i];
                for (int o = 0; o < HDR_SIZE; o += 8) Marshal.WriteInt64(h, o, 0);
                Marshal.WriteIntPtr(h, 0, data[i]);
                Marshal.WriteInt32(h, 8, BUFFER_SAMPLES * 2);
                waveInPrepareHeader(wave, h, HDR_SIZE);
                waveInAddBuffer(wave, h, HDR_SIZE);
            }
            pump = new Thread(Pump) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "mic" };
            pump.Start();
            waveInStart(wave);
        }

        void Pump()
        {
            while (true)
            {
                signal.WaitOne(100);
                Drain();
                if (stopping) { Drain(); return; }
            }
        }

        /// <summary>Collects finished buffers in order and hands them back to the driver.</summary>
        void Drain()
        {
            lock (samples)
            {
                for (int guard = 0; guard < BUFFERS; guard++)
                {
                    var h = hdrs[next];
                    if ((Marshal.ReadInt32(h, 24) & WHDR_DONE) == 0) return;
                    int bytes = Marshal.ReadInt32(h, 12);
                    if (bytes > 0)
                    {
                        int n = bytes / 2;
                        Marshal.Copy(data[next], chunk, 0, n);
                        double sum = 0;
                        for (int i = 0; i < n; i++) { samples.Add(chunk[i]); sum += (double)chunk[i] * chunk[i]; }
                        level = (float)Math.Min(1, Math.Sqrt(sum / n) / 32768 * 8);
                    }
                    if (stopping) Marshal.WriteInt32(h, 24, Marshal.ReadInt32(h, 24) & ~WHDR_DONE); // mark consumed
                    else { Marshal.WriteInt32(h, 12, 0); waveInAddBuffer(wave, h, HDR_SIZE); }
                    next = (next + 1) % BUFFERS;
                }
            }
        }

        public float[] Stop()
        {
            if (wave == IntPtr.Zero) return new float[0];
            stopping = true;
            waveInReset(wave);   // returns all pending buffers right away (also the partly filled one)
            signal.Set();
            pump.Join(1000);
            Drain();
            for (int i = 0; i < BUFFERS; i++) waveInUnprepareHeader(wave, hdrs[i], HDR_SIZE);
            waveInClose(wave);
            wave = IntPtr.Zero;
            lock (samples)
            {
                var o = new float[samples.Count];
                for (int i = 0; i < o.Length; i++) o[i] = samples[i] / 32768f;
                samples.Clear();
                return o;
            }
        }

        public void Cancel() { try { Stop(); } catch { } }
    }

    /// <summary>Test stand-in for the microphone: "records" a WAV file in real time (BLURT_FAKE_MIC).</summary>
    sealed class WavRecorder : IRecorder
    {
        readonly float[] wav;
        readonly Stopwatch clock = new Stopwatch();
        public WavRecorder(string path) { wav = Audio.ReadWav(path); }
        public float Level
        {
            get
            {
                int i = (int)(clock.Elapsed.TotalSeconds * Audio.Rate);
                if (i >= wav.Length) return 0;
                double sum = 0; int n = Math.Min(800, wav.Length - i);
                for (int k = 0; k < n; k++) sum += wav[i + k] * wav[i + k];
                return (float)Math.Min(1, Math.Sqrt(sum / Math.Max(1, n)) * 8);
            }
        }
        public void Start() => clock.Restart();
        public float[] Stop() { clock.Stop(); return (float[])wav.Clone(); }
        public void Cancel() => clock.Stop();
    }
}
