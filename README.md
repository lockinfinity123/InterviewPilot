# InterviewPilot

**A free, open-source AI copilot for Windows interviews and live calls.** It listens to call audio, writes the answer in a floating teleprompter, and keeps both windows out of screen shares and recordings. Native WPF, .NET 9. No account, no subscription, no telemetry.

[![License: MIT](https://img.shields.io/badge/license-MIT-22C55E.svg)](#license)
[![Platform: Windows 10/11](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-3B82F6.svg)](#requirements)
[![.NET 9](https://img.shields.io/badge/.NET-9-512BD4.svg)](#build-from-source)
[![AI provider: Gemini | OpenAI | Claude](https://img.shields.io/badge/AI%20provider-Gemini%20%7C%20OpenAI%20%7C%20Claude-22C55E.svg)](#choose-a-provider)

```bash
git clone https://github.com/lockinfinity123/InterviewPilot.git
```

---

## Why InterviewPilot

| | |
| --- | --- |
| 🎧 **Hears the call, not your mic** | Captures system audio (WASAPI loopback) from the meeting, browser, or call app you choose. |
| ⚡ **Live answers** | The AI reply streams into a floating teleprompter you can move, resize, and make stay on top. |
| 🛡️ **Capture shield** | Windows hides both windows from supported screen capture, screen share, and screen recording. |
| 🗣️ **Speaks for you** | Optional voice replies over Azure Speech, or route the reply into a call as a virtual microphone. |
| 🧠 **Works like a person** | Waits for the question to end, ignores interviewer filler lines ("hello", "okay", "can you tell me…"), and answers only real questions. |
| 🔑 **Your keys, your machine** | Gemini, OpenAI, and Claude are all supported. Keys are encrypted with Windows DPAPI and stay on your PC, never in profiles or logs. |
| 🎨 **Built for Windows** | Native WPF with a sharp dark UI, custom chrome, sharp ClearType text, and a system tray icon. |

## Demo

![InterviewPilot demo: a question arrives and the answer streams into the teleprompter](screenshots/demo.gif)

A question arrives, the AI answer streams into both the transcript and the teleprompter, and the next question is answered the same way. The GIF uses the real app UI with sample interview questions and no microphone or API calls.

## How it works

```
Call / meeting audio  ──►  WASAPI loopback  ──►  Azure Speech (text)
                                                      │
                                              filler filter + turn wait
                                                      │
                                              Gemini / OpenAI / Claude
                                                      │
                    ┌─────────────────────────────────┴──────────────────┐
                    ▼                                                    ▼
          Floating teleprompter                             Azure Speech (voice)
          (hidden from capture)                             reply, or virtual mic
```

## Requirements

- Windows 10 (version 2004 or later) or Windows 11, 64-bit
- [.NET 9 SDK](https://dotnet.microsoft.com/download) only if you build from source
- An API key from **one** AI provider:
  - Google Gemini — free tier available at [Google AI Studio](https://aistudio.google.com/apikey)
  - OpenAI — [platform.openai.com](https://platform.openai.com/api-keys)
  - Anthropic Claude — [console.anthropic.com](https://console.anthropic.com/)
- An Azure Speech key and region **only** if you want voice input (transcription) or spoken replies. Text-only use with **Test Reply** needs no Azure key.

## Quick start

1. [Download the latest release](https://github.com/lockinfinity123/InterviewPilot/releases/latest), unzip it, and run `InterviewPilot.exe`. No installer and no .NET install are needed.
2. Open the **Settings** tab.
3. In **AI Provider**, pick a provider, paste its API key, and click **Load models**. Pick a model and click **Save**.
4. Optionally add your Azure Speech key and region in **Voice & Speech**.
5. Open the **Live** tab, pick the **Capture** device (the speakers that play the call audio), then click **Start Listening**.
6. The teleprompter shows each question and the AI answer as it streams.

Keys are saved in `settings.json` under `%APPDATA%\InterviewPilot` (an older AiChat install keeps its data in `%APPDATA%\AiChat`; copy that folder to keep your settings), or under `Data\` for portable builds. **Do not commit this file.** API keys are encrypted with Windows DPAPI in current-user scope before they are written, so the file holds `dpapi:...` values and only your Windows user on this PC can decrypt them. A settings file copied to another PC or user cannot be decrypted; enter the keys again there. Older plain-text keys are read once and encrypted on the next save. Environment variables also work as a fallback: `GEMINI_API_KEY`, `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `AZURE_SPEECH_KEY`, `AZURE_SPEECH_REGION`.

## Features

### Capture shield
Windows is asked to exclude the **main window** and the **teleprompter** from supported screen captures (`SetWindowDisplayAffinity` with `WDA_EXCLUDEFROMCAPTURE`, Windows 10 version 2004 and later). Screen share tools then show a black rectangle or nothing where the window is. Some capture methods (remote desktop, a camera pointed at the screen, or tools that ignore this Windows feature) are **not** blocked. Test your own setup. The app warns you when the setting cannot be applied.

### Wait for the full question
Questions often arrive in two parts. The turn delay (default 0.9 s, 0.2–3.0 s, set in **Settings → AI Provider → Turn wait**) controls how long the assistant waits after speech stops before it sends the question.

### Ignore filler lines
Short interviewer lines such as greetings, instructions, and acknowledgements ("hi", "can you hear me", "okay, next question") are detected and skipped. The app shows `Ignored interviewer filler — no answer needed.` and does not call the AI.

### Floating teleprompter
Drag the top strip to move it. Drag an edge to resize it. Use **A− / A+** to change the text size. **On top** keeps it above other windows. `Ctrl+Shift+S` shows or hides it. It is non-activating, so it does not take keyboard focus. Closing it only hides it. Minimize the main window to the system tray.

### Voice replies and virtual microphone
The assistant can speak replies through the chosen reply device. Spoken replies start muted and can be enabled in the **Live** tab. To send replies into a real call without a hardware loopback, the app includes a tiny local bridge (`http://127.0.0.1:17800`) that publishes each reply WAV and a drop-in `mic-bridge.js` script that makes the reply audio act as the page's microphone.

### Profiles
Starter profiles show different ways to use the app: support, telecom, credit card, technical help, and interview prep. Each profile has its own instructions, greeting, and sample question.

## Audio routing recipes

### A. Local test on one device (simplest)
1. Set **Capture** and **Reply** to the same device.
2. Play a recorded question in the browser.
3. Click **Start Listening**.

The same-device guard suppresses recognition while the assistant speaks, so it does not answer itself. Use **Mute Reply** to read answers silently.

### B. Local test with interruption detection
Use two different playback devices, for example:
- Route the browser to `CABLE Input` (VB-Audio Virtual Cable), and enable **Listen to this device** on `CABLE Output` so you can still hear the call. Select `CABLE Input` as **Capture**.
- Or play the browser through a second monitor's speakers and select those speakers as **Capture**.
- Set **Reply** to your headphones.

A sustained rise in energy stops the reply, so an interruption is detected.

### C. Call with VB-CABLE (the assistant speaks into the call)
Install [VB-Audio Virtual Cable](https://vb-audio.com/Cable/) and reboot. Then route:

| Where | Setting |
| --- | --- |
| **Capture** | The speakers/headphones that play the call audio |
| **Reply** | `CABLE Input (VB-Audio Virtual Cable)` |
| Call app **microphone** | `CABLE Output (VB-Audio Virtual Cable)` |
| Call app **speaker** | The same device as **Capture** |

Rules:
- Never select a cable endpoint as **Capture**, or the assistant hears its own replies.
- Keep the call's speaker on the physical device, not on `CABLE Input`.
- Keep **Test output** on headphones or speakers.

## Mic bridge (no virtual cable needed)

If the call runs in a web page, the app can feed the page's microphone with the assistant's replies. It runs a local HTTP server on `http://127.0.0.1:17800`.

Add this line to the page before other scripts:

```html
<script src="http://127.0.0.1:17800/mic-bridge.js"></script>
```

The script overrides `navigator.mediaDevices.getUserMedia` for audio requests, so the page's microphone gets the reply audio. Video requests still work normally. If the page is HTTPS and the browser blocks `http://127.0.0.1`, proxy the bridge through the page's backend, or open the page locally over HTTP.

| Endpoint | Purpose |
| --- | --- |
| `GET /health` | JSON status: latest sequence, chunk count, stop version |
| `GET /next.wav?after=N` | Next reply WAV with sequence > N (or `204` if none) |
| `GET /latest.wav` | Most recent reply WAV |
| `GET /mic-bridge.js` | The bridge client script |

The bridge stops when the reply stops (mute, interrupt, or session end). The **Live** tab shows `Mic bridge running at http://127.0.0.1:17800.` or an error.

## Build from source

```powershell
dotnet build InterviewPilot.csproj

# Self-contained release folder (no .NET install needed on the target PC)
dotnet publish InterviewPilot.csproj -c Release -r win-x64 --self-contained true -o "Portable\InterviewPilot-Portable-win-x64"
```

Requirements: Windows, [.NET 9 SDK](https://dotnet.microsoft.com/download). The project uses only WPF, WinForms (tray icon), NAudio, and the Azure Speech SDK.

Portable builds read `portable.flag`, `keys.env`, and the `Data` folder next to the exe. Create `portable.flag` to make a folder portable. `keys.env` and `Data/` are in `.gitignore`.

## Repository layout

```
Assets/                   App icon
screenshots/              Demo GIF
Models/                   Settings, profiles, transcript entries
Services/                 Audio capture, speech, AI providers, turn logic, bridge
Themes/                   Dark UI resource dictionaries
SampleFaqs/               Starter content
MainWindow.xaml(.cs)      Main window: Live / Profiles / Settings
TeleprompterWindow.*      Floating, non-activating, capture-shielded teleprompter
.githooks/pre-commit      Secret and private-data guard
```

## Secrets and privacy

This is a public repository. Keys and personal data must never be committed.

- `.gitignore` excludes `keys.env`, `*.env`, `Data/`, `settings.json`, `profiles.json`, build output, and the portable publish folders.
- `.githooks/pre-commit` blocks staged files that look like secrets (API keys, tokens, private keys, local user paths) and blocked file names. Enable it after you clone:

```bash
git config core.hooksPath .githooks
```

- API keys in `settings.json` are encrypted with Windows DPAPI (current-user scope). `profiles.json` never stores keys.
- The app sends audio transcripts to the AI provider and Azure Speech that you configure. It has no analytics and no backend of its own. Nothing is stored on a server by this project.

## Troubleshooting

| Problem | Fix |
| --- | --- |
| OpenAI returns `temperature does not support 0.25` | Fixed: OpenAI requests now omit `temperature` and use `max_completion_tokens`. Update to the latest build. |
| "Capture protection unavailable" | Requires Windows 10 version 2004 or later. |
| Text looks blurry | Fixed: windows use hardware rendering and ClearType. Make sure the exe is up to date. |
| No transcription | Check the Azure Speech key and region, and that **Capture** is set to the device that plays the call audio. |
| No answer to a short line | It may be detected as interviewer filler. Answer only real questions. |

## Contributing

Pull requests are welcome. Keep changes small and focused. Use native WPF and do not add new dependencies without a reason. Before you commit, check that `git config core.hooksPath .githooks` is set on your clone.

## Disclaimer

InterviewPilot is a general assistant tool. It is your responsibility to follow the rules of any interview, call, employer, school, or platform you use it on, and to follow the recording and consent laws in your region. Do not use it to deceive people or break agreements. The authors are not responsible for misuse.

## License

[MIT](LICENSE) © InterviewPilot contributors
