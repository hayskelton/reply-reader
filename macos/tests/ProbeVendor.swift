import AppKit
import ApplicationServices

func attribute(_ element: AXUIElement, _ key: String) -> CFTypeRef? {
    var value: CFTypeRef?
    return AXUIElementCopyAttributeValue(element, key as CFString, &value) == .success ? value : nil
}

func includesWebArea(_ element: AXUIElement, budget: inout Int, depth: Int = 0) -> Bool {
    guard budget > 0, depth < 20 else { return false }
    budget -= 1
    if attribute(element, kAXRoleAttribute) as? String == "AXWebArea" { return true }
    for child in attribute(element, kAXChildrenAttribute) as? [AXUIElement] ?? [] {
        if includesWebArea(child, budget: &budget, depth: depth + 1) { return true }
    }
    return false
}

let name = CommandLine.arguments[1]
let id = CommandLine.arguments[2]
guard AXIsProcessTrusted() else {
    print("RESULT \(name): hosted Accessibility permission is unavailable.")
    exit(0)
}
let stopAt = Date().addingTimeInterval(25)
var process: NSRunningApplication?
var version = "unknown"
var windows = 0
var webArea = false
while Date() < stopAt {
    if let app = NSRunningApplication.runningApplications(withBundleIdentifier: id).first {
        process = app
        version = app.bundleURL.flatMap(Bundle.init(url:)).flatMap {
            $0.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
        } ?? "unknown"
        let ax = AXUIElementCreateApplication(app.processIdentifier)
        AXUIElementSetMessagingTimeout(ax, 0.25)
        _ = AXUIElementSetAttributeValue(ax, "AXManualAccessibility" as CFString, kCFBooleanTrue)
        let candidates = attribute(ax, kAXWindowsAttribute) as? [AXUIElement] ?? []
        windows = max(windows, candidates.count)
        var budget = 320
        webArea = candidates.contains { includesWebArea($0, budget: &budget) }
        if webArea { break }
    }
    Thread.sleep(forTimeInterval: 0.7)
}
print("RESULT \(name) \(version): launched=\(process != nil) accessibilityWindows=\(windows) webArea=\(webArea)")
_ = process?.terminate()
