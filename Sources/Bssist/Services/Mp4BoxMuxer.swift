import Foundation

/// Pure-Swift zero-dependency ISO-BMFF (fMP4) multi-track lossless muxer.
/// Enables native 2K / 4K / 8K AV1, HEVC, and AVC MP4 muxing on macOS even when AVFoundation rejects AV1 or FFmpeg is absent.
enum Mp4BoxMuxer {
    private struct BoxHeader {
        let type: String
        let offset: UInt64
        let size: UInt64
        let headerSize: Int
    }

    static func muxFragmentedMP4(videoURL: URL, audioURL: URL, outputURL: URL) throws {
        let fm = FileManager.default
        let tempOutURL = outputURL.deletingLastPathComponent()
            .appendingPathComponent(".\(UUID().uuidString).muxing.mp4")
        defer { try? fm.removeItem(at: tempOutURL) }

        let vHandle = try FileHandle(forReadingFrom: videoURL)
        defer { try? vHandle.close() }
        let aHandle = try FileHandle(forReadingFrom: audioURL)
        defer { try? aHandle.close() }

        let vBoxes = try readTopLevelBoxes(from: vHandle)
        let aBoxes = try readTopLevelBoxes(from: aHandle)

        guard let vMoov = vBoxes.first(where: { $0.type == "moov" }),
              let aMoov = aBoxes.first(where: { $0.type == "moov" }) else {
            throw BiliError.streamUnavailable("非标准分段 MP4 容器，无法内置混流")
        }

        let ftypData: Data
        if let vFtyp = vBoxes.first(where: { $0.type == "ftyp" }) {
            ftypData = try readBoxData(from: vHandle, box: vFtyp)
        } else {
            ftypData = buildDefaultFtyp()
        }

        var vMoovData = try readBoxData(from: vHandle, box: vMoov)
        let aMoovData = try readBoxData(from: aHandle, box: aMoov)

        // Patch hev1 -> hvc1 inside video moov for native QuickTime / AVKit playback
        patchFourCC(&vMoovData, target: [0x68, 0x65, 0x76, 0x31], replacement: [0x68, 0x76, 0x63, 0x31])

        let mergedMoov = mergeMoovBoxes(vMoov: vMoovData, aMoov: aMoovData)

        fm.createFile(atPath: tempOutURL.path, contents: nil)
        let outHandle = try FileHandle(forWritingTo: tempOutURL)
        defer { try? outHandle.close() }

        try outHandle.write(contentsOf: ftypData)
        try outHandle.write(contentsOf: mergedMoov)

        let vFragments = collectFragments(vBoxes)
        let aFragments = collectFragments(aBoxes)
        let vTotal = max(1, vFragments.count)
        let aTotal = max(1, aFragments.count)

        var seqNumber: UInt32 = 1
        var vIdx = 0
        var aIdx = 0

        // Proportional interleaving keeps audio & video fragments co-located across multi-GB 4K/8K files
        while vIdx < vFragments.count || aIdx < aFragments.count {
            try Task.checkCancellation()

            let takeVideo: Bool
            if vIdx < vFragments.count && aIdx < aFragments.count {
                takeVideo = (Double(vIdx) / Double(vTotal)) <= (Double(aIdx) / Double(aTotal))
            } else {
                takeVideo = vIdx < vFragments.count
            }

            if takeVideo {
                let pair = vFragments[vIdx]
                vIdx += 1
                let newMoofOffset = try outHandle.offset()
                var moofData = try readBoxData(from: vHandle, box: pair.moof)
                patchMoofHeader(&moofData, sequenceNumber: seqNumber, trackID: 1, oldMoofOffset: pair.moof.offset, newMoofOffset: newMoofOffset)
                seqNumber &+= 1
                try outHandle.write(contentsOf: moofData)
                try copySlice(from: vHandle, offset: pair.mdat.offset, size: pair.mdat.size, to: outHandle)
            } else if aIdx < aFragments.count {
                let pair = aFragments[aIdx]
                aIdx += 1
                let newMoofOffset = try outHandle.offset()
                var moofData = try readBoxData(from: aHandle, box: pair.moof)
                patchMoofHeader(&moofData, sequenceNumber: seqNumber, trackID: 2, oldMoofOffset: pair.moof.offset, newMoofOffset: newMoofOffset)
                seqNumber &+= 1
                try outHandle.write(contentsOf: moofData)
                try copySlice(from: aHandle, offset: pair.mdat.offset, size: pair.mdat.size, to: outHandle)
            }
        }

        try outHandle.synchronize()
        try outHandle.close()
        try? fm.removeItem(at: outputURL)
        try fm.moveItem(at: tempOutURL, to: outputURL)
    }

    private static func collectFragments(_ boxes: [BoxHeader]) -> [(moof: BoxHeader, mdat: BoxHeader)] {
        var result: [(BoxHeader, BoxHeader)] = []
        var i = 0
        while i + 1 < boxes.count {
            if boxes[i].type == "moof" {
                var found = false
                for j in (i + 1)..<boxes.count {
                    if boxes[j].type == "mdat" {
                        result.append((boxes[i], boxes[j]))
                        i = j + 1
                        found = true
                        break
                    }
                    if boxes[j].type == "moof" { break }
                }
                if !found { i += 1 }
            } else {
                i += 1
            }
        }
        return result
    }

