# Reply Reader

Reply Reader reads completed replies aloud in Codex and the **Code** tab of Claude Desktop on Windows. Follow the highlighted word on the page or in the floating player. You can also read selected text in other Windows apps. The optional Chrome extension supports webpages, paragraphs, selections, Gmail, Google Docs, Jira and Confluence.

Reply Reader skips data tables and continues with the surrounding text. In Codex and Claude, automatic reads also skip grouped email draft details such as From, To, Subject and Attachments. They skip detached navigation links and citations while keeping links that complete a sentence. Select text to read a skipped link or header.

[Download Windows preview 13](https://github.com/hayskelton/reply-reader/releases/tag/v0.1.0-preview.13) · [Set up Hazel locally](#local-voices) · [Review the code](#review-the-code)

## Changes in preview 13

Codex reuses more of the work it does to locate a long reply. If you press Stop and immediately press Read, the reader waits for the previous lookup to finish and checks the conversation again. At 2×, the reader prepares upcoming word positions and retries missing positions sooner.

## First read on Windows

1. Download `ReplyReader-0.1.0-preview.13-windows-x64.zip` from the release assets. Extract it to a folder you can keep. The executable is unsigned. Normal-speed playback works without FFmpeg.
2. Choose a voice. For **Hazel**, follow [Local voices](#local-voices). No API key is needed. For the default **Marin** voice, copy `.env.example` to `.env.local` beside `Codex Reply Reader.exe` and add your [OpenAI API project key](https://help.openai.com/en/articles/4936850-where-do-i-find-my-openai-api-key) after `OPENAI_API_KEY=`. API billing applies. You can also [configure a compatible speech service](#hosted-speech-api-or-local-neural-model). Keep `.env.local` private.
3. Open `Codex Reply Reader.exe`. Open **…** on the tile and choose **Voice**. During playback or a pause, **Next voice** saves your choice for the following read. Jumping to another section keeps the current voice.
4. Bring a completed reply into view in Codex or Claude Code, then press **Read** or **Ctrl+Shift+F9**. Try sample text first. Press the shortcut again to pause or resume. **Ctrl+Shift+F10** stops playback.

**Upgrading from an earlier preview?** Exit the reader, extract the new ZIP into a fresh folder and copy over your own `.env.local` if you use one. The player keeps per-user preferences. Rerun the [Chrome installer](#chrome) from the new folder if you use the extension.

## Reading controls

- **Codex.** Click in the main conversation or an open side chat. Check the source on the tile before pressing **Read**. If you pause a read and focus a different side chat, the player offers to switch. To start partway through the latest completed reply, hover over a paragraph and click **Play**. This button appears when the reader can match that paragraph to the reply. You can also select a passage to hear just that text.
- **Claude Projects.** Focus the project chat or its side thread. If the active pane is unclear, choose **Project chat** or **Side thread** on the player. **Earlier reply** means Claude is working on a newer turn.
- **Other Windows apps.** Select one visible passage of up to 32,000 characters, then press **Ctrl+Shift+F8**. This requires an app that exposes the selected text through Windows accessibility. The reader skips protected fields and leaves the clipboard alone.
- **Navigation.** Press **Ctrl+Shift+F6** for the previous sentence or **Ctrl+Shift+F7** for the next. Sentence positions are estimates within the buffered audio. Hover over the player to jump to the previous or next section. The same controls appear in the Chrome player. A paused read stays paused. Use the player menu to bookmark a position within a read.
- **Following a reply.** Under **Follow along**, choose **On page** or **In tile**. Codex follows the reply downward during normal playback. **Previous section** can move back up. [Speed and highlighting](#speed-and-highlighting) explains the extra tools for 2× playback and word timing.

## What is sent and stored

- **Local voices** generate audio on your CPU. The selected model preloads and can prepare the opening of a verified reply in memory. A local speech failure never routes the passage to a paid provider.
- **Speech services** receive the passage when you start a read. OpenAI Realtime has [separate API billing](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform). **Buffer opening audio before Read** starts off. Turning it on can send the opening of a reply early and incur charges. The player can prepare a connection before you press **Read**.
- **Realtime speech checks** compare the provider's transcript with the script before playing each passage. If that check rejects a passage, Windows speech reads the original text locally. This can add latency. The check uses the provider's own transcript and runs even when saving transcripts is off. A compatible HTTP endpoint supplies raw audio without this transcript check.
- **Chrome** uses native messaging to reach the Windows app. Idle messages report the target and source type. The passage goes to the app when you start a read.
- **Local diagnostics** live under `%LOCALAPPDATA%\CodexReplyReader`. Screenshot, transcript and highlight replay capture start **off** on a fresh install. These options can save private text. [Review what they keep](#optional-review-data) before enabling them.

## Choose a speech provider

### Local voices

Install only the voice models you want. The ZIP includes the worker and the optional Hazel timing script. The models and Python packages download separately.

1. Install 64-bit Python 3.12 with the Windows Python launcher. In PowerShell from the extracted reader folder, create the voice environment once.

```powershell
$voices = Join-Path $env:LOCALAPPDATA 'CodexReplyReader\voices'
py -3.12 -m venv (Join-Path $voices 'runtime')
& (Join-Path $voices 'runtime\Scripts\python.exe') -I -m pip install --only-binary=:all: sherpa-onnx==1.12.40 numpy==2.4.6
```

2. Extract the downloaded model folder directly into `$voices`. For Hazel the result should include `voices\vits-piper-en_US-hfc_female-medium\en_US-hfc_female-medium.onnx` alongside the configuration, tokens and speech data. Keep each package's model card and check its terms.

| Tile choice | Download |
| --- | --- |
| Hazel | [Hi-Fi Captain female](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-en_US-hfc_female-medium.tar.bz2) · [Dataset attribution](https://ast-astrec.nict.go.jp/en/release/hi-fi-captain/) · [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/) |
| Piper or Willow | [Lessac](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-en_US-lessac-medium.tar.bz2) |
| Ivy | [Amy](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-en_US-amy-medium.tar.bz2) |

3. For **Hazel word timing**, run `.\Install-HazelTiming.ps1` from the reader folder. It sets up a separate Python environment and tests the model before enabling its word timings. Use `.\Install-HazelTiming.ps1 -Disable` to switch back to the standard recognizer. [Vosk](#speed-and-highlighting) supplies timings for other profiles and serves as a fallback for Hazel.
4. Restart the reader. Under **Voice**, select **Hazel** or another installed profile. A disabled entry means its local runtime or model files are missing.

### Optional Codex voices

You can assign different local voices to Codex conversations. Download [LibriTTS-R medium](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/vits-piper-en_US-libritts_r-medium.tar.bz2) and extract it beside the other local voice folders. Keep the model card and [dataset attribution](https://www.openslr.org/141/) with the files. The optional Hazel timing runtime also supports this model.

Save a private file named `agent-voices.json` in `%LOCALAPPDATA%\CodexReplyReader` and restart the app. For example, this entry matches a conversation titled **Editor** or **Editor** followed by a colon and a topic.

```json
[{"Role":"editor","Title":"Editor","Voice":"amber"}]
```

Use **Voice by agent** to change the speaker or select **Use main voice**. Changes take effect on the next read. The reader skips a matching standalone name on the first line of a reply. An optional `Primary` thread UUID or local role binding in `%LOCALAPPDATA%\CodexAgentContext\bindings` takes precedence over a title match. Keep these files private.

### OpenAI Realtime

Edit `.env.local` beside the executable and restart after changes. Leave `REPLY_READER_SPEECH_URL` blank and set `OPENAI_API_KEY`. The default model and voice are `gpt-realtime-2.1-mini` and `marin`. To try another [Realtime model with audio output](https://developers.openai.com/api/docs/guides/voice-prompting#choose-a-model), use its ID and a supported voice.

```dotenv
REPLY_READER_SPEECH_MODEL=gpt-realtime-1.5
REPLY_READER_SPEECH_VOICE=verse
```

### Hosted speech API or local neural model

In `.env.local` set the full URL of an OpenAI-compatible speech endpoint, its model and its voice. Restart the reader after changes. Reply Reader sends `model`, `voice`, `input`, and `response_format=pcm` as JSON and expects raw 24 kHz mono PCM with signed 16-bit little-endian samples. Hosted endpoints use HTTPS. HTTP is available on loopback addresses such as `127.0.0.1`.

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
| Local speech and timing | [LocalVoice.cs](https://github.com/hayskelton/reply-reader/blob/main/LocalVoice.cs), [LocalVoice.py](https://github.com/hayskelton/reply-reader/blob/main/LocalVoice.py), [FollowAlong.cs](https://github.com/hayskelton/reply-reader/blob/main/FollowAlong.cs) | Profile selection, CPU synthesis, direct Hazel timings and local recognition. |
| On-page highlighting | [ReplyTracker.cs](https://github.com/hayskelton/reply-reader/blob/main/ReplyTracker.cs), [PageTracking.cs](https://github.com/hayskelton/reply-reader/blob/main/PageTracking.cs), [ReplyPixels.cs](https://github.com/hayskelton/reply-reader/blob/main/ReplyPixels.cs) | How timing, Windows text ranges and screen geometry determine which word to highlight. |
| Chrome permissions and handoff | [manifest.json](https://github.com/hayskelton/reply-reader/blob/main/chrome/manifest.json), [selection.js](https://github.com/hayskelton/reply-reader/blob/main/chrome/selection.js), [background.js](https://github.com/hayskelton/reply-reader/blob/main/chrome/background.js), [ChromeNativeBridge.cs](https://github.com/hayskelton/reply-reader/blob/main/ChromeNativeBridge.cs) | Page selection and supported sources, the extension's browser permissions, and how text reaches the Windows app. |
| Diagnostics and tests | [DiagnosticsCheck.cs](https://github.com/hayskelton/reply-reader/blob/main/DiagnosticsCheck.cs), [tests/](https://github.com/hayskelton/reply-reader/tree/main/tests) | Offline fixtures and assertions for reply lookup, browser capture, playback, and diagnostics. |

### Build and test without an API key

Use Windows x64 with the .NET Framework compiler and the Windows 10 or later SDK. The Chrome bindings check also needs Node.js. The broader offline suite uses Python 3 for timing tests. From the source folder, run these PowerShell commands.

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

With Playwright and its Chromium browser installed, run `node tests/Test-ChromeRead.cjs --pages` to check webpage reading offline. The optional `node tests/Test-PublicPages.cjs` check visits public sites in a fresh browser profile and simulates playback without generating audio.

The offline checks use synthetic text and audio. For the broader offline suite run `.\tests\Test-CloudWindowsToolbar.ps1` without flags. After installing Hazel, its timing environment and FFmpeg, run `.\tests\Test-ChromeAudioFollow.ps1 -ReaderPath $reader -Desktop -VerifyPcm -LocalVoice hazel` to check speech and word mapping at 2×. This measures the timing data used by the player. A live app's text layout, zoom and scroll behavior also affect where the highlight lands.

The diagnostics cover provider selection, key isolation, HTTP response handling, and playback using fixtures. The `--verify-openai` transcript check uses live OpenAI Realtime. The `--verify-latency` mode also sends live speech requests to the configured provider.

## Optional features

### Speed and highlighting

- **Playback speed.** The reader starts at 1× if it cannot find `ffmpeg.exe`. For other speeds, put a [Windows FFmpeg build](https://ffmpeg.org/download.html#build-windows) beside the reader or add it to PATH, then restart Reply Reader. Use the **Reading speed** menu.
- **Word highlighting.** Hazel can use [direct model timing](#local-voices). For other voices and for Hazel passages that need a fallback, install the local Vosk recognizer. Download the [Vosk 0.3.45 Windows x86-64 wheel](https://pypi.org/project/vosk/0.3.45/#files) and the [small US English model](https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip). Open the wheel as a ZIP and copy `libvosk.dll`, `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, and `libwinpthread-1.dll` from its `vosk` folder into `%LOCALAPPDATA%\CodexReplyReader\follow-along`. Extract the model into that same folder so it contains the directory `vosk-model-small-en-us-0.15`. Restart the reader, then choose **Follow along → In tile** or **On page**.

### Optional review data

Use the tray menu to turn on only the diagnostics you need. Test with sample text. Screenshots may show nearby messages or other information visible on your screen.

- **Capture speech transcripts** saves Realtime transcripts or the input to a local voice as plain-text JSON lines under `speech-transcripts`. This includes interrupted reads and may include a rejected provider response. A local input records what the voice was asked to read. Compatible HTTP services do not return a transcript.
- **Sample next On page read** enables screenshot sampling for one eligible read. **Capture Claude Code screenshots** remains enabled until you switch it off. Screenshots are separate from the recordings below. Remove saved screenshots yourself when you no longer need them.
- **Capture local highlight replays (30 days)** also requires **On page**, transcript capture and screenshot sampling for the app. Eligible replays include text, timings, word positions and cropped frames. They are encrypted for your Windows account under `highlight-replays`. Choose **Review highlights…** in the tray to inspect them.

Turning these options off stops new capture. The reader cleans up transcripts and replays older than 30 days at startup and while running. Regular timing logs and separate screenshots have their own storage.

### Chrome

The preview 13 ZIP includes extension 1.8.2. On an article, tutorial or help page with one clear body of text, press **Read** to start at the beginning. To start farther down, hover over a paragraph and click **Play**. The reader skips recognizable menus, forms, tables, code examples and footers. Changes inside supported syntax-highlighted code panels leave the surrounding read intact. Select the code explicitly to hear it.

On a page with several stories or a document too long for a single read, click **Play** beside a readable paragraph to hear just that paragraph. You can also select an excerpt and press **Read**.

In Gmail, open an email and press **Read**. If several messages are expanded, click inside the one you want first. Playback stops at the end of that message. Select text within one message to hear an excerpt, or use **Play** beside a paragraph to start there.

The reader skips recognizable headers, greetings, signatures, quoted history and footers. If a request follows the greeting on the same line, you still hear the request.

The extension asks for site access across HTTP and HTTPS pages so it can find readable paragraphs and selected text. Jira and Confluence page detection in this preview uses standard Atlassian Cloud addresses ending in `.atlassian.net`.

1. From PowerShell in the extracted folder, run `.\chrome\Install-ChromeReader.ps1`. It stages the extension and registers the connection to the reader for your Windows user.
2. In Chrome open **Manage extensions**, enable **Developer mode**, choose **Load unpacked**, and select the folder printed by the script.
3. With Reply Reader running, bring a sample article forward in Chrome. Select a paragraph and press **Read** or use the Chrome extension button.

To remove the Chrome integration, remove **Reply Reader** in **Manage extensions**. Reply Reader uses the per-user registry key `HKEY_CURRENT_USER\Software\Google\Chrome\NativeMessagingHosts\com.replyreader.chrome` and stores the related `com.replyreader.chrome.json` file and `chrome-extension` folder under `%LOCALAPPDATA%\CodexReplyReader`. You can remove those entries after closing Chrome and the reader.

## Feedback

If you try Reply Reader, tell me which version and app you used, what you pressed, and what happened. For code review feedback, a file and line number or a short reproduction helps. Use sample text, and leave API keys, private replies, and screenshots with personal information out of anything you share.
