import Foundation
import AVFoundation
import AppKit
import Darwin

// MARK: - Lock-Free Progress & Byte Telemetry Tracker

private final class TransferProgressTracker: @unchecked Sendable {
    private var lock = os_unfair_lock_s()
    private var totalExpectedBytes: Int64
    private var completedBytes: Int64
    private var windowBytes: Int64 = 0
    private var lastReportTime: CFAbsoluteTime = CFAbsoluteTimeGetCurrent()
    private var smoothedSpeedBps: Double = 0
    private let onUpdate: @Sendable (Double, Double, Int64, Int64) -> Void

    init(
        totalExpectedBytes: Int64,
        initialCompletedBytes: Int64 = 0,
        onUpdate: @escaping @Sendable (Double, Double, Int64, Int64) -> Void
    ) {
        self.totalExpectedBytes = max(1, totalExpectedBytes)
        self.completedBytes = max(0, initialCompletedBytes)
        self.onUpdate = onUpdate
    }

    func addCompletedBaseline(_ bytes: Int64) {
        var fraction: Double = 0
        var speed: Double = 0
        var comp: Int64 = 0
        var tot: Int64 = 0

        os_unfair_lock_lock(&lock)
        completedBytes += bytes
        comp = min(totalExpectedBytes, completedBytes)
        tot = totalExpectedBytes
        fraction = min(1.0, Double(comp) / Double(tot))
        speed = smoothedSpeedBps
        os_unfair_lock_unlock(&lock)

        onUpdate(fraction, speed, comp, tot)
    }

    func rollbackFailedAttempt(_ bytes: Int64) {
        guard bytes > 0 else { return }
        os_unfair_lock_lock(&lock)
        completedBytes = max(0, completedBytes - bytes)
        os_unfair_lock_unlock(&lock)
    }

    func recordChunk(_ count: Int64) {
        var shouldEmit = false
        var fraction: Double = 0
        var speed: Double = 0
        var comp: Int64 = 0
        var tot: Int64 = 0

        os_unfair_lock_lock(&lock)
        completedBytes += count
        windowBytes += count
        let now = CFAbsoluteTimeGetCurrent()
        let elapsed = now - lastReportTime
        if elapsed >= 0.10 {
            let instantSpeed = Double(windowBytes) / elapsed
            smoothedSpeedBps = smoothedSpeedBps == 0 ? instantSpeed : (smoothedSpeedBps * 0.35 + instantSpeed * 0.65)
            lastReportTime = now
            windowBytes = 0
            comp = min(totalExpectedBytes, completedBytes)
            tot = totalExpectedBytes
            fraction = min(1.0, Double(comp) / Double(tot))
            speed = smoothedSpeedBps
            shouldEmit = true
        }
        os_unfair_lock_unlock(&lock)

        if shouldEmit {
            onUpdate(fraction, speed, comp, tot)
        }
    }
}

// MARK: - Dynamic CDN Mirror Health Scorer

private final class CDNHealthTracker: @unchecked Sendable {
    private var lock = os_unfair_lock_s()
    private var hostPenalties: [String: Int] = [:]

    func recordFailure(for url: URL) {
        guard let host = url.host?.lowercased(), !host.isEmpty else { return }
        os_unfair_lock_lock(&lock)
        hostPenalties[host] = min(24, (hostPenalties[host] ?? 0) + 3)
        os_unfair_lock_unlock(&lock)
    }

    func recordSuccess(for url: URL) {
        guard let host = url.host?.lowercased(), !host.isEmpty else { return }
        os_unfair_lock_lock(&lock)
        if let cur = hostPenalties[host], cur > 0 {
            hostPenalties[host] = cur - 1
        }
        os_unfair_lock_unlock(&lock)
    }

    func penalty(for url: URL) -> Int {
        guard let host = url.host?.lowercased(), !host.isEmpty else { return 0 }
        os_unfair_lock_lock(&lock)
        defer { os_unfair_lock_unlock(&lock) }
        return hostPenalties[host] ?? 0
    }
}

// MARK: - Transfer Errors

private struct HTTPStatusError: LocalizedError {
    let statusCode: Int
    var errorDescription: String? {
        "服务器返回 HTTP \(statusCode)"
    }
}

private struct SegmentTransferError: Error {
    let underlying: Error
    let bytesWritten: Int64
}

// MARK: - High-Throughput URLSession Delegate for POSIX pwrite with Range & Length Integrity

