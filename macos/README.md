# Reply Reader for Mac

This test build is designed to read the latest completed reply in the active Codex or Claude Code window. It uses the same default OpenAI Realtime voice and the same model, voice, and compatible speech provider settings as the Windows build.

## Try it on a Mac

1. Unzip the build for your Mac. Use `arm64` for Apple Silicon or `x86_64` for Intel. The app needs macOS 13 or later. Move **Reply Reader.app** into Applications before granting permissions. These builds are ad hoc signed and have no Apple notarization. macOS can require approval to open them. [Apple’s guide for opening an app from outside the App Store](https://support.apple.com/en-us/102445)
2. Open Reply Reader and click **Settings…**. Add your OpenAI API key after `OPENAI_API_KEY=`. To use a different model or a compatible hosted or local speech API, follow the [speech provider guide](https://github.com/hayskelton/reply-reader#choose-a-speech-provider). The settings file is in `~/Library/Application Support/Reply Reader/.env.local`.
3. Open a completed reply in Codex or in the **Code** tab of Claude Desktop. With that app in front, click **Read** on the floating panel or press **Control+Shift+F9**. At the first prompt, allow Reply Reader in **System Settings → Privacy & Security → Accessibility**, then press **Read** again.
4. Use **Pause** or **Resume** on the panel, or press **Control+Shift+F9**. To end the read, click **Stop** or press **Control+Shift+F10**. Reading speed is in the Reply Reader menu bar icon.

Reply Reader reads the latest reply only when it can verify it from the app’s accessibility information. If the reply is still writing or the app makes the reply unavailable, Reply Reader shows a status and keeps the text local. When a read starts, the confirmed text is sent to the speech provider in Settings. The default provider uses your separate OpenAI API billing.

## Preview status

This build tests automatic reply selection, stale-reply guards, provider configuration, and audio decoding against fixtures. The signed-in Codex and Claude Code apps still need a first-run check on a Mac. Chrome capture and highlighting inside the source app are Windows features in this release.

To report a first-run result, share the Mac model, macOS version, source app name and version, and the status shown on the Reply Reader panel. Use a synthetic test reply and keep keys and private text out of the report.

## Build from source

From the repo root on macOS with Xcode Command Line Tools installed, run `bash macos/build.sh dist/macos`. The script builds for the Mac’s architecture, runs the offline checks, and writes the ZIP to `dist/macos`.
