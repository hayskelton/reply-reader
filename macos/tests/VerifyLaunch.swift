import AppKit
import ApplicationServices
import CoreGraphics

var launched: NSRunningApplication?
var panel: [String: Any]?
let wrapUp = {
    _ = launched?.terminate()
}
let timeout = Date().addingTimeInterval(12)
while Date() < timeout {
    let matches = NSRunningApplication.runningApplications(withBundleIdentifier: "dev.hayskelton.replyreader")
    if let instance = matches.first {
        launched = instance
        let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]]
        panel = windows?.first { window in
            guard (window[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value == instance.processIdentifier,
                  (window[kCGWindowLayer as String] as? NSNumber)?.intValue == NSWindow.Level.floating.rawValue,
                  let bounds = window[kCGWindowBounds as String] as? [String: NSNumber] else { return false }
            return (bounds["Width"]?.doubleValue ?? 0) >= 350 && (bounds["Height"]?.doubleValue ?? 0) >= 95
        }
        if panel != nil { break }
    }
    Thread.sleep(forTimeInterval: 0.25)
}
guard let app = launched, !app.isTerminated, panel != nil else {
    wrapUp()
    FileHandle.standardError.write(Data("The extracted app did not show its floating panel in this macOS session.\n".utf8))
    exit(1)
}
print("PASS: macOS opened the extracted app and its floating panel appeared in WindowServer.")
print("Hosted test process has Accessibility permission: \(AXIsProcessTrusted()).")
wrapUp()
