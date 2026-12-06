import AppKit
import ApplicationServices
import AVFoundation
import Carbon

final class ReaderPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

final class PanelButton: NSButton {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

final class ReplyReaderApp: NSObject, NSApplicationDelegate {
    private var panel: ReaderPanel!
    private var readButton: NSButton!
    private var stopButton: NSButton!
    private var status: NSTextField!
    private var statusItem: NSStatusItem!
    private var hotKeys: [EventHotKeyRef] = []
    private var hotKeyHandler: EventHandlerRef?
    private var job: Task<Void, Never>?
    private var player: AVAudioPlayer?
    private var generation = 0
    private var paused = false
    private var speed: Float = 1
    private var source: ChatSource?

    private var settingsURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/Reply Reader", isDirectory: true)
            .appendingPathComponent(".env.local")
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
        makePanel()
        makeMenu()
        registerHotKeys()
        panel.orderFrontRegardless()
    }

    func applicationWillTerminate(_ notification: Notification) {
        for hotKey in hotKeys { UnregisterEventHotKey(hotKey) }
        if let hotKeyHandler { RemoveEventHandler(hotKeyHandler) }
        job?.cancel()
        player?.stop()
    }

    private func makePanel() {
        panel = ReaderPanel(contentRect: NSRect(x: 0, y: 0, width: 356, height: 100),
                           styleMask: [.titled, .utilityWindow, .nonactivatingPanel],
                           backing: .buffered, defer: false)
        panel.title = "Reply Reader"
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isMovableByWindowBackground = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        if let display = NSScreen.main?.visibleFrame {
            panel.setFrameOrigin(NSPoint(x: display.maxX - 374, y: display.maxY - 145))
        }

        status = NSTextField(wrappingLabelWithString: "Open a Codex or Claude Code reply.")
        status.setAccessibilityLabel("Playback status")
        readButton = makeButton("Read", action: #selector(readPressed))
        stopButton = makeButton("Stop", action: #selector(stopPressed))
        stopButton.isEnabled = false
        let settings = makeButton("Settings…", action: #selector(openSettings))
        let controls = NSStackView(views: [readButton, stopButton, settings])
        controls.orientation = .horizontal
        controls.spacing = 8
        let content = NSStackView(views: [status, controls])
        content.orientation = .vertical
        content.alignment = .leading
        content.spacing = 8
        content.translatesAutoresizingMaskIntoConstraints = false
        guard let root = panel.contentView else { return }
        root.addSubview(content)
        NSLayoutConstraint.activate([
            content.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 14),
            content.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -14),
            content.topAnchor.constraint(equalTo: root.topAnchor, constant: 12),
            content.bottomAnchor.constraint(lessThanOrEqualTo: root.bottomAnchor, constant: -6)
        ])
    }

    private func makeButton(_ title: String, action: Selector) -> NSButton {
        let button = PanelButton(frame: .zero)
        button.bezelStyle = .rounded
        button.title = title
        button.target = self
        button.action = action
        return button
    }

    private func makeMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.button?.image = NSImage(systemSymbolName: "speaker.wave.2", accessibilityDescription: "Reply Reader")
        let menu = NSMenu()
        menu.addItem(withTitle: "Show Reply Reader", action: #selector(showPanel), keyEquivalent: "").target = self
        let rates = NSMenu()
        for rate in [1.0, 1.35, 1.65, 2.0, 2.5] {
            let item = rates.addItem(withTitle: "\(rate.formatted())×", action: #selector(changeRate(_:)), keyEquivalent: "")
            item.representedObject = NSNumber(value: rate)
            item.target = self
            item.state = rate == 1 ? .on : .off
        }
        let rateItem = NSMenuItem(title: "Reading speed", action: nil, keyEquivalent: "")
        rateItem.submenu = rates
        menu.addItem(rateItem)
        menu.addItem(withTitle: "Settings…", action: #selector(openSettings), keyEquivalent: "").target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit Reply Reader", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q").target = NSApp
        statusItem.menu = menu
    }

    private func registerHotKeys() {
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let installed = InstallEventHandler(GetApplicationEventTarget(), { _, event, pointer in
            guard let event, let pointer else { return OSStatus(eventNotHandledErr) }
            var key = EventHotKeyID()
            let result = GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                           nil, MemoryLayout<EventHotKeyID>.size, nil, &key)
            guard result == noErr else { return result }
            let app = Unmanaged<ReplyReaderApp>.fromOpaque(pointer).takeUnretainedValue()
            let id = key.id
            DispatchQueue.main.async {
                if id == 1 { app.readPressed() }
                if id == 2 { app.stopPressed() }
            }
            return noErr
        }, 1, &type, Unmanaged.passUnretained(self).toOpaque(), &hotKeyHandler)
        guard installed == noErr else { return }
        for (code, id) in [(kVK_F9, 1), (kVK_F10, 2)] {
            var reference: EventHotKeyRef?
            let key = EventHotKeyID(signature: 0x52524452, id: UInt32(id))
            let result = RegisterEventHotKey(UInt32(code), UInt32(controlKey | shiftKey), key, GetApplicationEventTarget(), 0, &reference)
            if result == noErr, let reference { hotKeys.append(reference) }
        }
    }

    @objc private func showPanel() { panel.orderFrontRegardless() }

    @objc private func changeRate(_ sender: NSMenuItem) {
        guard let value = sender.representedObject as? NSNumber else { return }
        speed = value.floatValue
        sender.menu?.items.forEach { $0.state = $0 === sender ? .on : .off }
        player?.rate = speed
    }

    @objc private func openSettings() {
        do {
            let url = settingsURL
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            if !FileManager.default.fileExists(atPath: url.path) {
                guard let sample = Bundle.main.resourceURL?.appendingPathComponent(".env.example") else {
                    throw SpeechFailure.settings("The bundled settings template is missing.")
                }
                let data = try Data(contentsOf: sample)
                guard FileManager.default.createFile(atPath: url.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
                    throw SpeechFailure.settings("Reply Reader could not create .env.local.")
                }
            }
            if let editor = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.TextEdit") {
                NSWorkspace.shared.open([url], withApplicationAt: editor, configuration: .init()) { _, _ in }
            } else {
                NSWorkspace.shared.activateFileViewerSelecting([url])
                status.stringValue = "Open .env.local in a text editor."
            }
        } catch {
            status.stringValue = "Reply Reader could not open its settings."
        }
    }

    @objc private func readPressed() {
        if let player, job != nil {
            if paused {
                paused = false
                if !player.play() { stopPressed(); status.stringValue = "The audio device could not resume playback."; return }
            } else {
                paused = true
                player.pause()
            }
            readButton.title = paused ? "Resume" : "Pause"
            status.stringValue = paused ? "Paused" : "Reading · \(source?.rawValue ?? "")"
            return
        }
        guard job == nil else { return }
        guard let front = NSWorkspace.shared.frontmostApplication,
              let target = MacAccessibility.source(for: front.bundleIdentifier) else {
            status.stringValue = AccessibilityFailure.unsupportedApp.localizedDescription
            return
        }
        guard AXIsProcessTrusted() else {
            status.stringValue = AccessibilityFailure.permission.localizedDescription
            MacAccessibility.requestPermission()
            return
        }
        generation += 1
        let request = generation
        let pid = front.processIdentifier
        source = target
        status.stringValue = "Finding the latest reply · \(target.rawValue)"
        readButton.isEnabled = false
        stopButton.isEnabled = true
        job = Task { @MainActor [weak self] in
            guard let self else { return }
            do {
                let text = try await Task.detached(priority: .userInitiated) {
                    try MacAccessibility.read(pid: pid, source: target)
                }.value
                try Task.checkCancellation()
                guard NSWorkspace.shared.frontmostApplication?.processIdentifier == pid else {
                    throw AccessibilityFailure.changed
                }
                guard let config = try? String(contentsOf: settingsURL, encoding: .utf8) else {
                    throw SpeechFailure.settings("Open Settings and fill in the speech configuration first.")
                }
                let options = try SpeechSettings(config)
                for passage in SpeechClient.passages(text) {
                    status.stringValue = "Preparing audio · \(target.rawValue)"
                    let audio = try await SpeechClient.audio(for: passage, settings: options)
                    try Task.checkCancellation()
                    try await play(audio)
                }
                if generation == request { end("Done · \(target.rawValue)") }
            } catch is CancellationError {
                if generation == request { end("Stopped") }
            } catch {
                if generation == request { end(error.localizedDescription) }
            }
        }
    }

    @MainActor private func play(_ audio: Data) async throws {
        let output = try AVAudioPlayer(data: SpeechClient.wave(audio))
        output.enableRate = true
        output.rate = speed
        guard output.prepareToPlay() && output.play() else {
            throw SpeechFailure.settings("The audio device could not play the response.")
        }
        player = output
        readButton.title = "Pause"
        readButton.isEnabled = true
        status.stringValue = "Reading · \(source?.rawValue ?? "")"
        while output.isPlaying || paused {
            try await Task.sleep(nanoseconds: 70_000_000)
        }
        player = nil
        readButton.title = "Read"
        readButton.isEnabled = false
    }

    private func end(_ message: String) {
        player?.stop()
        player = nil
        job = nil
        paused = false
        readButton.title = "Read"
        readButton.isEnabled = true
        stopButton.isEnabled = false
        status.stringValue = message
    }

    @objc private func stopPressed() {
        generation += 1
        job?.cancel()
        end("Stopped")
    }
}

if CommandLine.arguments.contains("--self-test") {
    do { try MacChecks.run() }
    catch {
        FileHandle.standardError.write(Data(("\(error)\n").utf8))
        exit(1)
    }
} else {
    let app = NSApplication.shared
    let reader = ReplyReaderApp()
    app.delegate = reader
    app.run()
}
