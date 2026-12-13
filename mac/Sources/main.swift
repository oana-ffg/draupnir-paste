import AppKit

MacIO.runHelperIfNeeded()
let application = NSApplication.shared
let delegate = App()
application.delegate = delegate
application.setActivationPolicy(.accessory)
application.run()
