import Foundation

final class YouTubeAPIService {
    static let shared = YouTubeAPIService()

    private struct InnerTubeClientProfile {
        let name: String
        let version: String
        let userAgent: String
        let contextClient: [String: Any]
    }

    private let iosProfile = InnerTubeClientProfile(
        name: "IOS",
        version: "20.10.4",
        userAgent: "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)",
        contextClient: [
            "clientName": "IOS",
            "clientVersion": "20.10.4",
            "deviceMake": "Apple",
            "deviceModel": "iPhone16,2",
            "osName": "iPhone",
            "osVersion": "18.3.2.22D82",
            "hl": "zh-CN",
            "gl": "US"
        ]
    )

    private let vrProfile = InnerTubeClientProfile(
        name: "ANDROID_VR",
        version: "1.62.27",
        userAgent: "com.google.android.apps.youtube.vr.oculus/1.62.27 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip",
        contextClient: [
            "clientName": "ANDROID_VR",
            "clientVersion": "1.62.27",
            "deviceMake": "Oculus",
            "deviceModel": "Quest 3",
            "androidSdkVersion": 32,
            "osName": "Android",
            "osVersion": "12L",
            "hl": "zh-CN",
            "gl": "US"
        ]
    )

    // MARK: - Input Detection

    func isYouTubeInput(_ rawInput: String) -> Bool {
        let trimmed = BiliAPIService.sanitizeRawInput(rawInput)
        let lower = trimmed.lowercased()
        if lower.contains("youtube.com") || lower.contains("youtu.be") || lower.contains("youtube-nocookie.com") {
            return extractVideoID(from: trimmed) != nil
        }
        // Standalone 11-char YouTube ID (excluding Bilibili BV/av/ep/ss IDs)
        if !lower.hasPrefix("bv") && !lower.hasPrefix("av") &&
           !lower.hasPrefix("ep") && !lower.hasPrefix("ss") &&
           !lower.contains("bilibili.com") && !lower.contains("b23.tv") && !lower.contains("bili2233.cn"),
           trimmed.range(of: #"^[A-Za-z0-9_-]{11}$"#, options: .regularExpression) != nil {
            return true
        }
        return false
    }

    func extractVideoID(from text: String) -> String? {
        let trimmed = BiliAPIService.sanitizeRawInput(text)

        let patterns = [
            #"(?:[?&]v=|youtu\.be/|/shorts/|/embed/|/live/|/v/)([A-Za-z0-9_-]{11})"#,
            #"^([A-Za-z0-9_-]{11})$"#
        ]

        for pattern in patterns {
            if let regex = try? NSRegularExpression(pattern: pattern),
               let match = regex.firstMatch(in: trimmed, range: NSRange(trimmed.startIndex..., in: trimmed)),
               let range = Range(match.range(at: 1), in: trimmed) {
                return String(trimmed[range])
            }
        }
        return nil
    }

    // MARK: - Resolution (InnerTube Multi-Client + Optional yt-dlp Fallback)

    func resolveVideoAndQualities(from rawInput: String) async throws -> (BiliVideoInfo, [BiliQualityOption]) {
        guard let videoID = extractVideoID(from: rawInput) else {
            throw BiliError.invalidInput
        }

        // Fetch IOS (native MP4/HEVC/AVC) and ANDROID_VR (up to 8K/4K60) simultaneously
        async let iosResult = fetchInnerTubePlayer(videoID: videoID, profile: iosProfile)
        async let vrResult = fetchInnerTubePlayer(videoID: videoID, profile: vrProfile)

        let (iosData, vrData) = await (try? iosResult, try? vrResult)

        if let merged = parseInnerTubeResponses(videoID: videoID, primary: iosData, secondary: vrData) {
            return merged
        }

        // Non-blocking fallback to yt-dlp if installed on system
        if let ytdlpResult = try? await resolveWithYtDlp(videoID: videoID) {
            return ytdlpResult
        }

        throw BiliError.videoNotFound("无法解析该 YouTube 视频")
    }