    private static func mergeMoovBoxes(vMoov: Data, aMoov: Data) -> Data {
        let vChildren = parseChildBoxes(in: vMoov, start: 8, end: vMoov.count)
        let aChildren = parseChildBoxes(in: aMoov, start: 8, end: aMoov.count)

        var aTrak: Data?
        var aTrex: Data?

        for child in aChildren {
            let s = Int(child.offset)
            let e = Int(child.offset + child.size)
            if child.type == "trak" {
                var slice = Data(aMoov[s..<e])
                patchTrakID(&slice, newTrackID: 2)
                aTrak = slice
            } else if child.type == "mvex" {
                let mvexChildren = parseChildBoxes(in: aMoov, start: s + child.headerSize, end: e)
                for mc in mvexChildren where mc.type == "trex" {
                    var trex = Data(aMoov[Int(mc.offset)..<Int(mc.offset + mc.size)])
                    if trex.count >= 16 {
                        writeUInt32BE(&trex, offset: 12, value: 2)
                    }
                    aTrex = trex
                }
            }
        }

        guard let aTrak else { return vMoov }

        var out = Data(count: 8)
        for child in vChildren {
            let s = Int(child.offset)
            let e = Int(child.offset + child.size)
            var slice = Data(vMoov[s..<e])

            if child.type == "mvhd" {
                if slice.count >= 108 {
                    writeUInt32BE(&slice, offset: slice.count - 4, value: 3)
                }
                out.append(slice)
            } else if child.type == "trak" {
                patchTrakID(&slice, newTrackID: 1)
                out.append(slice)
                out.append(aTrak)
            } else if child.type == "mvex", let aTrex {
                var newMvex = slice
                newMvex.append(aTrex)
                writeUInt32BE(&newMvex, offset: 0, value: UInt32(newMvex.count))
                out.append(newMvex)
            } else {
                out.append(slice)
            }
        }

        writeUInt32BE(&out, offset: 0, value: UInt32(out.count))
        out.replaceSubrange(4..<8, with: Array("moov".utf8))
        return out
    }

    private static func patchTrakID(_ trak: inout Data, newTrackID: UInt32) {
        let children = parseChildBoxes(in: trak, start: 8, end: trak.count)
        for c in children where c.type == "tkhd" {
            let verOffset = Int(c.offset) + c.headerSize
            if verOffset + 24 <= trak.count {
                let version = trak[verOffset]
                let idOffset = version == 1 ? verOffset + 20 : verOffset + 12
                if idOffset + 4 <= trak.count {
                    writeUInt32BE(&trak, offset: idOffset, value: newTrackID)
                }
            }
        }
    }

    private static func patchMoofHeader(
        _ moof: inout Data,
        sequenceNumber: UInt32,
        trackID: UInt32,
        oldMoofOffset: UInt64,
        newMoofOffset: UInt64
    ) {
        let children = parseChildBoxes(in: moof, start: 8, end: moof.count)
        for c in children {
            if c.type == "mfhd" {
                let seqOffset = Int(c.offset) + c.headerSize + 4
                if seqOffset + 4 <= moof.count {
                    writeUInt32BE(&moof, offset: seqOffset, value: sequenceNumber)
                }
            } else if c.type == "traf" {
                let trafStart = Int(c.offset) + c.headerSize
                let trafEnd = Int(c.offset + c.size)
                let trafChildren = parseChildBoxes(in: moof, start: trafStart, end: trafEnd)
                for tc in trafChildren where tc.type == "tfhd" {
                    let flagsOffset = Int(tc.offset) + tc.headerSize
                    let idOffset = flagsOffset + 4
                    if idOffset + 4 <= moof.count {
                        writeUInt32BE(&moof, offset: idOffset, value: trackID)
                        let tfFlags = (UInt32(moof[flagsOffset + 1]) << 16)
                            | (UInt32(moof[flagsOffset + 2]) << 8)
                            | UInt32(moof[flagsOffset + 3])
                        // Rebase explicit base_data_offset if base-data-offset-present (0x000001) is set
                        if (tfFlags & 0x000001) != 0, idOffset + 12 <= moof.count {
                            let oldBase = readUInt64BE(moof, offset: idOffset + 4)
                            let delta = Int64(bitPattern: oldBase) &- Int64(bitPattern: oldMoofOffset)
                            let newBase = UInt64(bitPattern: Int64(bitPattern: newMoofOffset) &+ delta)
                            writeUInt64BE(&moof, offset: idOffset + 4, value: newBase)
                        }
                    }
                }
            }
        }
    }

