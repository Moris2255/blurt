<p align="center"><img src="assets/blurt.png" width="96" alt="Blurt"></p>

<h1 align="center">Blurt</h1>
<p align="center"><b>Hold a key, talk, let go – your words appear wherever the cursor is.</b><br>
Tiny, fast, 100 % local speech-to-text for Windows.</p>

---

Blurt is a minimal dictation app in the spirit of Wispr Flow or SuperWhisper – but open source, free, and nothing ever leaves your PC.
It sits in the tray, uses about **2 MB of RAM while idle** and turns speech into text in roughly **0.3 seconds** after you let go of the key.

- **One small EXE** (~120 KB). No installer, no runtime to install (uses the .NET Framework that ships with Windows 10/11).
- **Local speech recognition** with NVIDIA **Parakeet TDT 0.6B v3** via [whisper.cpp](https://github.com/ggml-org/whisper.cpp) – runs on the CPU, so your GPU stays free.
- **Detects the language by itself** (25 European languages, e.g. English, German, French, Spanish, Italian, Dutch, Polish …), including punctuation and capitalization.
- **Types into any app**: browser, Word, Discord, VS Code, terminals …
- **Model is only loaded when you need it** (it loads in the background while you talk and is released again after 2 minutes of silence).

## Download

1. Grab **`Blurt.exe`** from the [latest release](https://github.com/Moris2255/blurt/releases/latest).
2. Double-click it. Windows SmartScreen may warn because the EXE is not code-signed → *More info* → *Run anyway*.
3. On the first start Blurt downloads the speech engine once (**≈ 680 MB**, checked with SHA-256). A tray message tells you when it is ready.

That's it. Right-click the tray icon for the options, enable **Start with Windows** if you like.

## How to use

| Trigger (tray → *Trigger*) | Start | Finish |
|---|---|---|
| **Hold to talk** (default) | hold the key | let go |
| **Tap to start / stop** | tap the key | tap again |
| **Double-tap to start, tap to stop** | double-tap the key | tap |

- Default key: **Right Ctrl**. Change it with tray → **Set hotkey…** and press any key (Tab, Caps Lock, F-keys, Insert, Pause …).
- The hotkey is **reserved for Blurt while you use it**: holding it does not spam Windows with auto-repeat. A quick tap still works as a normal key press (in *Hold* mode), and combos like *Right Ctrl + C* keep working.
- **Esc** cancels a running dictation.
- A small pill at the bottom of the screen shows that Blurt is listening (red dot + level) and thinking (blue dots).
- Recordings are limited to 5 minutes.

## Privacy

Everything runs **on your computer**. Audio is recorded into memory only while you hold the key, recognized locally and then thrown away – nothing is saved, nothing is uploaded, there is no telemetry and no account.
The only network access is the one-time download of the speech engine from GitHub (whisper.cpp release) and Hugging Face (model).
Dictated text is pasted via the clipboard; your previous clipboard content is restored right afterwards and the dictation is kept out of the Windows clipboard history.

## Speed

Measured on an Intel i5-12600K (CPU only), 7.7 s of speech:

| | time |
|---|---|
| `parakeet-cli.exe` (new process each time, reloads the model) | ~1200 ms |
| **Blurt** (model kept loaded in-process, 12 threads) | **~300 ms** |
| Model loading (happens in parallel while you are still talking) | ~260 ms |

Silence at the start/end is trimmed before recognition, and Blurt opts out of Windows 11 efficiency throttling so it runs on the fast cores even though it is a background app.

## Files

Everything lives in `%LOCALAPPDATA%\Blurt`: the engine (`engine\`), the model, `settings.ini` and a small `blurt.log` with timings. Delete the folder to remove all data.

## Known limits

- Windows can't let a normal app type into windows that run **as administrator** – start Blurt as admin too if you need that.
- If the engine fails to load with a message about the **Visual C++ runtime**, install it from <https://aka.ms/vs/17/release/vc_redist.x64.exe>.

## Build from source

```powershell
# needs the .NET SDK (any recent version); output: dist\Blurt.exe
.\build.ps1
```

Developer helpers:

```powershell
Blurt.exe --transcribe speech.wav [--threads N]            # recognize WAV files, print text + timings
Blurt.exe --mictest                                        # record 1.5 s from the default mic, print level
$env:BLURT_FAKE_MIC="speech.wav"; Blurt.exe --selftest --mode Hold   # end-to-end test: fake mic → injected F24 → paste into a test box
```

## Credits & licenses

- **Blurt** – MIT License, see [LICENSE](LICENSE).
- **[whisper.cpp](https://github.com/ggml-org/whisper.cpp)** / ggml by Georgi Gerganov and contributors – MIT License. Blurt downloads `parakeet.dll` and the ggml CPU backends from the official release `b5454`.
- **[NVIDIA Parakeet TDT 0.6B v3](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3)** – licensed under **CC-BY-4.0** by NVIDIA. The GGML conversion used here is [ggml-org/parakeet-GGUF](https://huggingface.co/ggml-org/parakeet-GGUF). The model is downloaded from there on first start, it is not bundled with Blurt.
