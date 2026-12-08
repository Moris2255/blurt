using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Blurt
{
    /// <summary>
    /// NVIDIA Parakeet TDT 0.6B v3, run in-process through parakeet.dll from the whisper.cpp release.
    /// The model is loaded once and stays in memory, so a dictation only pays for the actual encoding.
    /// </summary>
    sealed unsafe class Parakeet : IDisposable
    {
        // ---- native API (include/parakeet.h, whisper.cpp b5454) ----
        [StructLayout(LayoutKind.Sequential)]
        struct ContextParams { public byte use_gpu; public int gpu_device; } // 8 bytes

        [StructLayout(LayoutKind.Sequential)]
        struct FullParams
        {
            public int strategy, n_threads, offset_ms, duration_ms;
            public byte no_context;
            public int audio_ctx;
            public IntPtr new_segment_callback, new_segment_callback_user_data;
            public IntPtr new_token_callback, new_token_callback_user_data;
            public IntPtr progress_callback, progress_callback_user_data;
            public IntPtr encoder_begin_callback, encoder_begin_callback_user_data;
            public IntPtr abort_callback, abort_callback_user_data;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ModelLoader { public IntPtr context, read, eof, close; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate UIntPtr ReadFn(IntPtr ctx, IntPtr output, UIntPtr size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.U1)] delegate bool EofFn(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void CloseFn(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void LogFn(int level, IntPtr text, IntPtr user);

        const CallingConvention C = CallingConvention.Cdecl;
        [DllImport("ggml.dll", CallingConvention = C)] static extern void ggml_backend_load_all_from_path(byte[] dirUtf8);
        [DllImport("ggml-base.dll", CallingConvention = C)] static extern void ggml_log_set(LogFn cb, IntPtr user);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern void parakeet_log_set(LogFn cb, IntPtr user);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern IntPtr parakeet_context_default_params_by_ref();
        [DllImport("parakeet.dll", CallingConvention = C)] static extern void parakeet_free_context_params(IntPtr p);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern IntPtr parakeet_full_default_params_by_ref(int strategy);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern void parakeet_free_params(IntPtr p);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern IntPtr parakeet_init_with_params(ref ModelLoader loader, ContextParams p);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern void parakeet_free(IntPtr ctx);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern int parakeet_full(IntPtr ctx, FullParams p, float* samples, int n);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern int parakeet_full_n_segments(IntPtr ctx);
        [DllImport("parakeet.dll", CallingConvention = C)] static extern IntPtr parakeet_full_get_segment_text(IntPtr ctx, int i);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectoryW(string path);

        static bool nativeReady;
        static readonly LogFn quietLog = OnLog; // kept alive for the lifetime of the process
        static readonly Queue<string> lastLog = new Queue<string>();

        IntPtr ctx;
        FullParams defaults;
        readonly object gate = new object();

        public int Threads { get; set; }
        public bool Loaded => ctx != IntPtr.Zero;

        static void OnLog(int level, IntPtr text, IntPtr user)
        {
            // level 4 = error (GGML_LOG_LEVEL_ERROR); keep a few lines for error messages
            if (level < 3) return;
            var s = Utf8(text)?.Trim();
            if (string.IsNullOrEmpty(s)) return;
            lock (lastLog) { lastLog.Enqueue(s); while (lastLog.Count > 4) lastLog.Dequeue(); }
        }

        static string LastLog() { lock (lastLog) return string.Join(" | ", lastLog); }

        /// <summary>Loads the engine DLLs from <paramref name="engineDir"/> (once per process).</summary>
        public static void LoadNative(string engineDir)
        {
            if (nativeReady) return;
            SetDllDirectoryW(engineDir);
            foreach (var dll in new[] { "ggml-base.dll", "ggml.dll", "parakeet.dll" })
            {
                if (LoadLibraryW(Path.Combine(engineDir, dll)) == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 126 || err == 127)
                        throw new DllNotFoundException("The Microsoft Visual C++ runtime is missing. Install it from https://aka.ms/vs/17/release/vc_redist.x64.exe and start Blurt again.");
                    throw new DllNotFoundException($"Could not load {dll} (error {err}).");
                }
            }
            ggml_log_set(quietLog, IntPtr.Zero);
            parakeet_log_set(quietLog, IntPtr.Zero);
            // picks the fastest CPU backend for this processor (ggml-cpu-alderlake.dll, -haswell, ...)
            ggml_backend_load_all_from_path(Utf8Z(engineDir));
            nativeReady = true;
        }

        public void Load(string modelPath)
        {
            lock (gate)
            {
                if (ctx != IntPtr.Zero) return;
                var cp = parakeet_context_default_params_by_ref();
                var cparams = Marshal.PtrToStructure<ContextParams>(cp);
                parakeet_free_context_params(cp);
                cparams.use_gpu = 0; // CPU only: the GPU is often busy with other local AI models

                var fp = parakeet_full_default_params_by_ref(0);
                defaults = Marshal.PtrToStructure<FullParams>(fp);
                parakeet_free_params(fp);

                // Model is read through our own stream: works with any path (umlauts, OneDrive, ...)
                using (var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                {
                    var buf = new byte[1 << 20];
                    bool eof = false;
                    ReadFn read = (c, output, size) =>
                    {
                        long want = (long)size.ToUInt64(), done = 0;
                        while (done < want)
                        {
                            int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, want - done));
                            if (n <= 0) { eof = true; break; }
                            Marshal.Copy(buf, 0, output + (int)done, n);
                            done += n;
                        }
                        return new UIntPtr((ulong)done);
                    };
                    EofFn isEof = c => eof || fs.Position >= fs.Length;
                    CloseFn close = c => { };
                    var loader = new ModelLoader
                    {
                        read = Marshal.GetFunctionPointerForDelegate(read),
                        eof = Marshal.GetFunctionPointerForDelegate(isEof),
                        close = Marshal.GetFunctionPointerForDelegate(close),
                    };
                    ctx = parakeet_init_with_params(ref loader, cparams);
                    GC.KeepAlive(read); GC.KeepAlive(isEof); GC.KeepAlive(close);
                }
                if (ctx == IntPtr.Zero) throw new InvalidOperationException("Could not load the speech model. " + LastLog());
            }
        }

        /// <summary>16 kHz mono float samples in, text out (language is detected automatically).</summary>
        public string Transcribe(float[] samples)
        {
            lock (gate)
            {
                if (ctx == IntPtr.Zero) throw new InvalidOperationException("Speech model is not loaded.");
                var p = defaults;
                p.n_threads = Threads > 0 ? Threads : DefaultThreads();
                int rc;
                fixed (float* s = samples) rc = parakeet_full(ctx, p, s, samples.Length);
                if (rc != 0) throw new InvalidOperationException($"Speech recognition failed ({rc}). " + LastLog());
                var sb = new StringBuilder();
                int n = parakeet_full_n_segments(ctx);
                for (int i = 0; i < n; i++) sb.Append(Utf8(parakeet_full_get_segment_text(ctx, i))).Append(' ');
                return sb.ToString();
            }
        }

        // measured on a 16-thread i5-12600K: 4 → 560 ms, 8 → 360 ms, 12 → 300 ms for 7 s of speech
        public static int DefaultThreads() => Math.Max(2, Math.Min(12, Environment.ProcessorCount - Math.Max(2, Environment.ProcessorCount / 4)));

        public void Dispose()
        {
            lock (gate)
            {
                if (ctx != IntPtr.Zero) { parakeet_free(ctx); ctx = IntPtr.Zero; }
            }
        }

        static byte[] Utf8Z(string s) { var b = Encoding.UTF8.GetBytes(s); Array.Resize(ref b, b.Length + 1); return b; }

        static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            var b = (byte*)p; int len = 0;
            while (b[len] != 0) len++;
            return Encoding.UTF8.GetString(b, len);
        }
    }
}
