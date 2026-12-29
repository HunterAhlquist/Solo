import Foundation
import ImageIO
import UniformTypeIdentifiers
import ZIPFoundation

/// The picture an art app keeps inside its own file, made into a preview the instance takes:
/// PNG or JPEG, no more than 2,560 pixels a side. The web client finds the same pictures in
/// the same files (`js/media/art-formats.js`). Nil where nothing but its app can read the file.
nonisolated enum ArtPreview {
    static let edge = 2560
    /// The instance takes no preview larger than this.
    private static let limit = 10 * 1024 * 1024

    @concurrent static func make(from url: URL) async -> Data? {
        picture(url).flatMap(encoded)
    }

    @concurrent static func make(from data: Data) async -> Data? {
        CGImageSourceCreateWithData(data as CFData, nil).flatMap(shrunk).flatMap(encoded)
    }

    private static func picture(_ url: URL) -> CGImage? {
        guard let file = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? file.close() }
        // By its first bytes: names lie, and "Save a copy" keeps an old one.
        let head = (try? file.read(upToCount: 8)).map { [UInt8]($0) } ?? []
        if head.starts(with: [0x50, 0x4B, 3, 4]) { return archived(url) }
        if head.starts(with: [0, 0xFF, 0x4B, 0x41]) { return affinity(file) }
        if head.starts(with: Array("8BPS".utf8)), !holdsWholePicture(file) { return nil }
        return CGImageSourceCreateWithURL(url as CFURL, nil).flatMap(shrunk)
    }

    /// Photoshop can save without a flattened picture, and then writes a blank one and says
    /// that it isn't real, in resource 1057.
    private static func holdsWholePicture(_ file: FileHandle) -> Bool {
        func bytes(_ at: UInt64, _ count: Int) -> [UInt8]? {
            guard (try? file.seek(toOffset: at)) != nil, let data = try? file.read(upToCount: count), data.count == count else { return nil }
            return [UInt8](data)
        }
        func number(_ bytes: ArraySlice<UInt8>) -> UInt64 { bytes.reduce(0) { $0 << 8 | UInt64($1) } }
        guard let modes = bytes(26, 4) else { return true }
        var at = 30 + number(modes[...])
        guard let length = bytes(at, 4) else { return true }
        at += 4
        let end = at + number(length[...])
        while at + 12 <= end, let head = bytes(at, 7), head.starts(with: Array("8BIM".utf8)) {
            // A name with its length before it, the two padded to an even count, and then the size.
            let sizeAt = at + 6 + (UInt64(head[6]) + 2) / 2 * 2
            guard let size = bytes(sizeAt, 4) else { return true }
            if number(head[4..<6]) == 1057 { return bytes(sizeAt + 8, 1)?[0] != 0 }
            at = sizeAt + 4 + (number(size[...]) + 1) / 2 * 2
        }
        return true
    }

    /// Krita and OpenRaster keep the whole picture; Procreate a smaller one.
    static func archived(_ url: URL, limit: Int = 160 * 1024 * 1024) -> CGImage? {
        guard let archive = try? Archive(url: url, accessMode: .read) else { return nil }
        let names = ["mergedimage.png", "QuickLook/Thumbnail.png", "preview.png", "Thumbnails/thumbnail.png"]
        guard let entry = names.lazy.compactMap({ archive[$0] }).first, entry.uncompressedSize < limit else { return nil }
        var data = Data()
        // Counted as it comes: the size an archive gives for an entry is only what it says.
        guard (try? archive.extract(entry, consumer: { part in
            guard data.count + part.count <= limit else { throw CocoaError(.fileReadTooLarge) }
            data.append(part)
        })) != nil else { return nil }
        return CGImageSourceCreateWithData(data as CFData, nil).flatMap(shrunk)
    }

    /// Affinity's format is not published, but the last thing in its files is a PNG of the document.
    private static func affinity(_ file: FileHandle) -> CGImage? {
        guard let size = try? file.seekToEnd() else { return nil }
        let from = size > 32 * 1024 * 1024 ? size - 32 * 1024 * 1024 : 0
        guard (try? file.seek(toOffset: from)) != nil, let tail = try? file.readToEnd(),
              let start = tail.range(of: Data([137, 80, 78, 71, 13, 10, 26, 10]), options: .backwards)?.lowerBound else { return nil }
        // ImageIO stops at the PNG's own end and never minds what follows it.
        return CGImageSourceCreateWithData(Data(tail[start...]) as CFData, nil).flatMap(shrunk)
    }

    private static func shrunk(_ source: CGImageSource) -> CGImage? {
        guard CGImageSourceGetCount(source) > 0 else { return nil }
        return CGImageSourceCreateThumbnailAtIndex(source, 0, [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: edge,
        ] as CFDictionary)
    }

    /// JPEG, or PNG where some of the picture can be seen through and it isn't too large for one.
    private static func encoded(_ image: CGImage) -> Data? {
        // Drawn over, whatever its depth and color space were: a preview is for looking at.
        func drawn(_ info: CGImageAlphaInfo, on paper: CGColor? = nil) -> CGContext? {
            let context = CGContext(data: nil, width: image.width, height: image.height, bitsPerComponent: 8, bytesPerRow: 0,
                                    space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: info.rawValue)
            let page = CGRect(x: 0, y: 0, width: image.width, height: image.height)
            if let paper {
                context?.setFillColor(paper)
                context?.fill(page)
            }
            context?.draw(image, in: page)
            return context
        }
        func written(_ context: CGContext?, _ type: UTType) -> Data? {
            let data = NSMutableData()
            guard let made = context?.makeImage(),
                  let destination = CGImageDestinationCreateWithData(data, type.identifier as CFString, 1, nil) else { return nil }
            CGImageDestinationAddImage(destination, made, [kCGImageDestinationLossyCompressionQuality: 0.88] as CFDictionary)
            return CGImageDestinationFinalize(destination) && data.length <= limit ? data as Data : nil
        }
        if ![.none, .noneSkipFirst, .noneSkipLast].contains(image.alphaInfo), let clear = drawn(.premultipliedLast), seenThrough(clear),
           let png = written(clear, .png) {
            return png
        }
        return written(drawn(.noneSkipLast, on: CGColor(gray: 1, alpha: 1)), .jpeg)
    }

    private static func seenThrough(_ context: CGContext) -> Bool {
        guard let data = context.data else { return false }
        let bytes = data.assumingMemoryBound(to: UInt8.self)
        for row in 0..<context.height {
            let start = row * context.bytesPerRow
            for column in 0..<context.width where bytes[start + column * 4 + 3] < 255 { return true }
        }
        return false
    }
}
