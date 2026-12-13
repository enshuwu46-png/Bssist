import Foundation
import Darwin

enum VideoPlatform: String, Codable, Equatable {
    case bilibili
    case youtube

    var badgeText: String {
        switch self {
        case .bilibili: return "哔哩哔哩"
        case .youtube: return "YouTube"
        }
    }
}

struct BiliPage: Identifiable, Hashable, Codable {
    var id: Int { cid }
    let cid: Int
    let page: Int
    let part: String
    let duration: Int
    var epId: Int? = nil
    var bvid: String? = nil
}

struct BiliVideoInfo: Identifiable, Equatable {
    var id: String { bvid }
    let bvid: String
    let aid: Int
    let title: String
    let coverURL: URL?
    let ownerName: String
    let duration: Int
    let pages: [BiliPage]
    var defaultPageIndex: Int = 0
    var platform: VideoPlatform = .bilibili
}

struct BiliDashStream: Equatable {
    let id: Int
    let baseURL: URL
    let backupURLs: [URL]
    let codecs: String
    let bandwidth: Int
    let codecid: Int
    var contentLength: Int64? = nil
    var customUserAgent: String? = nil
    var customReferer: String? = nil
}

struct BiliQualityOption: Identifiable, Equatable, Hashable {
    let id: String
    let qn: Int
    let label: String
    let videoStream: BiliDashStream?
    let audioStream: BiliDashStream?
    let directMP4URL: URL?
    let isAudioOnly: Bool
    var requiresAuth: Bool = false

    static func == (lhs: BiliQualityOption, rhs: BiliQualityOption) -> Bool {
        lhs.id == rhs.id && lhs.requiresAuth == rhs.requiresAuth
    }

    func hash(into hasher: inout Hasher) {
        hasher.combine(id)
        hasher.combine(requiresAuth)
    }

    var detailTooltip: String {
        if requiresAuth {
            return "\(label) · 点击扫码登录解锁"
        }
        if isAudioOnly, let audio = audioStream {
            let kbps = max(64, audio.bandwidth / 1000)
            return "\(label) · 约 \(kbps) kbps"
        }
        if let video = videoStream {
            let codecName: String
            switch video.codecid {
            case 7: codecName = "H.264 / AVC"
            case 12: codecName = "H.265 / HEVC"
            default: codecName = "AV1 / VP9"
            }
            let mbps = Double(video.bandwidth) / 1_000_000.0
            if mbps >= 0.1 {
                return String(format: "%@ · %@ · %.1f Mbps", label, codecName, mbps)
            }
            return "\(label) · \(codecName)"
        }
        return label
    }
}

enum TaskStatus: Equatable {
    case queued
    case downloading(progress: Double, speedBps: Double, completedBytes: Int64 = 0, totalBytes: Int64 = 0)
    case paused(progress: Double, completedBytes: Int64 = 0, totalBytes: Int64 = 0)
    case muxing
    case completed(URL)
    case failed(String)

    var isRunning: Bool {
        if case .downloading = self { return true }
        if case .muxing = self { return true }
        return false
    }

    var isPaused: Bool {
        if case .paused = self { return true }
        return false
    }

    var currentProgress: Double {
        switch self {
        case .downloading(let p, _, _, _): return p
        case .paused(let p, _, _): return p
        case .muxing, .completed: return 1.0
        default: return 0.0
        }
    }

    var byteCounts: (completed: Int64, total: Int64) {
        switch self {
        case .downloading(_, _, let c, let t): return (c, t)
        case .paused(_, let c, let t): return (c, t)
        default: return (0, 0)
        }
    }
}

final class SegmentCheckpointStore: @unchecked Sendable {
    private var lock = os_unfair_lock_s()
    private var completedSegmentsByFile: [String: Set<Int>] = [:]
    private var knownTotalBytesByFile: [String: Int64] = [:]

    func knownTotalBytes(for key: String) -> Int64? {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        return knownTotalBytesByFile[key]
    }

    func setKnownTotalBytes(_ bytes: Int64, for key: String) {
        os_unfair_lock_lock(&lock)
        knownTotalBytesByFile[key] = bytes
        os_unfair_lock_unlock(&lock)
    }

    func isSegmentCompleted(_ index: Int, for key: String) -> Bool {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        return completedSegmentsByFile[key]?.contains(index) ?? false
    }

    func markSegmentCompleted(_ index: Int, for key: String) {
        os_unfair_lock_lock(&lock)
        completedSegmentsByFile[key, default: []].insert(index)
        os_unfair_lock_unlock(&lock)
    }

    func hasCompletedSegments(for key: String) -> Bool {
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        return !(completedSegmentsByFile[key]?.isEmpty ?? true)
    }

    func resetFile(_ key: String) {
        os_unfair_lock_lock(&lock)
        completedSegmentsByFile.removeValue(forKey: key)
        knownTotalBytesByFile.removeValue(forKey: key)
        os_unfair_lock_unlock(&lock)
    }

    func reset() {
        os_unfair_lock_lock(&lock)
        completedSegmentsByFile.removeAll()
        knownTotalBytesByFile.removeAll()
        os_unfair_lock_unlock(&lock)
    }
}

@MainActor
final class DownloadTaskItem: Identifiable, ObservableObject {
    let id = UUID()
    let bvid: String
    let cid: Int
    let epId: Int?
    let title: String
    let pageTitle: String?
    let coverURL: URL?
    @Published var quality: BiliQualityOption
    let destinationDirectory: URL
    let platform: VideoPlatform
    let checkpointStore = SegmentCheckpointStore()

    @Published var status: TaskStatus = .queued
    @Published var completedFileSizeBytes: Int64 = 0
    var savedProgress: Double = 0
    var savedCompletedBytes: Int64 = 0
    var savedTotalBytes: Int64 = 0
    var activeTask: Task<Void, Never>?

    var tempDirectoryURL: URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("Bssist-\(id.uuidString)", isDirectory: true)
    }

    init(
        bvid: String,
        cid: Int,
        epId: Int? = nil,
        title: String,
        pageTitle: String?,
        coverURL: URL?,
        quality: BiliQualityOption,
        destinationDirectory: URL,
        platform: VideoPlatform = .bilibili
    ) {
        self.bvid = bvid
        self.cid = cid
        self.epId = epId
        self.title = title
        self.pageTitle = pageTitle
        self.coverURL = coverURL
        self.quality = quality
        self.destinationDirectory = destinationDirectory
        self.platform = platform
    }

    var displayTitle: String {
        if let pageTitle, !pageTitle.isEmpty, pageTitle != title {
            return "\(title) · \(pageTitle)"
        }
        return title
    }
}
