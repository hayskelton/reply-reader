# Reply Reader

Reply Reader is a small Windows player that reads replies from Codex and Claude Desktop aloud. It can also read selected text, articles, Gmail, Google Docs, and Atlassian Cloud pages in Google Chrome. This is a private Windows preview for feedback.

## First read on Windows

1. Extract the Windows ZIP to a folder you can keep. The preview is an unsigned Windows x64 build.
2. Create an [OpenAI API project key](https://help.openai.com/en/articles/4936850-where-do-i-find-my-openai-api-key) in your own account with API billing set up. Copy `.env.example` to `.env.local` beside `Codex Reply Reader.exe`, open the copy in a text editor, and paste the key after `OPENAI_API_KEY=`. Keep this file private.
3. Open `Codex Reply Reader.exe`. Bring a completed reply with sample text into view in Codex for Windows or the **Code** tab in Claude Desktop. Press **Read** on the tile or **Ctrl+Shift+F9**. Try a sentence such as “The blue notebook is on the desk.” In Codex, select text first to read just that passage.
4. Press **Pause** or **Ctrl+Shift+F9** to pause or resume. Press **Stop** or **Ctrl+Shift+F10** to end the read. Use the tray icon menu to change reading speed or exit Reply Reader.

## What is sent and stored

When you start a read, Reply Reader sends the passage to OpenAI Realtime to generate speech. Your API project pays for that usage through [separate API billing](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform). The optional **Buffer opening audio before Read** setting can send and bill for the start of a reply before you press Read. It starts off.

Settings and diagnostics are stored locally under `%LOCALAPPDATA%\CodexReplyReader`. Optional screenshot diagnostics start off and can include visible conversation text. Windows OCR and Vosk word timing run locally. For feedback, use sample text and leave personal replies, keys, and screenshot diagnostics out of anything you share.

## Optional features

### Speed and highlighting

- **Playback speed.** The reader starts at 1× if it cannot find `ffmpeg.exe`. For other speeds, put a [Windows FFmpeg build](https://ffmpeg.org/download.html#build-windows) beside the reader or add it to PATH, then restart Reply Reader. Use the **Reading speed** menu.
- **Word highlighting.** Download the [Vosk 0.3.45 Windows x86-64 wheel](https://pypi.org/project/vosk/0.3.45/#files) and the [small US English model](https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip). Open the wheel as a ZIP and copy `libvosk.dll`, `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, and `libwinpthread-1.dll` from its `vosk` folder into `%LOCALAPPDATA%\CodexReplyReader\follow-along`. Extract the model into that same folder so it contains the directory `vosk-model-small-en-us-0.15`. Restart the reader, then choose **Follow along → In tile** or **On page**.

### Chrome

The optional extension asks for site access across HTTP and HTTPS pages so it can find articles and selected text. The desktop player receives a temporary target identifier and source type while idle. Starting playback sends the passage to the reader and OpenAI. Jira and Confluence page detection in this preview uses standard Atlassian Cloud addresses ending in `.atlassian.net`.

1. From PowerShell in the extracted folder, run `.\chrome\Install-ChromeReader.ps1`. It stages the extension and registers the connection to the reader for your Windows user.
2. In Chrome open **Manage extensions**, enable **Developer mode**, choose **Load unpacked**, and select the folder printed by the script.
3. With Reply Reader running, bring a sample article forward in Chrome. Select a paragraph and press **Read** or use the Chrome extension button.

To remove the Chrome integration, remove **Reply Reader** in **Manage extensions**. Reply Reader uses the per-user registry key `HKEY_CURRENT_USER\Software\Google\Chrome\NativeMessagingHosts\com.replyreader.chrome` and stores the related `com.replyreader.chrome.json` file and `chrome-extension` folder under `%LOCALAPPDATA%\CodexReplyReader`. You can remove those entries after closing Chrome and the reader.

## Build from source

Use Windows x64 with the .NET Framework compiler and the Windows 10 or later SDK installed. In the source folder, run `.\Build.ps1 -OutputPath "$env:TEMP\Codex Reply Reader.exe"`. The resulting Windows executable can run on its own for desktop reading. Put it beside the `chrome` folder if you want to use the Chrome installer with its default path.

For offline checks, run `powershell.exe -NoProfile -File .\tests\Test-ClaudeLookup.ps1` and `node .\tests\Test-ChromeBindings.cjs`. With the built executable, pass `--verify-diagnostics` and an output file path to run the offline diagnostics. The fixtures use synthetic text and audio.

## Feedback

Tell me which app you were reading in, how you started the read, and what you expected to happen. If you can reproduce an issue with a short sample, that’s enough to get started.