private final class RangeSessionDispatcher: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    private struct TaskHandler {
        let fd: Int32
        var currentOffset: off_t
        let expectedLength: Int64?
        let requirePartialContent: Bool
        var bytesWritten: Int64 = 0
        let onBytes: @Sendable (Int64) -> Void
        let continuation: CheckedContinuation<Int64, Error>
        var validStatus: Bool = false
        var httpStatus: Int = 0
        var overflowed: Bool = false
    }

    private var lock = os_unfair_lock_s()
    private var handlers: [Int: TaskHandler] = [:]

    func register(
        task: URLSessionDataTask,
        fd: Int32,
        startOffset: off_t,
        expectedLength: Int64?,
        requirePartialContent: Bool,
        onBytes: @escaping @Sendable (Int64) -> Void,
        continuation: CheckedContinuation<Int64, Error>
    ) {
        os_unfair_lock_lock(&lock)
        handlers[task.taskIdentifier] = TaskHandler(
            fd: fd,
            currentOffset: startOffset,
            expectedLength: expectedLength,
            requirePartialContent: requirePartialContent,
            onBytes: onBytes,
            continuation: continuation
        )
        os_unfair_lock_unlock(&lock)
    }

    func cancelAndFail(taskIdentifier: Int) {
        os_unfair_lock_lock(&lock)
        let removed = handlers.removeValue(forKey: taskIdentifier)
        os_unfair_lock_unlock(&lock)
        removed?.continuation.resume(throwing: CancellationError())
    }

    func urlSession(
        _ session: URLSession,
        dataTask: URLSessionDataTask,
        didReceive response: URLResponse,
        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void
    ) {
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        let contentLen = response.expectedContentLength

        os_unfair_lock_lock(&lock)
        var isValid = false
        if var handler = handlers[dataTask.taskIdentifier] {
            let statusOK = handler.requirePartialContent ? (status == 206) : (200...299).contains(status)
            let lengthOK: Bool
            if let expected = handler.expectedLength, contentLen > 0 {
                lengthOK = (contentLen == expected)
            } else {
                lengthOK = true
            }
            isValid = statusOK && lengthOK
            handler.httpStatus = status
            handler.validStatus = isValid
            handlers[dataTask.taskIdentifier] = handler
        }
        os_unfair_lock_unlock(&lock)

        completionHandler(isValid ? .allow : .cancel)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let id = dataTask.taskIdentifier
        let count = Int64(data.count)
        guard count > 0 else { return }

        os_unfair_lock_lock(&lock)
        guard var handler = handlers[id], handler.validStatus else {
            os_unfair_lock_unlock(&lock)
            return
        }
        if let expected = handler.expectedLength, handler.bytesWritten + count > expected {
            handler.overflowed = true
            handler.validStatus = false
            handlers[id] = handler
            os_unfair_lock_unlock(&lock)
            dataTask.cancel()
            return
        }
        let writeOffset = handler.currentOffset
        handler.currentOffset += off_t(count)
        handler.bytesWritten += count
        handlers[id] = handler
        let fd = handler.fd
        let onBytes = handler.onBytes
        os_unfair_lock_unlock(&lock)

        var writeFailed = false
        data.withUnsafeBytes { rawBuffer in
            guard let base = rawBuffer.baseAddress else { return }
            var remaining = rawBuffer.count
            var writtenTotal = 0
            while remaining > 0 {
                let n = Darwin.pwrite(fd, base.advanced(by: writtenTotal), remaining, writeOffset + off_t(writtenTotal))
                if n <= 0 {
                    writeFailed = true
                    break
                }
                writtenTotal += n
                remaining -= n
            }
        }

        if writeFailed {
            os_unfair_lock_lock(&lock)
            handlers[id]?.validStatus = false
            os_unfair_lock_unlock(&lock)
            dataTask.cancel()
            return
        }

        onBytes(count)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        let id = task.taskIdentifier
        os_unfair_lock_lock(&lock)
        guard let handler = handlers.removeValue(forKey: id) else {
            os_unfair_lock_unlock(&lock)
            return
        }
        os_unfair_lock_unlock(&lock)

        if !handler.validStatus {
            let reason: Error = handler.httpStatus > 0 && !(200...299).contains(handler.httpStatus)
                ? HTTPStatusError(statusCode: handler.httpStatus)
                : URLError(.badServerResponse)
            handler.continuation.resume(throwing: SegmentTransferError(underlying: reason, bytesWritten: handler.bytesWritten))
        } else if let error {
            handler.continuation.resume(throwing: SegmentTransferError(underlying: error, bytesWritten: handler.bytesWritten))
        } else if let expected = handler.expectedLength, handler.bytesWritten != expected {
            handler.continuation.resume(throwing: SegmentTransferError(underlying: URLError(.networkConnectionLost), bytesWritten: handler.bytesWritten))
        } else {
            handler.continuation.resume(returning: handler.bytesWritten)
        }
    }
}

// MARK: - DownloadManager

@MainActor
final class DownloadManager: ObservableObject {
    static let shared = DownloadManager()

    private let maxConcurrentTasks = 3

    @Published var tasks: [DownloadTaskItem] = []
    @Published var downloadDirectory: URL
    @Published private(set) var totalSpeedBps: Double = 0
    @Published private(set) var activeCount: Int = 0
    @Published private(set) var pausedCount: Int = 0

    private var lastAggregatePublishTime: CFAbsoluteTime = 0

    private nonisolated let dispatcher: RangeSessionDispatcher
    private nonisolated let highSpeedSession: URLSession
    private nonisolated let cdnHealth = CDNHealthTracker()

    private init() {
        let disp = RangeSessionDispatcher()
        self.dispatcher = disp

        let config = URLSessionConfiguration.ephemeral
        config.httpMaximumConnectionsPerHost = 32
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.waitsForConnectivity = false
        config.httpShouldUsePipelining = true
        config.timeoutIntervalForRequest = 18
        config.timeoutIntervalForResource = 3600
        self.highSpeedSession = URLSession(configuration: config, delegate: disp, delegateQueue: nil)

        if let savedPath = UserDefaults.standard.string(forKey: "Bssist.downloadDirectory"),
           FileManager.default.fileExists(atPath: savedPath) {
            self.downloadDirectory = URL(fileURLWithPath: savedPath)
        } else {
            self.downloadDirectory = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
                ?? URL(fileURLWithPath: NSHomeDirectory())
        }
    }

