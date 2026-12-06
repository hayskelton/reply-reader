import Foundation

enum ChatSource: String {
    case codex = "Codex"
    case claude = "Claude Code"
}

struct ReplyNode {
    let role: String
    var labels: [String] = []
    var value = ""
    var classes: [String] = []
    var children: [ReplyNode] = []

    func hasLabel(_ label: String) -> Bool {
        labels.contains { $0.compare(label, options: [.caseInsensitive]) == .orderedSame }
    }

    func hasPrefix(_ prefix: String) -> Bool {
        labels.contains { $0.lowercased().hasPrefix(prefix) }
    }

    func hasClass(_ token: String) -> Bool {
        classes.contains(token)
    }

    func find(_ predicate: (ReplyNode) -> Bool) -> [ReplyNode] {
        if predicate(self) { return [self] }
        return children.flatMap { $0.find(predicate) }
    }
}

enum ReplyLookup {
    static func latestCompleted(in window: ReplyNode, source: ChatSource) -> String? {
        let scopes = window.find { node in
            guard ["AXGroup", "AXList", "AXScrollArea", "AXWebArea"].contains(node.role) else { return false }
            switch source {
            case .codex: return node.hasLabel("Conversation") || node.hasLabel("Chat messages")
            case .claude: return node.hasLabel("Chat messages")
            }
        }
        guard scopes.count == 1, let scope = scopes.first else { return nil }
        let turns = scope.children.flatMap { $0.find(isTurn) }
        guard let latest = turns.last else { return nil }
        guard latest.find({
            $0.hasPrefix("you said") || $0.hasClass("group/user-message")
        }).isEmpty else { return nil }

        let labelsAssistant = !latest.find {
            $0.hasPrefix("claude responded") || $0.hasLabel("Assistant") ||
                $0.hasLabel("Codex responded") || $0.hasClass("group/assistant-message")
        }.isEmpty
        let footer = latest.find { $0.role == "AXButton" }
        let hasCopy = footer.contains { $0.hasLabel("Copy") || $0.hasLabel("Copy response") }
        let hasRead = footer.contains { $0.hasLabel("Read aloud") || $0.hasLabel("Stop reading aloud") }
        let projectReply = !latest.find {
            ($0.hasLabel("Message actions") || $0.hasClass("group/message-actions")) &&
                !$0.find { $0.role == "AXButton" && $0.hasLabel("Copy") }.isEmpty
        }.isEmpty
        guard hasCopy && (hasRead || (source == .claude && projectReply)),
              labelsAssistant || (source == .codex && hasRead) else { return nil }

        let passage = speechLines(latest).joined(separator: "\n")
        return passage.contains(where: { $0.isLetter || $0.isNumber }) ? passage : nil
    }

    private static func isTurn(_ node: ReplyNode) -> Bool {
        node.role == "AXArticle" || node.hasPrefix("message ") ||
            node.hasClass("group/message-row") || node.hasClass("group/assistant-message") ||
            node.hasClass("group/user-message") ||
            node.children.contains { $0.hasPrefix("claude responded") || $0.hasPrefix("you said") }
    }

    private static func speechLines(_ node: ReplyNode) -> [String] {
        let excludedRoles = ["AXButton", "AXMenu", "AXMenuItem", "AXToolbar", "AXTextField", "AXTextArea", "AXImage"]
        if excludedRoles.contains(node.role) || node.hasLabel("Message actions") ||
            node.hasPrefix("claude responded") || node.hasPrefix("you said") ||
            node.hasLabel("Assistant") || node.hasLabel("Codex responded") ||
            node.hasClass("group/message-actions") { return [] }
        if node.children.isEmpty && ["AXStaticText", "AXLink", "AXHeading", "AXParagraph"].contains(node.role) {
            let text = (node.value.isEmpty ? node.labels.first ?? "" : node.value)
                .trimmingCharacters(in: .whitespacesAndNewlines)
            if text.isEmpty || text.lowercased().hasPrefix("https://") ||
                text.lowercased().hasPrefix("http://") { return [] }
            return [text]
        }
        return node.children.flatMap(speechLines)
    }
}
