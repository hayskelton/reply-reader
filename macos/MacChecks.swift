import AVFoundation
import Foundation

enum MacChecks {
    static func run() throws {
        func check(_ value: @autoclosure () -> Bool, _ description: String) throws {
            if !value() { throw NSError(domain: description, code: 1) }
        }
        func button(_ label: String) -> ReplyNode { ReplyNode(role: "AXButton", labels: [label]) }
        func window(_ label: String, _ children: [ReplyNode]) -> ReplyNode {
            ReplyNode(role: "AXWindow", children: [ReplyNode(role: "AXGroup", labels: [label], children: children)])
        }
        let body = ReplyNode(role: "AXStaticText", value: "This is the completed reply.")
        let reply = ReplyNode(role: "AXArticle", labels: ["Message 2"], children: [
            ReplyNode(role: "AXHeading", labels: ["Claude responded"]), body, button("Copy"), button("Read aloud")
        ])
        let user = ReplyNode(role: "AXArticle", labels: ["Message 3"], children: [
            ReplyNode(role: "AXHeading", labels: ["You said"]), ReplyNode(role: "AXStaticText", value: "Unrelated prompt.")
        ])
        let codex = ReplyNode(role: "AXArticle", children: [body, button("Copy"), button("Read aloud")])
        let project = ReplyNode(role: "AXArticle", labels: ["Message 2"], children: [
            ReplyNode(role: "AXHeading", labels: ["Claude responded"]), body,
            ReplyNode(role: "AXToolbar", labels: ["Message actions"], children: [button("Copy")])
        ])
        let unfinished = ReplyNode(role: "AXArticle", labels: ["Message 3"], children: [
            ReplyNode(role: "AXHeading", labels: ["Claude responded"]), body, button("Copy code")
        ])
        try check(ReplyLookup.latestCompleted(in: window("Chat messages", [reply]), source: .claude) == body.value, "Claude automatically finds the completed reply")
        try check(ReplyLookup.latestCompleted(in: window("Conversation", [codex]), source: .codex) == body.value, "Codex automatically finds the completed reply")
        try check(ReplyLookup.latestCompleted(in: window("Chat messages", [project]), source: .claude) == body.value, "Claude Projects uses a message-scoped toolbar")
        try check(ReplyLookup.latestCompleted(in: window("Chat messages", [reply, unfinished]), source: .claude) == nil, "Code-block buttons do not establish a completed reply")
        try check(ReplyLookup.latestCompleted(in: window("Chat messages", [reply, user]), source: .claude) == nil, "Earlier answers stay silent when a new user message follows")
        try check(ReplyLookup.latestCompleted(in: window("Sidebar", [reply]), source: .codex) == nil, "Unverified pages stay silent")
        let settings = try SpeechSettings("OPENAI_API_KEY=sk-fixture\n")
        try check(settings.model == "gpt-realtime-2.1-mini" && settings.voice == "marin" && settings.endpoint == nil, "OpenAI defaults")
        let local = try SpeechSettings("""
            OPENAI_API_KEY=sk-fixture
            REPLY_READER_SPEECH_URL=http://127.0.0.1:8880/v1/audio/speech
            REPLY_READER_SPEECH_MODEL=kokoro
            REPLY_READER_SPEECH_VOICE=af_heart
            """)
        try check(local.key.isEmpty && local.model == "kokoro" && local.endpoint?.host == "127.0.0.1", "Local speech never gets the OpenAI key")
        try check(SpeechClient.passages(String(repeating: "word ", count: 900)).allSatisfy { $0.count <= 1050 }, "Long replies split into bounded passages")
        let wav = SpeechClient.wave(Data(repeating: 0, count: 48_000))
        let player = try AVAudioPlayer(data: wav)
        try check(abs(player.duration - 1) < 0.001 && player.numberOfChannels == 1, "24 kHz PCM decodes on a Mac")
        print("PASS: reply lookup, stale reply guards, speech configuration and macOS WAV decoding.")
    }
}
