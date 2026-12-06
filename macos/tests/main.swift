import AppKit

final class ChatFixture: NSObject, NSApplicationDelegate {
    private var window: NSWindow!

    func applicationDidFinishLaunching(_ notification: Notification) {
        let claude = Bundle.main.bundleIdentifier == "com.anthropic.claudefordesktop"
        let assistant = NSTextField(labelWithString: claude ? "Claude responded" : "Assistant")
        assistant.setAccessibilityLabel(claude ? "Claude responded" : "Assistant")
        let syntheticReply = claude ? "A finished Claude reply for testing." : "A finished Codex reply for testing."
        let reply = NSTextField(labelWithString: syntheticReply)
        let copy = NSButton(title: "Copy", target: nil, action: nil)
        let readAloud = NSButton(title: "Read aloud", target: nil, action: nil)
        let actions = group("Message actions", [copy, readAloud])
        let message = group("Message 2", [assistant, reply, actions])
        var messages: [NSView] = [message]
        if CommandLine.arguments.contains("--unfinished") {
            let user = NSTextField(labelWithString: "You said")
            user.setAccessibilityLabel("You said")
            messages.append(group("Message 3", [user,
                NSTextField(labelWithString: "This new turn has no answer yet.")]))
        }

        let conversation = group(claude ? "Chat messages" : "Conversation", messages)
        window = NSWindow(contentRect: NSRect(x: 120, y: 180, width: 530, height: 260),
                          styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = claude ? "Synthetic Claude chat" : "Synthetic Codex chat"
        window.contentView = conversation
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func group(_ label: String, _ children: [NSView]) -> NSStackView {
        let stack = NSStackView(views: children)
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 8
        stack.setAccessibilityElement(true)
        stack.setAccessibilityRole(.group)
        stack.setAccessibilityLabel(label)
        stack.setAccessibilityChildren(children)
        return stack
    }
}

let app = NSApplication.shared
let fixture = ChatFixture()
app.delegate = fixture
app.setActivationPolicy(.regular)
app.run()