    func selectDownloadDirectory() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.canCreateDirectories = true
        panel.prompt = "选择目录"
        panel.message = "请选择下载文件保存位置"
        panel.directoryURL = downloadDirectory
        if panel.runModal() == .OK, let url = panel.url {
            downloadDirectory = url
            UserDefaults.standard.set(url.path, forKey: "Bssist.downloadDirectory")
        }
    }

    func enqueue(info: BiliVideoInfo, page: BiliPage, quality: BiliQualityOption) {
        let pageTitle: String? = info.pages.count > 1 ? "第\(page.page)集 \(page.part)" : nil
        let item = DownloadTaskItem(
            bvid: page.bvid ?? info.bvid,
            cid: page.cid,
            epId: page.epId,
            title: info.title,
            pageTitle: pageTitle,
            coverURL: info.coverURL,
            quality: quality,
            destinationDirectory: downloadDirectory,
            platform: info.platform
        )
        tasks.insert(item, at: 0)
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func pause(_ item: DownloadTaskItem) {
        guard item.status.isRunning || item.status == .queued else { return }
        let progress = item.status == .queued ? item.savedProgress : item.status.currentProgress
        let counts = item.status == .queued
            ? (completed: item.savedCompletedBytes, total: item.savedTotalBytes)
            : item.status.byteCounts
        item.savedProgress = progress
        item.savedCompletedBytes = counts.completed
        item.savedTotalBytes = counts.total
        item.activeTask?.cancel()
        item.activeTask = nil
        item.status = .paused(progress: progress, completedBytes: counts.completed, totalBytes: counts.total)
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func resume(_ item: DownloadTaskItem) {
        guard case .paused(let progress, let comp, let tot) = item.status else { return }
        item.savedProgress = progress
        item.savedCompletedBytes = comp
        item.savedTotalBytes = tot
        item.status = .queued
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func togglePauseResume(_ item: DownloadTaskItem) {
        if item.status.isPaused {
            resume(item)
        } else if item.status.isRunning || item.status == .queued {
            pause(item)
        }
    }

    func pauseAll() {
        for item in tasks where item.status.isRunning || item.status == .queued {
            let progress = item.status == .queued ? item.savedProgress : item.status.currentProgress
            let counts = item.status == .queued
                ? (completed: item.savedCompletedBytes, total: item.savedTotalBytes)
                : item.status.byteCounts
            item.savedProgress = progress
            item.savedCompletedBytes = counts.completed
            item.savedTotalBytes = counts.total
            item.activeTask?.cancel()
            item.activeTask = nil
            item.status = .paused(progress: progress, completedBytes: counts.completed, totalBytes: counts.total)
        }
        refreshAggregateMetrics()
    }

    func resumeAll() {
        for item in tasks {
            if case .paused(let progress, let comp, let tot) = item.status {
                item.savedProgress = progress
                item.savedCompletedBytes = comp
                item.savedTotalBytes = tot
                item.status = .queued
            }
        }
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func retry(_ item: DownloadTaskItem) {
        item.activeTask?.cancel()
        item.activeTask = nil
        // Keep existing temp directory & valid segment checkpoints intact so transient network failures resume cleanly
        if !FileManager.default.fileExists(atPath: item.tempDirectoryURL.path) {
            item.checkpointStore.reset()
            item.savedProgress = 0
            item.savedCompletedBytes = 0
            item.savedTotalBytes = 0
        }
        item.status = .queued
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func remove(_ item: DownloadTaskItem) {
        item.activeTask?.cancel()
        item.activeTask = nil
        try? FileManager.default.removeItem(at: item.tempDirectoryURL)
        tasks.removeAll { $0.id == item.id }
        scheduleQueuedTasks()
        refreshAggregateMetrics()
    }

    func clearCompleted() {
        tasks.removeAll {
            if case .completed = $0.status { return true }
            return false
        }
        refreshAggregateMetrics()
    }

    private func scheduleQueuedTasks() {
        var runningCount = tasks.reduce(0) { $0 + ($1.activeTask != nil ? 1 : 0) }
        while runningCount < maxConcurrentTasks {
            // Drain oldest enqueued task first (tasks are inserted at index 0)
            guard let next = tasks.last(where: { $0.status == .queued && $0.activeTask == nil }) else {
                break
            }
            next.status = .downloading(
                progress: next.savedProgress,
                speedBps: 0,
                completedBytes: next.savedCompletedBytes,
                totalBytes: next.savedTotalBytes
            )
            launchTask(next)
            runningCount += 1
        }
    }

    private func launchTask(_ item: DownloadTaskItem) {
        item.activeTask = Task { [weak self] in
            guard let self else { return }
            do {
                let outputURL = try await self.performDownloadWithAutoRefresh(for: item)
                if !Task.isCancelled {
                    if let attrs = try? FileManager.default.attributesOfItem(atPath: outputURL.path),
                       let sz = (attrs[.size] as? NSNumber)?.int64Value {
                        item.completedFileSizeBytes = sz
                    }
                    try? FileManager.default.removeItem(at: item.tempDirectoryURL)
                    item.activeTask = nil
                    item.status = .completed(outputURL)
                    self.scheduleQueuedTasks()
                    self.refreshAggregateMetrics()
                }
            } catch is CancellationError {
                // Keep temp directory intact when paused so resume continues from checkpoints
                item.activeTask = nil
                self.scheduleQueuedTasks()
                self.refreshAggregateMetrics()
            } catch {
                if !Task.isCancelled {
                    item.activeTask = nil
                    item.status = .failed(error.localizedDescription)
                    self.scheduleQueuedTasks()
                    self.refreshAggregateMetrics()
                }
            }
        }
    }

    private func refreshAggregateMetrics(throttled: Bool = false) {
        let now = CFAbsoluteTimeGetCurrent()
        if throttled && (now - lastAggregatePublishTime) < 0.15 {
            return
        }
        lastAggregatePublishTime = now

        var speed: Double = 0
        var active = 0
        var paused = 0
        for item in tasks {
            switch item.status {
            case .downloading(_, let s, _, _):
                speed += s
                active += 1
            case .muxing, .queued:
                active += 1
            case .paused:
                paused += 1
            case .completed, .failed:
                break
            }
        }

        if abs(totalSpeedBps - speed) > 50 || (speed == 0 && totalSpeedBps != 0) {
            totalSpeedBps = speed
        }
        if activeCount != active {
            activeCount = active
        }
        if pausedCount != paused {
            pausedCount = paused
        }
    }

    private func makeProgressTracker(for item: DownloadTaskItem, totalBytes: Int64) -> TransferProgressTracker {
        TransferProgressTracker(totalExpectedBytes: totalBytes) { [weak self] progress, speed, comp, tot in
            Task { @MainActor in
                guard let self, !item.status.isPaused else { return }
                item.savedProgress = progress
                item.savedCompletedBytes = comp
                item.savedTotalBytes = tot
                item.status = .downloading(progress: progress, speedBps: speed, completedBytes: comp, totalBytes: tot)
                self.refreshAggregateMetrics(throttled: true)
            }
        }
    }

    private func performDownloadWithAutoRefresh(for item: DownloadTaskItem) async throws -> URL {
        do {
            return try await performDownload(for: item)
        } catch let httpErr as HTTPStatusError where httpErr.statusCode == 403 || httpErr.statusCode == 410 {
            // Stream signature expired after long pause: refresh stream URLs once while keeping valid segment checkpoints
            if try await refreshExpiredStreamURLs(for: item) {
                return try await performDownload(for: item)
            }
            throw httpErr
        }
    }

    private func refreshExpiredStreamURLs(for item: DownloadTaskItem) async throws -> Bool {
        let currentQuality = item.quality
        if item.platform == .youtube {
            let (_, opts) = try await YouTubeAPIService.shared.resolveVideoAndQualities(from: item.bvid)
            if let matched = opts.first(where: { $0.id == currentQuality.id })
                ?? opts.first(where: { $0.isAudioOnly == currentQuality.isAudioOnly && $0.qn == currentQuality.qn }) {
                item.quality = matched
                return true
            }
            return false
        } else {
            let sessdata = UserDefaults.standard.string(forKey: "Bssist.sessdata")
            let opts = try await BiliAPIService.shared.fetchQualityOptions(
                bvid: item.bvid,
                cid: item.cid,
                sessdata: sessdata,
                epId: item.epId
            )
            if let matched = opts.first(where: { !$0.requiresAuth && $0.id == currentQuality.id })
                ?? opts.first(where: { !$0.requiresAuth && $0.isAudioOnly == currentQuality.isAudioOnly && $0.qn == currentQuality.qn }) {
                item.quality = matched
                return true
            }
            return false
        }
    }

    private func performDownload(for item: DownloadTaskItem) async throws -> URL {
        let fm = FileManager.default
        let tempDir = item.tempDirectoryURL
        try fm.createDirectory(at: tempDir, withIntermediateDirectories: true)

        let safeBaseName = sanitizeFileName(item.displayTitle)
        let ext = item.quality.isAudioOnly ? "m4a" : "mp4"
        let finalURL = uniqueOutputURL(directory: item.destinationDirectory, baseName: safeBaseName, ext: ext)
        let bvid = item.bvid
        let checkpoints = item.checkpointStore

        // Case 1: Audio-only
        if item.quality.isAudioOnly, let audioStream = item.quality.audioStream {
            let tempAudio = tempDir.appendingPathComponent("audio.m4a")
            let urls = prioritizeCDNs([audioStream.baseURL] + audioStream.backupURLs)
            let totalSize = try await resolveStreamLength(
                key: "audio",
                tempFileURL: tempAudio,
                preknownLength: audioStream.contentLength,
                urls: urls,
                bvid: bvid,
                userAgent: audioStream.customUserAgent,
                referer: audioStream.customReferer,
                checkpoints: checkpoints
            )
            let tracker = makeProgressTracker(for: item, totalBytes: totalSize)
            try await downloadParallel(
                fileKey: "audio",
                urls: urls,
                bvid: bvid,
                userAgent: audioStream.customUserAgent,
                referer: audioStream.customReferer,
                totalBytes: totalSize,
                to: tempAudio,
                checkpoints: checkpoints,
                tracker: tracker
            )
            try fm.moveItem(at: tempAudio, to: finalURL)
            return finalURL
        }

        // Case 2: Direct MP4 (durl fallback)
        if let directURL = item.quality.directMP4URL {
            let tempVideo = tempDir.appendingPathComponent("direct.mp4")
            let urls = [directURL]
            let isYT = item.platform == .youtube
            let ref = isYT ? "https://www.youtube.com/" : nil
            let totalSize = try await resolveStreamLength(
                key: "direct",
                tempFileURL: tempVideo,
                preknownLength: nil,
                urls: urls,
                bvid: bvid,
                userAgent: nil,
                referer: ref,
                checkpoints: checkpoints
            )
            let tracker = makeProgressTracker(for: item, totalBytes: totalSize)
            try await downloadParallel(
                fileKey: "direct",
                urls: urls,
                bvid: bvid,
                userAgent: nil,
                referer: ref,
                totalBytes: totalSize,
                to: tempVideo,
                checkpoints: checkpoints,
                tracker: tracker
            )
            try fm.moveItem(at: tempVideo, to: finalURL)
            return finalURL
        }

        // Case 3: DASH Video + Audio downloaded SIMULTANEOUSLY via multi-connection Range striping
        guard let videoStream = item.quality.videoStream else {
            throw BiliError.streamUnavailable("缺少视频流")
        }

        let tempVideo = tempDir.appendingPathComponent("video.mp4")
        let videoURLs = prioritizeCDNs([videoStream.baseURL] + videoStream.backupURLs)
        let isAV1 = videoStream.codecid == 13 || videoStream.codecs.lowercased().hasPrefix("av01")

        if let audioStream = item.quality.audioStream {
            let tempAudio = tempDir.appendingPathComponent("audio.m4a")
            let audioURLs = prioritizeCDNs([audioStream.baseURL] + audioStream.backupURLs)

            async let vLength = resolveStreamLength(
                key: "video",
                tempFileURL: tempVideo,
                preknownLength: videoStream.contentLength,
                urls: videoURLs,
                bvid: bvid,
                userAgent: videoStream.customUserAgent,
                referer: videoStream.customReferer,
                checkpoints: checkpoints
            )
            async let aLength = resolveStreamLength(
                key: "audio",
                tempFileURL: tempAudio,
                preknownLength: audioStream.contentLength,
                urls: audioURLs,
                bvid: bvid,
                userAgent: audioStream.customUserAgent,
                referer: audioStream.customReferer,
                checkpoints: checkpoints
            )
            let (videoBytes, audioBytes) = try await (vLength, aLength)

            let tracker = makeProgressTracker(for: item, totalBytes: videoBytes + audioBytes)

            try await withThrowingTaskGroup(of: Void.self) { group in
                group.addTask {
                    try await self.downloadParallel(
                        fileKey: "video",
                        urls: videoURLs,
                        bvid: bvid,
                        userAgent: videoStream.customUserAgent,
                        referer: videoStream.customReferer,
                        totalBytes: videoBytes,
                        to: tempVideo,
                        checkpoints: checkpoints,
                        tracker: tracker
                    )
                }
                group.addTask {
                    try await self.downloadParallel(
                        fileKey: "audio",
                        urls: audioURLs,
                        bvid: bvid,
                        userAgent: audioStream.customUserAgent,
                        referer: audioStream.customReferer,
                        totalBytes: audioBytes,
                        to: tempAudio,
                        checkpoints: checkpoints,
                        tracker: tracker
                    )
                }
                try await group.waitForAll()
            }

            item.status = .muxing
            refreshAggregateMetrics()
            try await muxVideoAndAudio(videoURL: tempVideo, audioURL: tempAudio, outputURL: finalURL, preferNativeBoxMuxer: isAV1)
            return finalURL
        } else {
            let videoBytes = try await resolveStreamLength(
                key: "video",
                tempFileURL: tempVideo,
                preknownLength: videoStream.contentLength,
                urls: videoURLs,
                bvid: bvid,
                userAgent: videoStream.customUserAgent,
                referer: videoStream.customReferer,
                checkpoints: checkpoints
            )
            let tracker = makeProgressTracker(for: item, totalBytes: videoBytes)
            try await downloadParallel(
                fileKey: "video",
                urls: videoURLs,
                bvid: bvid,
                userAgent: videoStream.customUserAgent,
                referer: videoStream.customReferer,
                totalBytes: videoBytes,
                to: tempVideo,
                checkpoints: checkpoints,
                tracker: tracker
            )
            try fm.moveItem(at: tempVideo, to: finalURL)
            return finalURL
        }
    }

    // MARK: - CDN Prioritization & Adaptive Parallel Range Engine

    private nonisolated func prioritizeCDNs(_ urls: [URL]) -> [URL] {
        urls.sorted { lhs, rhs in
            let lScore = cdnScore(for: lhs) + cdnHealth.penalty(for: lhs)
            let rScore = cdnScore(for: rhs) + cdnHealth.penalty(for: rhs)
            return lScore < rScore
        }
    }

    private nonisolated func cdnScore(for url: URL) -> Int {
        let host = (url.host ?? "").lowercased()
        if host.hasPrefix("upos-") || host.contains("googlevideo.com") { return 0 }
        if host.contains("mcdn.bilivideo") || host.contains("szbdyd.com") { return 3 }
        return 1
    }

    private nonisolated func resolveStreamLength(
        key: String,
        tempFileURL: URL,
        preknownLength: Int64?,
        urls: [URL],
        bvid: String,
        userAgent: String?,
        referer: String?,
        checkpoints: SegmentCheckpointStore
    ) async throws -> Int64 {
        let resolvedLength: Int64
        if let preknownLength, preknownLength > 0 {
            resolvedLength = preknownLength
        } else {
            resolvedLength = try await probeStreamLength(urls: urls, bvid: bvid, userAgent: userAgent, referer: referer)
        }

        if let cached = checkpoints.knownTotalBytes(for: key), cached > 0 {
            let existingFileSize = (try? FileManager.default.attributesOfItem(atPath: tempFileURL.path)[.size] as? NSNumber)?.int64Value ?? 0
            if cached != resolvedLength || (checkpoints.hasCompletedSegments(for: key) && existingFileSize != cached) {
                checkpoints.resetFile(key)
            }
        }

        checkpoints.setKnownTotalBytes(resolvedLength, for: key)
        return resolvedLength
    }

    private nonisolated func probeStreamLength(
        urls: [URL],
        bvid: String,
        userAgent: String?,
        referer: String?
    ) async throws -> Int64 {
        var lastError: Error = URLError(.badServerResponse)
        for url in prioritizeCDNs(urls) {
            do {
                var request = URLRequest(url: url)
                request.httpMethod = "GET"
                let effectiveReferer = referer ?? "https://www.bilibili.com/video/\(bvid)"
                request.setValue(effectiveReferer, forHTTPHeaderField: "Referer")
                if let origin = URL(string: effectiveReferer), let scheme = origin.scheme, let host = origin.host {
                    request.setValue("\(scheme)://\(host)", forHTTPHeaderField: "Origin")
                }
                request.setValue(userAgent ?? BiliAPIService.userAgent, forHTTPHeaderField: "User-Agent")
                request.setValue("bytes=0-0", forHTTPHeaderField: "Range")

                let (_, response) = try await highSpeedSession.data(for: request)
                guard let http = response as? HTTPURLResponse else { continue }
                guard (200...299).contains(http.statusCode) else {
                    cdnHealth.recordFailure(for: url)
                    lastError = HTTPStatusError(statusCode: http.statusCode)
                    continue
                }

                cdnHealth.recordSuccess(for: url)

                if let contentRange = http.value(forHTTPHeaderField: "Content-Range"),
                   let slashIdx = contentRange.lastIndex(of: "/"),
                   let total = Int64(contentRange[contentRange.index(after: slashIdx)...].trimmingCharacters(in: .whitespaces)),
                   total > 0 {
                    return total
                }

                if response.expectedContentLength > 1 {
                    return response.expectedContentLength
                }
            } catch {
                cdnHealth.recordFailure(for: url)
                lastError = error
            }
        }
        throw lastError
    }

    /// Adaptive segment sizing & concurrency based on total stream size
    private nonisolated func adaptiveSegmentConfig(for totalBytes: Int64) -> (segmentSize: Int64, maxConcurrency: Int) {
        if totalBytes < 16 * 1024 * 1024 {
            return (1 * 1024 * 1024, 10)
        } else if totalBytes < 256 * 1024 * 1024 {
            return (2 * 1024 * 1024, 12)
        } else {
            return (4 * 1024 * 1024, 16)
        }
    }

    private nonisolated func downloadParallel(
        fileKey: String,
        urls: [URL],
        bvid: String,
        userAgent: String?,
        referer: String?,
        totalBytes: Int64,
        to destination: URL,
        checkpoints: SegmentCheckpointStore,
        tracker: TransferProgressTracker
    ) async throws {
        let fm = FileManager.default
        if !fm.fileExists(atPath: destination.path) {
            fm.createFile(atPath: destination.path, contents: nil)
        }
        let fd = Darwin.open(destination.path, O_RDWR | O_CREAT, S_IRUSR | S_IWUSR | S_IRGRP | S_IROTH)
        guard fd >= 0 else {
            throw CocoaError(.fileWriteUnknown)
        }
        defer { Darwin.close(fd) }

        if totalBytes > 0 {
            var st = stat()
            if fstat(fd, &st) == 0, st.st_size != off_t(totalBytes) {
                _ = Darwin.ftruncate(fd, off_t(totalBytes))
            }
        }

        let (segmentSize, targetConcurrency) = adaptiveSegmentConfig(for: totalBytes)
        var pendingSegments: [(index: Int, start: Int64, end: Int64)] = []
        var alreadyCompletedBytes: Int64 = 0
        var offset: Int64 = 0
        var idx = 0

        while offset < totalBytes {
            let end = min(totalBytes - 1, offset + segmentSize - 1)
            let segLen = end - offset + 1
            if checkpoints.isSegmentCompleted(idx, for: fileKey) {
                alreadyCompletedBytes += segLen
            } else {
                pendingSegments.append((idx, offset, end))
            }
            offset = end + 1
            idx += 1
        }

        if alreadyCompletedBytes > 0 {
            tracker.addCompletedBaseline(alreadyCompletedBytes)
        }

        if pendingSegments.isEmpty {
            if totalBytes <= 0 {
                try await downloadSegment(
                    urls: urls,
                    preferredIndex: 0,
                    bvid: bvid,
                    userAgent: userAgent,
                    referer: referer,
                    fd: fd,
                    range: nil,
                    tracker: tracker
                )
            }
            return
        }

        let maxConcurrency = min(targetConcurrency, pendingSegments.count)

        try await withThrowingTaskGroup(of: Void.self) { group in
            var nextIdx = 0

            for _ in 0..<maxConcurrency {
                let seg = pendingSegments[nextIdx]
                nextIdx += 1
                group.addTask {
                    try await self.downloadSegment(
                        urls: urls,
                        preferredIndex: seg.index,
                        bvid: bvid,
                        userAgent: userAgent,
                        referer: referer,
                        fd: fd,
                        range: (seg.start, seg.end),
                        tracker: tracker
                    )
                    checkpoints.markSegmentCompleted(seg.index, for: fileKey)
                }
            }

            while try await group.next() != nil {
                if nextIdx < pendingSegments.count {
                    let seg = pendingSegments[nextIdx]
                    nextIdx += 1
                    group.addTask {
                        try await self.downloadSegment(
                            urls: urls,
                            preferredIndex: seg.index,
                            bvid: bvid,
                            userAgent: userAgent,
                            referer: referer,
                            fd: fd,
                            range: (seg.start, seg.end),
                            tracker: tracker
                        )
                        checkpoints.markSegmentCompleted(seg.index, for: fileKey)
                    }
                }
            }
        }
    }

    private nonisolated func downloadSegment(
        urls: [URL],
        preferredIndex: Int,
        bvid: String,
        userAgent: String?,
        referer: String?,
        fd: Int32,
        range: (start: Int64, end: Int64)?,
        tracker: TransferProgressTracker
    ) async throws {
        var lastError: Error = URLError(.badServerResponse)
        let ordered = prioritizeCDNs(urls)
        let count = max(1, ordered.count)
        let maxAttempts = max(3, count * 2)

        for attempt in 0..<maxAttempts {
            try Task.checkCancellation()
            // First try healthy primary/preferred mirror, then rotate across all mirrors ordered by live health
            let idx = attempt == 0 ? (preferredIndex % min(count, 2)) : ((preferredIndex + attempt) % count)
            let url = ordered[idx]

            do {
                _ = try await performRangeRequest(
                    url: url,
                    bvid: bvid,
                    userAgent: userAgent,
                    referer: referer,
                    fd: fd,
                    range: range
                ) { chunkBytes in
                    tracker.recordChunk(chunkBytes)
                }
                cdnHealth.recordSuccess(for: url)
                return
            } catch is CancellationError {
                throw CancellationError()
            } catch let segError as SegmentTransferError {
                cdnHealth.recordFailure(for: url)
                if segError.bytesWritten > 0 {
                    tracker.rollbackFailedAttempt(segError.bytesWritten)
                }
                lastError = segError.underlying
            } catch {
                cdnHealth.recordFailure(for: url)
                lastError = error
            }

            if attempt + 1 < maxAttempts {
                try? await Task.sleep(nanoseconds: UInt64(min(800, 120 * (attempt + 1))) * 1_000_000)
            }
        }
        throw lastError
    }

    private nonisolated func performRangeRequest(
        url: URL,
        bvid: String,
        userAgent: String?,
        referer: String?,
        fd: Int32,
        range: (start: Int64, end: Int64)?,
        onBytes: @escaping @Sendable (Int64) -> Void
    ) async throws -> Int64 {
        var targetURL = url
        let isYouTubeCDN = (url.host?.lowercased().contains("googlevideo.com") == true)

        // Fast-path for YouTube googlevideo.com CDN: append &range=start-end query param to bypass leaky-bucket throttling
        if let range,
           isYouTubeCDN,
           var comps = URLComponents(url: url, resolvingAgainstBaseURL: false) {
            var items = comps.queryItems ?? []
            items.removeAll { $0.name == "range" }
            items.append(URLQueryItem(name: "range", value: "\(range.start)-\(range.end)"))
            comps.queryItems = items
            if let updated = comps.url {
                targetURL = updated
            }
        }

        var request = URLRequest(url: targetURL)
        let effectiveReferer = referer ?? "https://www.bilibili.com/video/\(bvid)"
        request.setValue(effectiveReferer, forHTTPHeaderField: "Referer")
        if let origin = URL(string: effectiveReferer), let scheme = origin.scheme, let host = origin.host {
            request.setValue("\(scheme)://\(host)", forHTTPHeaderField: "Origin")
        }
        request.setValue(userAgent ?? BiliAPIService.userAgent, forHTTPHeaderField: "User-Agent")
        if let range, !isYouTubeCDN {
            request.setValue("bytes=\(range.start)-\(range.end)", forHTTPHeaderField: "Range")
        }

        let startOffset = off_t(range?.start ?? 0)
        let expectedLength: Int64? = range.map { $0.end - $0.start + 1 }
        // Standard HTTP Range requests at non-zero offset MUST return 206 Partial Content; YouTube &range= query returns 200 OK with exact slice length
        let requirePartialContent = (range != nil && (range?.start ?? 0) > 0 && !isYouTubeCDN)

        let task = highSpeedSession.dataTask(with: request)
        let taskID = task.taskIdentifier

        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Int64, Error>) in
                dispatcher.register(
                    task: task,
                    fd: fd,
                    startOffset: startOffset,
                    expectedLength: expectedLength,
                    requirePartialContent: requirePartialContent,
                    onBytes: onBytes,
                    continuation: continuation
                )
                task.resume()
            }
        } onCancel: {
            task.cancel()
            dispatcher.cancelAndFail(taskIdentifier: taskID)
        }
    }

    // MARK: - Lossless Multi-Engine Muxer (AVFoundation + Native Pure-Swift fMP4 Box Muxer + Optional FFmpeg)

    private nonisolated func muxVideoAndAudio(
        videoURL: URL,
        audioURL: URL,
        outputURL: URL,
        preferNativeBoxMuxer: Bool
    ) async throws {
        if preferNativeBoxMuxer {
            do {
                try await Task.detached(priority: .userInitiated) {
                    try Mp4BoxMuxer.muxFragmentedMP4(videoURL: videoURL, audioURL: audioURL, outputURL: outputURL)
                }.value
                return
            } catch {
                // Fallback to AVFoundation / FFmpeg below
            }
        }

        do {
            try await muxWithAVFoundation(videoURL: videoURL, audioURL: audioURL, outputURL: outputURL)
        } catch {
            do {
                try await Task.detached(priority: .userInitiated) {
                    try Mp4BoxMuxer.muxFragmentedMP4(videoURL: videoURL, audioURL: audioURL, outputURL: outputURL)
                }.value
            } catch let boxError {
                if let ffmpegPath = ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg"].first(where: { FileManager.default.isExecutableFile(atPath: $0) }) {
                    try await muxWithFFmpeg(ffmpegPath: ffmpegPath, videoURL: videoURL, audioURL: audioURL, outputURL: outputURL)
                } else {
                    throw boxError
                }
            }
        }
    }

    private nonisolated func muxWithAVFoundation(videoURL: URL, audioURL: URL, outputURL: URL) async throws {
        patchHEVCTagIfNeeded(at: videoURL)

        let composition = AVMutableComposition()
        let videoAsset = AVURLAsset(url: videoURL)
        let audioAsset = AVURLAsset(url: audioURL)

        guard let videoTracks = try? await videoAsset.loadTracks(withMediaType: .video),
              let sourceVideoTrack = videoTracks.first,
              let compVideoTrack = composition.addMutableTrack(withMediaType: .video, preferredTrackID: kCMPersistentTrackID_Invalid) else {
            throw BiliError.streamUnavailable("视频轨道无效")
        }

        let videoDuration = try await videoAsset.load(.duration)
        try compVideoTrack.insertTimeRange(CMTimeRange(start: .zero, duration: videoDuration), of: sourceVideoTrack, at: .zero)

        if let sourceAudioTrack = try? await audioAsset.loadTracks(withMediaType: .audio).first,
           let compAudioTrack = composition.addMutableTrack(withMediaType: .audio, preferredTrackID: kCMPersistentTrackID_Invalid) {
            let audioDuration = (try? await audioAsset.load(.duration)) ?? videoDuration
            let muxDuration = CMTimeMinimum(videoDuration, audioDuration)
            try? compAudioTrack.insertTimeRange(CMTimeRange(start: .zero, duration: muxDuration), of: sourceAudioTrack, at: .zero)
        }

        try? FileManager.default.removeItem(at: outputURL)

        guard let exportSession = AVAssetExportSession(asset: composition, presetName: AVAssetExportPresetPassthrough) else {
            throw BiliError.streamUnavailable("无法创建混流会话")
        }

        exportSession.outputURL = outputURL
        exportSession.outputFileType = .mp4
        exportSession.shouldOptimizeForNetworkUse = true

        await exportSession.export()

        if let error = exportSession.error {
            throw error
        }
        guard exportSession.status == .completed else {
            throw BiliError.streamUnavailable("合成失败 (\(exportSession.status.rawValue))")
        }
    }

    private nonisolated func patchHEVCTagIfNeeded(at fileURL: URL) {
        let fd = Darwin.open(fileURL.path, O_RDWR)
        guard fd >= 0 else { return }
        defer { Darwin.close(fd) }

        let headerLimit = 65536
        var buffer = [UInt8](repeating: 0, count: headerLimit)
        let bytesRead = Darwin.pread(fd, &buffer, headerLimit, 0)
        guard bytesRead > 16 else { return }

        let target: [UInt8] = [0x68, 0x65, 0x76, 0x31] // "hev1"
        let replacement: [UInt8] = [0x68, 0x76, 0x63, 0x31] // "hvc1"

        for i in 0..<(bytesRead - 4) {
            if buffer[i] == target[0] &&
               buffer[i + 1] == target[1] &&
               buffer[i + 2] == target[2] &&
               buffer[i + 3] == target[3] {
                _ = Darwin.pwrite(fd, replacement, 4, off_t(i))
            }
        }
    }

    private nonisolated func muxWithFFmpeg(ffmpegPath: String, videoURL: URL, audioURL: URL, outputURL: URL) async throws {
        try await Task.detached(priority: .userInitiated) {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: ffmpegPath)
            process.arguments = [
                "-y",
                "-i", videoURL.path,
                "-i", audioURL.path,
                "-c", "copy",
                "-movflags", "+faststart",
                outputURL.path
            ]
            process.standardOutput = Pipe()
            process.standardError = Pipe()
            try process.run()
            process.waitUntilExit()
            if process.terminationStatus != 0 {
                throw BiliError.streamUnavailable("FFmpeg 混流失败 (\(process.terminationStatus))")
            }
        }.value
    }

    // MARK: - Helpers

    private func sanitizeFileName(_ name: String) -> String {
        let invalid = CharacterSet(charactersIn: "/\\:?%*|\"<>")
        let cleaned = name
            .components(separatedBy: invalid)
            .joined(separator: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return cleaned.isEmpty ? "Bssist_视频" : String(cleaned.prefix(120))
    }

    private func uniqueOutputURL(directory: URL, baseName: String, ext: String) -> URL {
        let fm = FileManager.default
        var candidate = directory.appendingPathComponent("\(baseName).\(ext)")
        var index = 1
        while fm.fileExists(atPath: candidate.path) {
            candidate = directory.appendingPathComponent("\(baseName) (\(index)).\(ext)")
            index += 1
        }
        return candidate
    }
}
