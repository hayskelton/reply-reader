import AppKit
import ApplicationServices

enum AccessibilityFailure: LocalizedError {
    case permission, unsupportedApp, inaccessible, ambiguous, changed

    var errorDescription: String? {
        switch self {
        case .permission: return "Allow Reply Reader in System Settings → Privacy & Security → Accessibility, then try again."
        case .unsupportedApp: return "Bring your Codex chat or Claude Code session to the front."
        case .inaccessible: return "This app did not expose its conversation to macOS Accessibility."
        case .ambiguous: return "Reply Reader could not verify the latest completed reply in this window."
        case .changed: return "The active app changed. Go back to the reply and press Read again."
        }
    }
}

enum MacAccessibility {
    static func requestPermission() {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        _ = AXIsProcessTrustedWithOptions([key: true] as CFDictionary)
    }

    static func source(for id: String?) -> ChatSource? {
        switch id {
        case "com.openai.codex": return .codex
        case "com.anthropic.claudefordesktop": return .claude
        default: return nil
        }
    }

    static func read(pid: pid_t, source: ChatSource) throws -> String {
        guard AXIsProcessTrusted() else { throw AccessibilityFailure.permission }
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.35)
        AXUIElementSetAttributeValue(app, "AXManualAccessibility" as CFString, kCFBooleanTrue)

        guard let window = focusedWindow(app) else { throw AccessibilityFailure.inaccessible }
        var budget = 1200
        let deadline = ProcessInfo.processInfo.systemUptime + 4
        let snapshot = try readNode(window, budget: &budget, deadline: deadline)
        guard let text = ReplyLookup.latestCompleted(in: snapshot, source: source) else {
            throw AccessibilityFailure.ambiguous
        }
        guard let current = focusedWindow(app), CFEqual(window, current) else { throw AccessibilityFailure.changed }
        return text
    }

    private static func focusedWindow(_ app: AXUIElement) -> AXUIElement? {
        if let item = attribute(app, kAXFocusedWindowAttribute), CFGetTypeID(item) == AXUIElementGetTypeID() {
            return (item as! AXUIElement)
        }
        let windows = attribute(app, kAXWindowsAttribute) as? [AXUIElement]
        return windows?.count == 1 ? windows?.first : nil
    }

    private static func attribute(_ element: AXUIElement, _ key: String) -> CFTypeRef? {
        var result: CFTypeRef?
        return AXUIElementCopyAttributeValue(element, key as CFString, &result) == .success ? result : nil
    }

    private static func readNode(_ element: AXUIElement, budget: inout Int, deadline: Double, depth: Int = 0) throws -> ReplyNode {
        guard budget > 0, depth < 40, ProcessInfo.processInfo.systemUptime < deadline else {
            throw AccessibilityFailure.ambiguous
        }
        budget -= 1
        var list: CFArray?
        let keys = [kAXRoleAttribute, kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute,
                    "AXDOMClassList", "AXDOMIdentifier", "AXHidden", kAXChildrenAttribute, kAXRoleDescriptionAttribute]
        let status = AXUIElementCopyMultipleAttributeValues(element, keys as CFArray, [], &list)
        guard status == .success, let values = list as? [Any], values.count == keys.count else {
            throw AccessibilityFailure.inaccessible
        }
        let rawRole = values[0] as? String ?? ""
        let role = (values[8] as? String)?.lowercased() == "article" ? "AXArticle" : rawRole
        let labels = [values[1] as? String, values[2] as? String, values[5] as? String].compactMap { $0 }
        let classes = values[4] as? [String] ?? (values[4] as? String ?? "").split(separator: " ").map(String.init)
        let hidden = values[6] as? Bool ?? false
        let skipRoles = ["AXMenuBar", "AXMenu", "AXScrollBar"]
        var node = ReplyNode(role: role, labels: labels, value: values[3] as? String ?? "", classes: classes)
        if hidden { return ReplyNode(role: "AXHidden") }
        if skipRoles.contains(role) || node.hasLabel("Sidebar") { return node }
        for child in values[7] as? [AXUIElement] ?? [] {
            node.children.append(try readNode(child, budget: &budget, deadline: deadline, depth: depth + 1))
        }
        return node
    }
}
