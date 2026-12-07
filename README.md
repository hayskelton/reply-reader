# Reply Reader

Reply Reader is a small Windows player that reads replies from Codex and the **Code** tab in Claude Desktop aloud. The optional Chrome extension can read selections, articles, Gmail, Google Docs, and supported Jira and Confluence pages. This is an early Windows preview for feedback.

[Download the Windows preview](https://github.com/hayskelton/reply-reader/releases) · [Review the code](#review-the-code)

## First read on Windows

1. Open **Releases** and download the file ending in `-windows-x64.zip` under **Assets**. Extract it to a folder you can keep. The executable is unsigned. Normal-speed playback works without FFmpeg.
2. Copy `.env.example` to `.env.local` beside `Codex Reply Reader.exe` and open the copy in a text editor. For the default setup, add an [OpenAI API project key](https://help.openai.com/en/articles/4936850-where-do-i-find-my-openai-api-key) with API billing after `OPENAI_API_KEY=`. For a hosted or local alternative, use [Choose a speech provider](#choose-a-speech-provider). Keep `.env.local` private.
3. Open `Codex Reply Reader.exe`. Bring a completed reply with sample text into view in Codex for Windows or the **Code** tab in Claude Desktop. Press **Read** on the tile or **Ctrl+Shift+F9**. Try a sentence such as “The blue notebook is on the desk.” In Codex, select text first to read just that passage.
4. Press **Pause** or **Ctrl+Shift+F9** to pause or resume. Press **Stop** or **Ctrl+Shift+F10** to end the read. Use the tray icon menu to change reading speed or exit Reply Reader.

## Read a Claude Project

Focus the project chat or its open side thread, then press **Read** or **Ctrl+Shift+F9**. If the active pane is unclear, choose **Project chat** or **Side thread** on the player. It reads the latest completed reply in that pane. If Claude is working on a newer turn, the player labels the available answer **Earlier reply**.

## What is sent and stored

- **Text and audio.** When you start a read, the Windows app sends the passage to your configured speech provider and plays the AI-generated audio it receives. The default is OpenAI Realtime with [separate API billing](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform). The optional **Buffer opening audio before Read** setting starts off. Enabling it can send the start of a reply to your provider before you press **Read** and may incur charges with a hosted service.
- **Browser access.** The optional Chrome extension reads supported pages and selections. It uses Chrome native messaging to reach the Windows app. Idle readiness messages identify the target and source type. The passage goes to the app when you start a read.
- **Local data.** The app reads its key from `.env.local` beside the executable. Settings and diagnostics live under `%LOCALAPPDATA%\CodexReplyReader`. Windows OCR and Vosk word timing run locally. Optional screenshot diagnostics start off and can include visible conversation text.

## Choose a speech provider

Change these settings in `.env.local` and restart Reply Reader.

### OpenAI Realtime

Leave `REPLY_READER_SPEECH_URL` blank and set `OPENAI_API_KEY`. The default model and voice are `gpt-realtime-2.1-mini` and `marin`. To try another [Realtime model with audio output](https://developers.openai.com/api/docs/guides/voice-prompting#choose-a-model), use its ID and a supported voice.

```dotenv
REPLY_READER_SPEECH_MODEL=gpt-realtime-1.5
REPLY_READER_SPEECH_VOICE=verse
```

### Hosted speech API or local neural model

Set the full URL of an OpenAI-compatible speech endpoint and its model and voice. Reply Reader sends `model`, `voice`, `input`, and `response_format=pcm` as JSON and expects raw 24 kHz mono PCM with signed 16-bit little-endian samples. Hosted endpoints use HTTPS. HTTP is available on loopback addresses such as `127.0.0.1`.

For example, if [Kokoro-FastAPI](https://github.com/remsky/Kokoro-FastAPI) is already running locally on port 8880, use these settings.

```dotenv
REPLY_READER_SPEECH_URL=http://127.0.0.1:8880/v1/audio/speech
REPLY_READER_SPEECH_MODEL=kokoro
REPLY_READER_SPEECH_VOICE=af_heart
```

For a service that requires bearer authentication, put its key in `REPLY_READER_SPEECH_API_KEY`. Reply Reader uses `OPENAI_API_KEY` only for the built-in OpenAI Realtime connection. With the Kokoro example, speech generation happens in the local server you run separately.

## Review the code

Start with the row that matches what you want to check. To review a specific Windows download, use its release tag to inspect the matching source.

| Area | Start here | What to follow |
| --- | --- | --- |
| Windows app and reply lookup | [ReplyReader.cs](https://github.com/hayskelton/reply-reader/blob/main/ReplyReader.cs), [ActiveReply.cs](https://github.com/hayskelton/reply-reader/blob/main/ActiveReply.cs), [ClaudeCodeReply.cs](https://github.com/hayskelton/reply-reader/blob/main/ClaudeCodeReply.cs) | The read command finds the active source. Codex lookup uses the local app server. Claude Code lookup reads the visible app through Windows UI Automation. |
| Speech and playback | [OpenAiSpeech.cs](https://github.com/hayskelton/reply-reader/blob/main/OpenAiSpeech.cs), [PlaybackAudio.cs](https://github.com/hayskelton/reply-reader/blob/main/PlaybackAudio.cs), [WaveOutput.cs](https://github.com/hayskelton/reply-reader/blob/main/WaveOutput.cs) | Provider selection, per-provider key handling, the Realtime and compatible HTTP request paths, playback speed, and Windows audio output. |
| Chrome permissions and handoff | [manifest.json](https://github.com/hayskelton/reply-reader/blob/main/chrome/manifest.json), [selection.js](https://github.com/hayskelton/reply-reader/blob/main/chrome/selection.js), [background.js](https://github.com/hayskelton/reply-reader/blob/main/chrome/background.js), [ChromeNativeBridge.cs](https://github.com/hayskelton/reply-reader/blob/main/ChromeNativeBridge.cs) | Page selection and supported sources, the extension's browser permissions, and how text reaches the Windows app. |
| Diagnostics and tests | [DiagnosticsCheck.cs](https://github.com/hayskelton/reply-reader/blob/main/DiagnosticsCheck.cs), [tests/](https://github.com/hayskelton/reply-reader/tree/main/tests) | Offline fixtures and assertions for reply lookup, browser capture, playback, and diagnostics. |

### Build and test without an API key

Use Windows x64 with the .NET Framework compiler and the Windows 10 or later SDK. The Chrome bindings check also needs Node.js. From the source folder, run these PowerShell commands.

```powershell
$reader = Join-Path $env:TEMP 'ReplyReader-review.exe'
$report = Join-Path $env:TEMP 'ReplyReader-diagnostics.txt'
.\Build.ps1 -OutputPath $reader
& $reader --verify-diagnostics $report | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Reply Reader diagnostics failed.' }
Get-Content $report
powershell.exe -NoProfile -File .\tests\Test-ClaudeLookup.ps1 -ReaderPath $reader
if ($LASTEXITCODE -ne 0) { throw 'Claude lookup checks failed.' }
node .\tests\Test-ChromeBindings.cjs
if ($LASTEXITCODE -ne 0) { throw 'Chrome bindings checks failed.' }
```

The checks above use synthetic text and audio. The diagnostics cover provider selection, key isolation, HTTP response handling, and playback using fixtures. The `--verify-openai` transcript check uses live OpenAI Realtime. The `--verify-latency` mode also sends live speech requests to the configured provider.

## Optional features

### Speed and highlighting

- **Playback speed.** The reader starts at 1× if it cannot find `ffmpeg.exe`. For other speeds, put a [Windows FFmpeg build](https://ffmpeg.org/download.html#build-windows) beside the reader or add it to PATH, then restart Reply Reader. Use the **Reading speed** menu.
- **Word highlighting.** Download the [Vosk 0.3.45 Windows x86-64 wheel](https://pypi.org/project/vosk/0.3.45/#files) and the [small US English model](https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip). Open the wheel as a ZIP and copy `libvosk.dll`, `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, and `libwinpthread-1.dll` from its `vosk` folder into `%LOCALAPPDATA%\CodexReplyReader\follow-along`. Extract the model into that same folder so it contains the directory `vosk-model-small-en-us-0.15`. Restart the reader, then choose **Follow along → In tile** or **On page**.

### Chrome

The extension asks for site access across HTTP and HTTPS pages so it can find articles and selected text. Jira and Confluence page detection in this preview uses standard Atlassian Cloud addresses ending in `.atlassian.net`.

1. From PowerShell in the extracted folder, run `.\chrome\Install-ChromeReader.ps1`. It stages the extension and registers the connection to the reader for your Windows user.
2. In Chrome open **Manage extensions**, enable **Developer mode**, choose **Load unpacked**, and select the folder printed by the script.
3. With Reply Reader running, bring a sample article forward in Chrome. Select a paragraph and press **Read** or use the Chrome extension button.

To remove the Chrome integration, remove **Reply Reader** in **Manage extensions**. Reply Reader uses the per-user registry key `HKEY_CURRENT_USER\Software\Google\Chrome\NativeMessagingHosts\com.replyreader.chrome` and stores the related `com.replyreader.chrome.json` file and `chrome-extension` folder under `%LOCALAPPDATA%\CodexReplyReader`. You can remove those entries after closing Chrome and the reader.

## Feedback

If you try Reply Reader, tell me which version and app you used, what you pressed, and what happened. For code review feedback, a file and line number or a short reproduction helps. Use sample text, and leave API keys, private replies, and screenshots with personal information out of anything you share.
