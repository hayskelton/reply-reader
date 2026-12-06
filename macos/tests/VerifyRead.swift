import AppKit
import ApplicationServices

func attribute(_ element: AXUIElement, _ key: String) -> CFTypeRef? {
    var value: CFTypeRef?
    return AXUIElementCopyAttributeValue(element, key as CFString, &value) == .success ? value : nil
}

func labels(_ element: AXUIElement) -> [String] {
    [kAXTitleAttribute, kAXDescriptionAttribute, kAXValueAttribute].compactMap { attribute(element, $0) as? String }
}

func elements(_ current: AXUIElement, depth: Int = 0) -> [AXUIElement] {
    guard depth < 12 else { return [] }
    let children = attribute(current, kAXChildrenAttribute) as? [AXUIElement] ?? []
    return [current] + children.flatMap { elements($0, depth: depth + 1) }
}

func waitFor<T>(_ seconds: TimeInterval = 9, _ find: () -> T?) -> T? {
    let timeout = Date().addingTimeInterval(seconds)
    repeat {
        if let match = find() { return match }
        Thread.sleep(forTimeInterval: 0.1)
    } while Date() < timeout
    return nil
}

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}

guard AXIsProcessTrusted(), let readerPID = Int32(CommandLine.arguments[1]),
      let sourcePID = Int32(CommandLine.arguments[2]),
      let source = NSRunningApplication(processIdentifier: sourcePID) else { fail("Mac test is missing the accessibility permission or app process.") }
let expected = CommandLine.arguments[3]
let reader = AXUIElementCreateApplication(readerPID)
let fixture = AXUIElementCreateApplication(sourcePID)
AXUIElementSetMessagingTimeout(reader, 1)
AXUIElementSetMessagingTimeout(fixture, 1)
_ = source.activate(options: [.activateIgnoringOtherApps, .activateAllWindows])
let active = waitFor { () -> Bool? in
    NSWorkspace.shared.frontmostApplication?.processIdentifier == sourcePID ? true : nil
}
guard active == true else { fail("The synthetic chat could not become the active window.") }
let fixtureWindows = attribute(fixture, kAXWindowsAttribute) as? [AXUIElement] ?? []
guard fixtureWindows.count == 1 else { fail("The synthetic chat did not expose a window.") }
let snapshots = fixtureWindows.flatMap { elements($0) }.flatMap(labels)
guard snapshots.contains("Conversation") || snapshots.contains("Chat messages") else {
    fail("The synthetic fixture did not expose the conversation scope.")
}
func readerWindows() -> [AXUIElement] {
    attribute(reader, kAXWindowsAttribute) as? [AXUIElement] ?? []
}
guard let button = waitFor(9, {
    readerWindows().flatMap { elements($0) }.first { element in
        attribute(element, kAXRoleAttribute) as? String == "AXButton" && labels(element).contains("Read")
    }
}) else { fail("The extracted app did not expose its Read button.") }
guard AXUIElementPerformAction(button, kAXPressAction as CFString) == .success else {
    fail("macOS could not press the app's Read button.")
}

let result = waitFor(12) { () -> String? in
    readerWindows().flatMap { elements($0) }.flatMap(labels).first { $0 == expected }
}
guard result != nil else {
    let statuses = readerWindows().flatMap { elements($0) }.flatMap(labels)
    fail("Expected \(expected). The app panel showed: \(statuses.joined(separator: " | "))")
}
guard NSWorkspace.shared.frontmostApplication?.processIdentifier == sourcePID else {
    fail("The Read button moved the active focus away from the chat.")
}
print("PASS: native Read button, real Accessibility and expected panel status: \(expected)")