    private func fetchInnerTubePlayer(videoID: String, profile: InnerTubeClientProfile) async throws -> [String: Any] {
        let url = URL(string: "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")!
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.timeoutInterval = 12
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue(profile.userAgent, forHTTPHeaderField: "User-Agent")
        request.setValue("https://www.youtube.com", forHTTPHeaderField: "Origin")

        let payload: [String: Any] = [
            "videoId": videoID,
            "context": [
                "client": profile.contextClient
            ],
            "contentCheckOk": true,
            "racyCheckOk": true
        ]

        request.httpBody = try JSONSerialization.data(withJSONObject: payload)
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode),
              let json = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw BiliError.networkError(URLError(.badServerResponse))
        }
        return json
    }

    private func parseInnerTubeResponses(
        videoID: String,
        primary: [String: Any]?,
        secondary: [String: Any]?
    ) -> (BiliVideoInfo, [BiliQualityOption])? {
        let baseJSON = primary ?? secondary
        guard let baseJSON else { return nil }

        let details = (primary?["videoDetails"] as? [String: Any])
            ?? (secondary?["videoDetails"] as? [String: Any])
        guard let details else { return nil }

        let title = details["title"] as? String ?? videoID
        let author = details["author"] as? String ?? "YouTube"
        let lengthSeconds = Int(details["lengthSeconds"] as? String ?? "0") ?? 0
        let coverURL = URL(string: "https://i.ytimg.com/vi/\(videoID)/hqdefault.jpg")

        var rawFormats: [([String: Any], String)] = []
        if let pStreaming = primary?["streamingData"] as? [String: Any] {
            if let adaptive = pStreaming["adaptiveFormats"] as? [[String: Any]] {
                rawFormats.append(contentsOf: adaptive.map { ($0, iosProfile.userAgent) })
            }
            if let progressive = pStreaming["formats"] as? [[String: Any]] {
                rawFormats.append(contentsOf: progressive.map { ($0, iosProfile.userAgent) })
            }
        }
        if let sStreaming = secondary?["streamingData"] as? [String: Any] {
            if let adaptive = sStreaming["adaptiveFormats"] as? [[String: Any]] {
                rawFormats.append(contentsOf: adaptive.map { ($0, vrProfile.userAgent) })
            }
            if let progressive = sStreaming["formats"] as? [[String: Any]] {
                rawFormats.append(contentsOf: progressive.map { ($0, vrProfile.userAgent) })
            }
        }

        if rawFormats.isEmpty,
           let statusObj = baseJSON["playabilityStatus"] as? [String: Any],
           let reason = statusObj["reason"] as? String, !reason.isEmpty {
            return nil
        }

        let hasFFmpeg = ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg"].contains {
            FileManager.default.isExecutableFile(atPath: $0)
        }

        var audioCandidates: [BiliDashStream] = []
        var videoByTier: [Int: (label: String, candidates: [BiliDashStream])] = [:]
        var progressiveMP4Candidates: [(qn: Int, label: String, url: URL)] = []

        for (fmt, ua) in rawFormats {
            guard let urlStr = fmt["url"] as? String,
                  let streamURL = URL(string: urlStr),
                  let mimeType = fmt["mimeType"] as? String else { continue }

            let itag = fmt["itag"] as? Int ?? 0
            let bitrate = (fmt["bitrate"] as? Int) ?? (fmt["averageBitrate"] as? Int) ?? 0
            let contentLength: Int64? = (fmt["contentLength"] as? String).flatMap(Int64.init)
            let isMP4 = mimeType.contains("mp4")

            if mimeType.hasPrefix("audio/") {
                if isMP4 || hasFFmpeg {
                    let codecid = isMP4 ? 7 : 13
                    audioCandidates.append(
                        BiliDashStream(
                            id: itag,
                            baseURL: streamURL,
                            backupURLs: [],
                            codecs: mimeType,
                            bandwidth: bitrate + (isMP4 ? 1_000_000 : 0),
                            codecid: codecid,
                            contentLength: contentLength,
                            customUserAgent: ua,
                            customReferer: "https://www.youtube.com/"
                        )
                    )
                }
            } else if mimeType.hasPrefix("video/") {
                let height = fmt["height"] as? Int ?? 0
                let fps = fmt["fps"] as? Int ?? 30
                let qualityLabelRaw = (fmt["qualityLabel"] as? String ?? "").uppercased()
                let isHDR = qualityLabelRaw.contains("HDR")

                let isProgressive = mimeType.contains("mp4a")
                if isProgressive, isMP4, height > 0 {
                    let (qn, label) = mapYouTubeTier(height: height, fps: fps, isHDR: isHDR)
                    progressiveMP4Candidates.append((qn, label, streamURL))
                    continue
                }

                guard height > 0 else { continue }
                let codecid: Int
                if isMP4 && mimeType.contains("avc1") {
                    codecid = 7
                } else if isMP4 && (mimeType.contains("hvc1") || mimeType.contains("hev1")) {
                    codecid = 12
                } else {
                    codecid = 13
                }

                // Native Mp4BoxMuxer + AVFoundation handle all video/mp4 (AVC, HEVC, AV1) without FFmpeg; only WebM needs FFmpeg
                if !isMP4 && !hasFFmpeg {
                    continue
                }

                let (qn, label) = mapYouTubeTier(height: height, fps: fps, isHDR: isHDR)
                let stream = BiliDashStream(
                    id: qn,
                    baseURL: streamURL,
                    backupURLs: [],
                    codecs: mimeType,
                    bandwidth: bitrate,
                    codecid: codecid,
                    contentLength: contentLength,
                    customUserAgent: ua,
                    customReferer: "https://www.youtube.com/"
                )

                var entry = videoByTier[qn] ?? (label: label, candidates: [])
                entry.candidates.append(stream)
                videoByTier[qn] = entry
            }
        }

        let bestAudio = audioCandidates.sorted { $0.bandwidth > $1.bandwidth }.first
        var options: [BiliQualityOption] = []

        for qn in videoByTier.keys.sorted(by: >) {
            guard let entry = videoByTier[qn], !entry.candidates.isEmpty else { continue }
            let chosen = entry.candidates.sorted { lhs, rhs in
                if lhs.codecid != rhs.codecid { return lhs.codecid < rhs.codecid }
                return lhs.bandwidth > rhs.bandwidth
            }.first!

            options.append(
                BiliQualityOption(
                    id: "yt-dash-\(qn)",
                    qn: qn,
                    label: entry.label,
                    videoStream: chosen,
                    audioStream: bestAudio,
                    directMP4URL: nil,
                    isAudioOnly: false,
                    requiresAuth: false
                )
            )
        }

        if options.isEmpty {
            for prog in progressiveMP4Candidates.sorted(by: { $0.qn > $1.qn }) {
                options.append(
                    BiliQualityOption(
                        id: "yt-mp4-\(prog.qn)",
                        qn: prog.qn,
                        label: prog.label,
                        videoStream: nil,
                        audioStream: nil,
                        directMP4URL: prog.url,
                        isAudioOnly: false,
                        requiresAuth: false
                    )
                )
            }
        }

        if let bestAudio {
            options.append(
                BiliQualityOption(
                    id: "yt-audio",
                    qn: 0,
                    label: "仅音频",
                    videoStream: nil,
                    audioStream: bestAudio,
                    directMP4URL: nil,
                    isAudioOnly: true,
                    requiresAuth: false
                )
            )
        }

        guard !options.isEmpty else { return nil }

        let page = BiliPage(cid: 1, page: 1, part: title, duration: lengthSeconds)
        let info = BiliVideoInfo(
            bvid: videoID,
            aid: 0,
            title: title,
            coverURL: coverURL,
            ownerName: author,
            duration: lengthSeconds,
            pages: [page],
            defaultPageIndex: 0,
            platform: .youtube
        )

        return (info, options)
    }

    private func mapYouTubeTier(height: Int, fps: Int, isHDR: Bool) -> (Int, String) {
        if height >= 4320 { return (127, "8K") }
        if height >= 2160 && isHDR { return (125, "HDR") }
        if height >= 2160 { return (120, "4K") }
        if height >= 1440 { return (118, "2K") }
        if height >= 1080 && fps > 30 { return (116, "1080P60") }
        if height >= 1080 { return (80, "1080P") }
        if height >= 720 && fps > 30 { return (74, "720P60") }
        if height >= 720 { return (64, "720P") }
        if height >= 480 { return (32, "480P") }
        return (16, "360P")
    }

    // MARK: - Non-blocking yt-dlp Fallback

    private func resolveWithYtDlp(videoID: String) async throws -> (BiliVideoInfo, [BiliQualityOption])? {
        guard let ytdlpPath = ["/opt/homebrew/bin/yt-dlp", "/usr/local/bin/yt-dlp"].first(where: {
            FileManager.default.isExecutableFile(atPath: $0)
        }) else {
            return nil
        }

        let data: Data = try await Task.detached(priority: .userInitiated) {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: ytdlpPath)
            process.arguments = ["-J", "--no-playlist", "https://www.youtube.com/watch?v=\(videoID)"]
            let outPipe = Pipe()
            process.standardOutput = outPipe
            process.standardError = Pipe()
            try process.run()
            let outputData = outPipe.fileHandleForReading.readDataToEndOfFile()
            process.waitUntilExit()
            guard process.terminationStatus == 0 else {
                throw URLError(.cannotParseResponse)
            }
            return outputData
        }.value

        guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let formats = json["formats"] as? [[String: Any]] else {
            return nil
        }

        let title = json["title"] as? String ?? videoID
        let uploader = json["uploader"] as? String ?? "YouTube"
        let duration = json["duration"] as? Int ?? 0

        var fakeAdaptive: [[String: Any]] = []
        for f in formats {
            guard let url = f["url"] as? String else { continue }
            let ext = f["ext"] as? String ?? "mp4"
            let vcodec = f["vcodec"] as? String ?? "none"
            let acodec = f["acodec"] as? String ?? "none"
            let height = f["height"] as? Int ?? 0
            let fps = Int(f["fps"] as? Double ?? 30)
            let tbr = Int((f["tbr"] as? Double ?? 0) * 1000)
            let filesize = (f["filesize"] as? Int64) ?? (f["filesize_approx"] as? Int64)

            var mime = ""
            if vcodec != "none" && acodec == "none" {
                mime = "video/\(ext); codecs=\"\(vcodec)\""
            } else if acodec != "none" && vcodec == "none" {
                mime = "audio/\(ext); codecs=\"\(acodec)\""
            } else {
                continue
            }

            var item: [String: Any] = [
                "url": url,
                "mimeType": mime,
                "height": height,
                "fps": fps,
                "bitrate": tbr
            ]
            if let filesize {
                item["contentLength"] = String(filesize)
            }
            fakeAdaptive.append(item)
        }

        let wrapped: [String: Any] = [
            "videoDetails": [
                "title": title,
                "author": uploader,
                "lengthSeconds": String(duration)
            ],
            "streamingData": [
                "adaptiveFormats": fakeAdaptive
            ]
        ]

        return parseInnerTubeResponses(videoID: videoID, primary: wrapped, secondary: nil)
    }
}
