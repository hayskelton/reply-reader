# Reply Reader

Reply Reader is a small Windows player that reads replies from Codex and the **Code** tab in Claude Desktop aloud. The optional Chrome extension can read selections, articles, Gmail, Google Docs, and supported Jira and Confluence pages. This is an early Windows preview for feedback.

[Download the Windows preview](https://github.com/hayskelton/reply-reader/releases) · [Review the code](#review-the-code)

## First read on Windows

1. Open **Releases** and download the file ending in `-windows-x64.zip` under **Assets**. Extract it to a folder you can keep. The executable is unsigned. Normal-speed playback works without FFmpeg.
2. Create an [OpenAI API project key](https://help.openai.com/en/articles/4936850-where-do-i-find-my-openai-api-key) in your own account with API billing set up. Copy `.env.example` to `.env.local` beside `Codex Reply Reader.exe`, open the copy in a text editor, and paste the key after `OPENAI_API_KEY=`. Keep this file private.
3. Open `Codex Reply Reader.exe`. Bring a completed reply with sample text into view in Codex for Windows or the **Code** tab in Claude Desktop. Press **Read** on the tile or **Ctrl+Shift+F9**. Try a sentence such as “The blue notebook is on the desk.” In Codex, select text first to read just that passage.
4. Press **Pause** or **Ctrl+Shift+F9** to pause or resume. Press **Stop** or **Ctrl+Shift+F10** to end the read. Use the tray icon menu to change reading speed or exit Reply Reader.

## What is sent and stored

- **Text and audio.** When you start a read, the Windows app sends the passage to OpenAI Realtime and plays the audio it receives. Your API project pays for that usage through [separate API billing](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform). The optional **Buffer opening audio before Read** setting starts off. Enabling it can send the start of a reply to OpenAI and incur charges before you press **Read**.
- **Browser access.** The optional Chrome extension reads supported pages and selections. It uses Chrome native messaging to reach the Windows app. Idle readiness messages identify the target and source type. The passage goes to the app when you start a read.
- **Local data.** The app reads its key from `.env.local` beside the executable. Settings and diagnostics live under `%LOCALAPPDATA%\CodexReplyReader`. Windows OCR and Vosk word timing run locally. Optional screenshot diagnostics start off and can include visible conversation text.

## Review the code

Start with the row that matches what you want to check. To review a specific Windows download, use its release tag to inspect the matching source.

| Area | Start here | What to follow |
| --- | --- | --- |
| Windows app and reply lookup | [ReplyReader.cs](https://github.com/hayskelton/reply-reader/blob/main/ReplyReader.cs), [ActiveReply.cs](https://github.com/hayskelton/reply-reader/blob/main/ActiveReply.cs), [ClaudeCodeReply.cs](https://github.com/hayskelton/reply-reader/blob/main/ClaudeCodeReply.cs) | The read command finds the active source. Codex lookup uses the local app server. Claude Code lookup reads the visible app through Windows UI Automation. |
| Speech and playback | [OpenAiSpeech.cs](https://github.com/hayskelton/reply-reader/blob/main/OpenAiSpeech.cs), [PlaybackAudio.cs](https://github.com/hayskelton/reply-reader/blob/main/PlaybackAudio.cs), [WaveOutput.cs](https://github.com/hayskelton/reply-reader/blob/main/WaveOutput.cs) | Passage preparation, the API request, audio buffering, playback speed, and Windows audio output. |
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

The checks above use synthetic text and audio. They cover the specified behaviors without making live speech requests. The `--verify-openai` and `--verify-latency` modes make paid OpenAI API calls.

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
