using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Blurt
{
    static class Paths
    {
        public static readonly string Data = Environment.GetEnvironmentVariable("BLURT_DATA") is string d && d.Length > 0
            ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blurt");
        public static string EngineDir => Path.Combine(Data, "engine");
        public static string Model => Path.Combine(Data, Engine.ModelFile);
        public static string Settings => Path.Combine(Data, "settings.ini");
        public static string Log => Path.Combine(Data, "blurt.log");
    }

    /// <summary>
    /// Speech engine: downloads whisper.cpp's parakeet runtime + the Parakeet model once (SHA-256 checked),
    /// keeps the model in memory and turns audio into clean text.
    /// </summary>
    sealed class Engine : IDisposable
    {
        // whisper.cpp release b5454 (MIT) – contains parakeet.dll + ggml CPU backends
        const string ZipUrl = "https://github.com/ggml-org/whisper.cpp/releases/download/b5454/whisper-bin-x64.zip";
        const string ZipSha = "6ba69e3482d7826214f90a6a9c84ca07782aec1e1d0c6a7c30c994fd5d816ccb";
        const long ZipSize = 8_500_000;
        // NVIDIA Parakeet TDT 0.6B v3 (CC-BY-4.0), GGML conversion by ggml-org, 8-bit quantized
        public const string ModelFile = "ggml-parakeet-tdt-0.6b-v3-q8_0.bin";
        const string ModelUrl = "https://huggingface.co/ggml-org/parakeet-GGUF/resolve/main/" + ModelFile;
        const string ModelSha = "4d64e9e96c2792186d072fde0034df0ad670cf680a2f53069052ead827fd600e";
        public const long ModelSize = 668_757_119;

        readonly Parakeet parakeet = new Parakeet();
        public DateTime LastUse { get; private set; } = DateTime.UtcNow;
        public bool Loaded => parakeet.Loaded;
        public int Threads { get => parakeet.Threads; set => parakeet.Threads = value; }

        public static bool Installed =>
            File.Exists(Path.Combine(Paths.EngineDir, "parakeet.dll")) &&
            File.Exists(Path.Combine(Paths.EngineDir, "ggml.dll")) &&
            File.Exists(Paths.Model) && new FileInfo(Paths.Model).Length == ModelSize;

        /// <summary>Downloads what is missing. progress(0..1)</summary>
        public static void Install(Action<double, string> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Paths.Data);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            long total = ModelSize + ZipSize, before = 0;
            bool needEngine = !File.Exists(Path.Combine(Paths.EngineDir, "parakeet.dll")) || !File.Exists(Path.Combine(Paths.EngineDir, "ggml.dll"));
            if (!needEngine) total -= ZipSize;

            if (needEngine)
            {
                var zip = Path.Combine(Paths.Data, "whisper-bin-x64.zip");
                Download(ZipUrl, zip, ZipSha, (got) => progress((before + got) / (double)total, "engine"), ct);
                var tmp = Paths.EngineDir + ".tmp";
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                Directory.CreateDirectory(tmp);
                using (var z = ZipFile.OpenRead(zip))
                {
                    foreach (var e in z.Entries)
                    {
                        var name = e.Name.ToLowerInvariant();
                        // only what parakeet needs: parakeet.dll + ggml runtime and CPU backends
                        if (name.EndsWith(".dll") && (name == "parakeet.dll" || name.StartsWith("ggml")))
                            e.ExtractToFile(Path.Combine(tmp, e.Name), true);
                    }
                }
                if (!File.Exists(Path.Combine(tmp, "parakeet.dll"))) throw new InvalidDataException("parakeet.dll is missing in the download.");
                if (Directory.Exists(Paths.EngineDir)) Directory.Delete(Paths.EngineDir, true);
                Directory.Move(tmp, Paths.EngineDir);
                File.Delete(zip);
                before += ZipSize;
            }
            if (!File.Exists(Paths.Model) || new FileInfo(Paths.Model).Length != ModelSize)
                Download(ModelUrl, Paths.Model, ModelSha, (got) => progress((before + got) / (double)total, "model"), ct);
            progress(1, "done");
        }

        /// <summary>HTTP download with resume, hashed on the fly, moved into place only if the SHA-256 matches.</summary>
        static void Download(string url, string target, string sha, Action<long> progress, CancellationToken ct)
        {
            var part = target + ".part";
            using (var hash = SHA256.Create())
            {
                long have = 0;
                var buf = new byte[1 << 20];
                if (File.Exists(part))
                {
                    using (var fs = File.OpenRead(part))
                    {
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0) { hash.TransformBlock(buf, 0, n, null, 0); have += n; }
                    }
                }
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        var req = (HttpWebRequest)WebRequest.Create(url);
                        req.UserAgent = "Blurt/" + App.Version;
                        req.AllowAutoRedirect = true;
                        req.Timeout = 30000; req.ReadWriteTimeout = 30000;
                        if (have > 0) req.AddRange(have);
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        {
                            if (have > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
                            {
                                // server ignored the range: start over
                                have = 0; hash.Initialize();
                                File.Delete(part);
                            }
                            using (var src = resp.GetResponseStream())
                            using (var dst = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20))
                            {
                                int n;
                                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    dst.Write(buf, 0, n);
                                    hash.TransformBlock(buf, 0, n, null, 0);
                                    have += n;
                                    progress(have);
                                }
                            }
                        }
                        break;
                    }
                    catch (WebException) when (attempt < 4 && !ct.IsCancellationRequested)
                    {
                        Thread.Sleep(1500 * (attempt + 1));
                    }
                }
                hash.TransformFinalBlock(new byte[0], 0, 0);
                var got = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                if (got != sha)
                {
                    File.Delete(part);
                    throw new InvalidDataException($"The download of {Path.GetFileName(target)} was damaged (checksum mismatch). Please try again.");
                }
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(part, target);
        }

        public void Load()
        {
            if (parakeet.Loaded) return;
            var sw = Stopwatch.StartNew();
            Parakeet.LoadNative(Paths.EngineDir);
            parakeet.Load(Paths.Model);
            long load = sw.ElapsedMilliseconds;
            // warm-up: the first run allocates buffers; do it now so the first real dictation is fast
            parakeet.Transcribe(new float[16000]);
            Log.Write($"model loaded in {load} ms, warm-up {sw.ElapsedMilliseconds - load} ms, threads {(Threads > 0 ? Threads : Parakeet.DefaultThreads())}");
            LastUse = DateTime.UtcNow;
        }

        public void Unload() { parakeet.Dispose(); Log.Write("model unloaded (idle)"); }

        /// <summary>Audio (16 kHz mono) to clean text. Returns "" if nothing was said.</summary>
        public string Transcribe(float[] samples, out long ms)
        {
            ms = 0;
            LastUse = DateTime.UtcNow;
            var speech = Audio.TrimSilence(samples);
            if (speech == null) return "";
            if (!parakeet.Loaded) Load();
            var sw = Stopwatch.StartNew();
            var raw = parakeet.Transcribe(speech);
            ms = sw.ElapsedMilliseconds;
            LastUse = DateTime.UtcNow;
            return Clean(raw);
        }

        static readonly Regex Markers = new Regex(@"\[[^\]]*\]|\([^)]*\)|<[^>]*>", RegexOptions.Compiled);
        static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);

        /// <summary>Removes silence markers like [BLANK_AUDIO], (music), &lt;unk&gt; and squeezes whitespace.</summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Markers.Replace(s, " ");
            return Spaces.Replace(s, " ").Trim();
        }

        public void Dispose() => parakeet.Dispose();
    }

    static class Audio
    {
        public const int Rate = 16000;

        /// <summary>
        /// Cuts leading/trailing silence (less audio = faster recognition). Returns null if there is no speech at all.
        /// </summary>
        public static float[] TrimSilence(float[] s)
        {
            const int frame = Rate / 50; // 20 ms
            int frames = s.Length / frame;
            if (frames == 0) return null;
            var rms = new float[frames];
            float peak = 0;
            for (int f = 0; f < frames; f++)
            {
                double sum = 0;
                for (int i = f * frame, e = i + frame; i < e; i++) sum += s[i] * s[i];
                rms[f] = (float)Math.Sqrt(sum / frame);
                if (rms[f] > peak) peak = rms[f];
            }
            if (peak < 0.006f) return null; // only background noise
            float thr = Math.Max(0.004f, peak * 0.06f);
            int first = Array.FindIndex(rms, r => r > thr), last = Array.FindLastIndex(rms, r => r > thr);
            if (last - first < 5) return null; // < 100 ms: a click, not speech
            int pad = Rate * 3 / 10; // keep 300 ms around the speech
            int a = Math.Max(0, first * frame - pad), b = Math.Min(s.Length, (last + 1) * frame + pad);
            // parakeet likes at least ~1 s of audio: pad short clips with silence
            int len = Math.Max(b - a, Rate);
            var o = new float[len];
            Array.Copy(s, a, o, 0, b - a);
            return o;
        }

        public static float[] ReadWav(string path)
        {
            using (var br = new BinaryReader(File.OpenRead(path)))
            {
                if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException("not a WAV file");
                br.ReadInt32();
                if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException("not a WAV file");
                int channels = 1, rate = 0, bits = 0;
                while (br.BaseStream.Position < br.BaseStream.Length)
                {
                    var id = new string(br.ReadChars(4)); int size = br.ReadInt32();
                    if (id == "fmt ")
                    {
                        br.ReadInt16(); channels = br.ReadInt16(); rate = br.ReadInt32(); br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16();
                        br.BaseStream.Seek(size - 16, SeekOrigin.Current);
                    }
                    else if (id == "data")
                    {
                        if (bits != 16) throw new InvalidDataException("only 16-bit PCM WAV is supported");
                        var bytes = br.ReadBytes(size);
                        int n = bytes.Length / 2 / channels;
                        var mono = new float[n];
                        for (int i = 0; i < n; i++)
                        {
                            float sum = 0;
                            for (int c = 0; c < channels; c++) sum += BitConverter.ToInt16(bytes, (i * channels + c) * 2) / 32768f;
                            mono[i] = sum / channels;
                        }
                        return rate == Rate ? mono : Resample(mono, rate);
                    }
                    else br.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
                }
                throw new InvalidDataException("WAV has no data");
            }
        }

        static float[] Resample(float[] s, int from)
        {
            int n = (int)((long)s.Length * Rate / from);
            var o = new float[n];
            for (int i = 0; i < n; i++)
            {
                double p = (double)i * from / Rate; int j = (int)p; double t = p - j;
                o[i] = (float)(s[j] * (1 - t) + (j + 1 < s.Length ? s[j + 1] : 0) * t);
            }
            return o;
        }
    }

    static class Log
    {
        static readonly object gate = new object();
        public static void Write(string msg)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Paths.Data);
                    var fi = new FileInfo(Paths.Log);
                    if (fi.Exists && fi.Length > 1_000_000) File.Delete(Paths.Log);
                    File.AppendAllText(Paths.Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {msg}\r\n");
                }
            }
            catch { }
        }
    }
}