    private static func patchFourCC(_ data: inout Data, target: [UInt8], replacement: [UInt8]) {
        guard data.count >= 4 else { return }
        data.withUnsafeMutableBytes { rawBuf in
            guard let ptr = rawBuf.bindMemory(to: UInt8.self).baseAddress else { return }
            for i in 0...(rawBuf.count - 4) {
                if ptr[i] == target[0] && ptr[i + 1] == target[1] && ptr[i + 2] == target[2] && ptr[i + 3] == target[3] {
                    ptr[i] = replacement[0]
                    ptr[i + 1] = replacement[1]
                    ptr[i + 2] = replacement[2]
                    ptr[i + 3] = replacement[3]
                }
            }
        }
    }

    private static func readTopLevelBoxes(from handle: FileHandle) throws -> [BoxHeader] {
        let fileLen = try handle.seekToEnd()
        var list: [BoxHeader] = []
        var pos: UInt64 = 0

        while pos + 8 <= fileLen {
            try handle.seek(toOffset: pos)
            guard let hdr = try handle.read(upToCount: 8), hdr.count == 8 else { break }
            let sz32 = readUInt32BE(hdr, offset: 0)
            let type = String(decoding: hdr[4..<8], as: UTF8.self)
            var boxSize = UInt64(sz32)
            var hdrSize = 8

            if sz32 == 1 {
                guard let ext = try handle.read(upToCount: 8), ext.count == 8 else { break }
                boxSize = readUInt64BE(ext, offset: 0)
                hdrSize = 16
            } else if sz32 == 0 {
                boxSize = fileLen - pos
            }

            if boxSize < UInt64(hdrSize) || pos + boxSize > fileLen { break }
            list.append(BoxHeader(type: type, offset: pos, size: boxSize, headerSize: hdrSize))
            pos += boxSize
        }
        return list
    }

    private static func parseChildBoxes(in buffer: Data, start: Int, end: Int) -> [BoxHeader] {
        var list: [BoxHeader] = []
        var pos = start
        while pos + 8 <= end {
            let sz32 = readUInt32BE(buffer, offset: pos)
            let type = String(decoding: buffer[(pos + 4)..<(pos + 8)], as: UTF8.self)
            var boxSize = Int(sz32)
            var hdrSize = 8

            if sz32 == 1, pos + 16 <= end {
                boxSize = Int(readUInt64BE(buffer, offset: pos + 8))
                hdrSize = 16
            } else if sz32 == 0 {
                boxSize = end - pos
            }

            if boxSize < hdrSize || pos + boxSize > end { break }
            list.append(BoxHeader(type: type, offset: UInt64(pos), size: UInt64(boxSize), headerSize: hdrSize))
            pos += boxSize
        }
        return list
    }

    private static func readBoxData(from handle: FileHandle, box: BoxHeader) throws -> Data {
        try handle.seek(toOffset: box.offset)
        guard let data = try handle.read(upToCount: Int(box.size)), data.count == Int(box.size) else {
            throw CocoaError(.fileReadCorruptFile)
        }
        return data
    }

    private static func copySlice(from src: FileHandle, offset: UInt64, size: UInt64, to dst: FileHandle) throws {
        try src.seek(toOffset: offset)
        var remaining = size
        let chunkSize: UInt64 = 262_144
        while remaining > 0 {
            let toRead = Int(min(chunkSize, remaining))
            guard let chunk = try src.read(upToCount: toRead), !chunk.isEmpty else { break }
            try dst.write(contentsOf: chunk)
            remaining -= UInt64(chunk.count)
        }
    }

    private static func buildDefaultFtyp() -> Data {
        var d = Data(count: 24)
        writeUInt32BE(&d, offset: 0, value: 24)
        d.replaceSubrange(4..<12, with: Array("ftypisom".utf8))
        writeUInt32BE(&d, offset: 12, value: 512)
        d.replaceSubrange(16..<24, with: Array("isomiso6".utf8))
        return d
    }

    private static func readUInt32BE(_ d: Data, offset: Int) -> UInt32 {
        let b0 = UInt32(d[d.startIndex + offset]) << 24
        let b1 = UInt32(d[d.startIndex + offset + 1]) << 16
        let b2 = UInt32(d[d.startIndex + offset + 2]) << 8
        let b3 = UInt32(d[d.startIndex + offset + 3])
        return b0 | b1 | b2 | b3
    }

    private static func readUInt64BE(_ d: Data, offset: Int) -> UInt64 {
        let hi = UInt64(readUInt32BE(d, offset: offset)) << 32
        let lo = UInt64(readUInt32BE(d, offset: offset + 4))
        return hi | lo
    }

    private static func writeUInt32BE(_ d: inout Data, offset: Int, value: UInt32) {
        let i = d.startIndex + offset
        d[i] = UInt8((value >> 24) & 0xFF)
        d[i + 1] = UInt8((value >> 16) & 0xFF)
        d[i + 2] = UInt8((value >> 8) & 0xFF)
        d[i + 3] = UInt8(value & 0xFF)
    }

    private static func writeUInt64BE(_ d: inout Data, offset: Int, value: UInt64) {
        writeUInt32BE(&d, offset: offset, value: UInt32((value >> 32) & 0xFFFF_FFFF))
        writeUInt32BE(&d, offset: offset + 4, value: UInt32(value & 0xFFFF_FFFF))
    }
}
