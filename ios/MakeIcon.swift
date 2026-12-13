import CoreGraphics
import Foundation
import ImageIO

// iOS app icons have no alpha channel. Use the same midnight as the history view.
let source = URL(filePath: "../assets/AppIcon.png")
let output = URL(filePath: "App/Assets.xcassets/AppIcon.appiconset/AppIcon.png")
let bounds = CGRect(x: 0, y: 0, width: 1024, height: 1024)
guard let file = CGImageSourceCreateWithURL(source as CFURL, nil),
      let image = CGImageSourceCreateImageAtIndex(file, 0, nil),
      let colorSpace = CGColorSpace(name: CGColorSpace.sRGB),
      let context = CGContext(data: nil, width: 1024, height: 1024, bitsPerComponent: 8, bytesPerRow: 0,
                              space: colorSpace, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
else { fatalError("Cannot load the shared app icon.") }
context.setFillColor(red: 16/255, green: 23/255, blue: 38/255, alpha: 1)
context.fill(bounds)
context.draw(image, in: bounds)
guard let rendered = context.makeImage(),
      let destination = CGImageDestinationCreateWithURL(output as CFURL, "public.png" as CFString, 1, nil)
else { fatalError("Cannot create iOS icon.") }
CGImageDestinationAddImage(destination, rendered, nil)
guard CGImageDestinationFinalize(destination) else { fatalError("Cannot write iOS icon.") }
