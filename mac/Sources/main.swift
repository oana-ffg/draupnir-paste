import AppKit

OCR.runHelperIfNeeded()
let application = NSApplication.shared
let delegate: App
do {
    delegate = App(profile: CommandLine.arguments.contains("--idle-probe") ? try Profile.probe() : .standard())
} catch {
    FileHandle.standardError.write(Data("Probe failed: \(error.localizedDescription)\n".utf8))
    exit(1)
}
application.delegate = delegate
application.setActivationPolicy(.accessory)
application.run()
