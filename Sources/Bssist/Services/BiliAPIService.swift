import Foundation

enum BiliError: LocalizedError {
    case invalidInput
    case videoNotFound(String)
    case streamUnavailable(String)
    case networkError(Error)

    var errorDescription: String? {
        switch self {
        case .invalidInput:
            return "未能识别该视频链接，请确认是否为哔哩哔哩或 YouTube 链接"
        case .videoNotFound(let msg):
            return msg.isEmpty ? "未找到该视频" : msg
        case .streamUnavailable(let msg):
            return msg.isEmpty ? "无法获取视频流" : msg
        case .networkError(let err):
            return err.localizedDescription
        }
    }
}

struct QRLoginSession {
    let url: String
    let qrcodeKey: String
}

struct BiliAccountInfo: Equatable {
    let uname: String
    let isVIP: Bool
}

enum AccountCheckResult {
    case loggedIn(BiliAccountInfo)
    case loggedOut
    case networkError
}

enum QRPollResult {
    case waiting
    case scanned
    case expired
    case success(sessdata: String)
}

private final class NoRedirectDelegate: NSObject, URLSessionTaskDelegate {
    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping (URLRequest?) -> Void
    ) {
        completionHandler(nil)
    }
}

final class BiliAPIService {
    static let shared = BiliAPIService()
    static let userAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15"

    private let noRedirectDelegate = NoRedirectDelegate()
    private lazy var noRedirectSession: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.httpShouldSetCookies = false
        cfg.timeoutIntervalForRequest = 12
        return URLSession(configuration: cfg, delegate: noRedirectDelegate, delegateQueue: nil)
    }()

    private lazy var passportSession: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.httpShouldSetCookies = false
        cfg.httpCookieStorage = nil
        cfg.timeoutIntervalForRequest = 15
        return URLSession(configuration: cfg)
    }()

    private let qualityLabels: [Int: String] = [
        127: "8K",
        126: "杜比视界",
        125: "HDR",
        120: "4K",
        118: "2K",
        116: "1080P60",
        112: "1080P+",
        80: "1080P",
        74: "720P60",
        64: "720P",
        32: "480P",
        16: "360P"
    ]

    private var cachedBuvid3: String?
    private var cachedBuvid4: String?

    // MARK: - Input & Cookie Sanitization

    static func intVal(_ any: Any?, default def: Int = 0) -> Int {
        if let i = any as? Int { return i }
        if let n = any as? NSNumber { return n.intValue }
        if let d = any as? Double { return Int(d) }
        if let s = any as? String, let i = Int(s) { return i }
        return def
    }

    static func sanitizeRawInput(_ rawInput: String) -> String {
        let invisibleScalars: Set<UInt32> = [
            0x200B, 0x200C, 0x200D, 0x200E, 0x200F,
            0x202A, 0x202B, 0x202C, 0x202D, 0x202E,
            0x2060, 0xFEFF
        ]
        let filteredScalars = rawInput.unicodeScalars.filter { !invisibleScalars.contains($0.value) }
        var cleaned = String(String.UnicodeScalarView(filteredScalars))
            .replacingOccurrences(of: "\u{00A0}", with: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)

        let lower = cleaned.lowercased()
        if lower.contains("https%3a%2f%2f") || lower.contains("http%3a%2f%2f"),
           let decoded = cleaned.removingPercentEncoding {
            cleaned = decoded
        }
        return cleaned
    }

    static func normalizeSessdataValue(_ rawValue: String) -> String {
        var v = rawValue.trimmingCharacters(in: .whitespacesAndNewlines)
        while v.range(of: "%252C", options: .caseInsensitive) != nil {
            v = v.replacingOccurrences(of: "%252C", with: "%2C", options: .caseInsensitive)
        }
        v = v.replacingOccurrences(of: "%252A", with: "%2A", options: .caseInsensitive)
        v = v.replacingOccurrences(of: ",", with: "%2C")
        return v
    }

    // MARK: - Cookie & Buvid3 Fingerprint Construction

    func buildCookieHeader(sessdata: String?) async -> String {
        await ensureBuvid()

        var parts: [String] = [
            "CURRENT_FNVAL=4048",
            "CURRENT_QUALITY=127"
        ]

        if let b3 = cachedBuvid3, !b3.isEmpty {
            parts.append("buvid3=\(b3)")
        }
        if let b4 = cachedBuvid4, !b4.isEmpty {
            parts.append("buvid4=\(b4)")
        }

        if let raw = sessdata?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty {
            if raw.contains("SESSDATA=") {
                let normalized = raw.components(separatedBy: ";").compactMap { seg -> String? in
                    let s = seg.trimmingCharacters(in: .whitespacesAndNewlines)
                    guard !s.isEmpty else { return nil }
                    if s.hasPrefix("SESSDATA=") {
                        let val = Self.normalizeSessdataValue(String(s.dropFirst("SESSDATA=".count)))
                        return "SESSDATA=\(val)"
                    }
                    return s
                }
                parts.append(normalized.joined(separator: "; "))
            } else {
                parts.append("SESSDATA=\(Self.normalizeSessdataValue(raw))")
            }
        }

        return parts.joined(separator: "; ")
    }

    /// Pre-warms Bilibili device fingerprint (buvid3/buvid4) and WBI mixin signature key in the background at launch.
    func prewarm(sessdata: String?) {
        Task.detached(priority: .utility) {
            let cookieHeader = await self.buildCookieHeader(sessdata: sessdata)
            await WbiSigner.shared.prewarm(cookieHeader: cookieHeader)
        }
    }

    private func ensureBuvid(forceRefresh: Bool = false) async {
        if !forceRefresh, cachedBuvid3 != nil { return }
        if !forceRefresh, let savedB3 = UserDefaults.standard.string(forKey: "Bssist.buvid3"), !savedB3.isEmpty {
            cachedBuvid3 = savedB3
            cachedBuvid4 = UserDefaults.standard.string(forKey: "Bssist.buvid4")
            return
        }

        guard let url = URL(string: "https://api.bilibili.com/x/frontend/finger/spi") else { return }
        var request = URLRequest(url: url)
        applyStandardBiliHeaders(to: &request, referer: "https://www.bilibili.com/")

        do {
            let (data, _) = try await URLSession.shared.data(for: request)
            if let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
               let dataObj = json["data"] as? [String: Any],
               let b3 = dataObj["b_3"] as? String {
                let b4 = dataObj["b_4"] as? String ?? ""
                cachedBuvid3 = b3
                cachedBuvid4 = b4
                UserDefaults.standard.set(b3, forKey: "Bssist.buvid3")
                UserDefaults.standard.set(b4, forKey: "Bssist.buvid4")
                return
            }
        } catch {
            // Fallback below
        }

        if cachedBuvid3 == nil {
            cachedBuvid3 = UUID().uuidString + "infoc"
        }
    }

    private func applyStandardBiliHeaders(to request: inout URLRequest, referer: String, cookieHeader: String? = nil) {
        request.setValue(Self.userAgent, forHTTPHeaderField: "User-Agent")
        request.setValue(referer, forHTTPHeaderField: "Referer")
        request.setValue("application/json, text/plain, */*", forHTTPHeaderField: "Accept")
        request.setValue("zh-CN,zh;q=0.9,en;q=0.8", forHTTPHeaderField: "Accept-Language")
        if let cookieHeader, !cookieHeader.isEmpty {
            request.setValue(cookieHeader, forHTTPHeaderField: "Cookie")
        }
    }

    private func fetchBiliJSON(url: URL, referer: String, sessdata: String?) async throws -> [String: Any] {
        for attempt in 0..<2 {
            if attempt == 1 {
                await ensureBuvid(forceRefresh: true)
            }
            let cookieHeader = await buildCookieHeader(sessdata: sessdata)
            var request = URLRequest(url: url)
            applyStandardBiliHeaders(to: &request, referer: referer, cookieHeader: cookieHeader)

            let (data, response) = try await URLSession.shared.data(for: request)
            let status = (response as? HTTPURLResponse)?.statusCode ?? 0

            if status == 412 {
                if attempt == 0 { continue }
                throw BiliError.videoNotFound("触发哔哩哔哩风控 (412)，请扫码登录后重试")
            }

            if let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                return json
            }

            if attempt == 0 { continue }
            throw BiliError.videoNotFound("哔哩哔哩返回非标准响应 (HTTP \(status))，请稍后重试")
        }
        throw BiliError.videoNotFound("无法连接到哔哩哔哩接口")
    }

    // MARK: - Input Resolution

    func resolveVideoInfo(from rawInput: String, sessdata: String?) async throws -> BiliVideoInfo {
        let cleaned = Self.sanitizeRawInput(rawInput)
        guard !cleaned.isEmpty else { throw BiliError.invalidInput }

        var workingText = cleaned

        if extractBVID(from: workingText) == nil && extractBangumiID(from: workingText) == nil,
           let shortURL = extractShortURL(from: workingText) {
            let expanded = await resolveShortLinkHopByHop(startURL: shortURL)
            if !expanded.isEmpty {
                workingText = expanded
            }
        }

        let pageNumber = extractPageNumber(from: workingText)

        if let bvid = extractBVID(from: workingText) {
            return try await fetchVideoInfo(queryItems: [URLQueryItem(name: "bvid", value: bvid)], pageNumber: pageNumber, sessdata: sessdata)
        } else if let bgm = extractBangumiID(from: workingText) {
            return try await fetchBangumiInfo(kind: bgm.kind, id: bgm.id, sessdata: sessdata)
        } else if let aid = extractAID(from: workingText) {
            return try await fetchVideoInfo(queryItems: [URLQueryItem(name: "aid", value: aid)], pageNumber: pageNumber, sessdata: sessdata)
        } else {
            throw BiliError.invalidInput
        }
    }

    private func extractShortURL(from text: String) -> URL? {
        let pattern = #"(?:https?://)?(?:b23\.tv|bili2233\.cn)/[A-Za-z0-9_-]+"#
        guard let range = text.range(of: pattern, options: [.regularExpression, .caseInsensitive]) else { return nil }
        var matched = String(text[range])
        if !matched.lowercased().hasPrefix("http") {
            matched = "https://\(matched)"
        }
        return URL(string: matched)
    }

    private func resolveShortLinkHopByHop(startURL: URL) async -> String {
        var currentURL = startURL
        for _ in 0..<5 {
            let currentStr = currentURL.absoluteString
            if extractBVID(from: currentStr) != nil || extractBangumiID(from: currentStr) != nil {
                return currentStr
            }

            var request = URLRequest(url: currentURL)
            request.httpMethod = "GET"
            request.setValue(Self.userAgent, forHTTPHeaderField: "User-Agent")

            guard let (_, response) = try? await noRedirectSession.data(for: request),
                  let http = response as? HTTPURLResponse,
                  (300...399).contains(http.statusCode),
                  let location = http.value(forHTTPHeaderField: "Location"),
                  let nextURL = URL(string: location, relativeTo: currentURL)?.absoluteURL else {
                break
            }
            currentURL = nextURL
        }
        return currentURL.absoluteString
    }

    func extractBVID(from text: String) -> String? {
        // Strict case-sensitive BV1 + 9 chars first
        if let range = text.range(of: #"BV1[0-9A-Za-z]{9}"#, options: .regularExpression) {
            return String(text[range])
        }
        // Boundary-guarded lowercase bv1... (prevents matching inside random hex/base64 params)
        if let range = text.range(of: #"(?<![0-9A-Za-z])bv1[0-9A-Za-z]{9}(?![0-9A-Za-z])"#, options: [.regularExpression, .caseInsensitive]) {
            let matched = String(text[range])
            return "BV1" + matched.dropFirst(3)
        }
        // Path/param guarded legacy BV
        if let regex = try? NSRegularExpression(pattern: #"(?:/video/|bvid=)(BV[0-9A-Za-z]{10})"#, options: .caseInsensitive),
           let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
           let range = Range(match.range(at: 1), in: text) {
            let matched = String(text[range])
            return "BV" + matched.dropFirst(2)
        }
        return nil
    }

    private func extractAID(from text: String) -> String? {
        let pattern = #"(?<![A-Za-z0-9])(?:av|aid=)(\d+)"#
        guard let regex = try? NSRegularExpression(pattern: pattern, options: .caseInsensitive),
              let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              let range = Range(match.range(at: 1), in: text) else {
            return nil
        }
        return String(text[range])
    }

    private func extractBangumiID(from text: String) -> (kind: String, id: Int)? {
        let patterns = [
            #"(?:bangumi/play/|/play/)(ep|ss)(\d+)"#,
            #"^(ep|ss)(\d+)$"#
        ]
        for pattern in patterns {
            if let regex = try? NSRegularExpression(pattern: pattern, options: .caseInsensitive),
               let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
               let kindRange = Range(match.range(at: 1), in: text),
               let idRange = Range(match.range(at: 2), in: text),
               let idVal = Int(text[idRange]) {
                return (String(text[kindRange]).lowercased(), idVal)
            }
        }
        return nil
    }

    private func extractPageNumber(from text: String) -> Int {
        let pattern = #"[?&]p=(\d+)"#
        guard let regex = try? NSRegularExpression(pattern: pattern),
              let match = regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              let range = Range(match.range(at: 1), in: text),
              let p = Int(text[range]), p >= 1 else {
            return 1
        }
        return p
    }

    // MARK: - Video & Bangumi Metadata

    private func fetchVideoInfo(queryItems: [URLQueryItem], pageNumber: Int, sessdata: String?) async throws -> BiliVideoInfo {
        var components = URLComponents(string: "https://api.bilibili.com/x/web-interface/view")!
        components.queryItems = queryItems
        guard let url = components.url else { throw BiliError.invalidInput }

        let json = try await fetchBiliJSON(url: url, referer: "https://www.bilibili.com/", sessdata: sessdata)
        let code = json["code"] as? Int ?? -1
        guard code == 0, let dataObj = json["data"] as? [String: Any] else {
            let message = json["message"] as? String ?? "未找到该视频"
            throw BiliError.videoNotFound(message)
        }

        let bvid = dataObj["bvid"] as? String ?? ""
        let aid = Self.intVal(dataObj["aid"])
        let title = dataObj["title"] as? String ?? bvid
        let pic = (dataObj["pic"] as? String)?.replacingOccurrences(of: "http://", with: "https://")
        let coverURL = pic.flatMap(URL.init(string:))
        let duration = Self.intVal(dataObj["duration"])
        let ownerObj = dataObj["owner"] as? [String: Any]
        let ownerName = ownerObj?["name"] as? String ?? ""

        var pages: [BiliPage] = []
        if let pagesArr = dataObj["pages"] as? [[String: Any]] {
            for item in pagesArr {
                let cid = Self.intVal(item["cid"])
                if cid > 0 {
                    let page = Self.intVal(item["page"], default: 1)
                    let part = item["part"] as? String ?? "第\(page)集"
                    let dur = Self.intVal(item["duration"], default: duration)
                    pages.append(BiliPage(cid: cid, page: page, part: part, duration: dur, epId: nil, bvid: bvid))
                }
            }
        }

        if pages.isEmpty {
            let cid = Self.intVal(dataObj["cid"])
            if cid > 0 {
                pages.append(BiliPage(cid: cid, page: 1, part: title, duration: duration, epId: nil, bvid: bvid))
            }
        }

        let defaultIndex = max(0, min(pages.count - 1, pageNumber - 1))

        return BiliVideoInfo(
            bvid: bvid,
            aid: aid,
            title: title,
            coverURL: coverURL,
            ownerName: ownerName,
            duration: duration,
            pages: pages,
            defaultPageIndex: defaultIndex
        )
    }

    private func fetchBangumiInfo(kind: String, id: Int, sessdata: String?) async throws -> BiliVideoInfo {
        let param = kind == "ep" ? "ep_id=\(id)" : "season_id=\(id)"
        guard let url = URL(string: "https://api.bilibili.com/pgc/view/web/season?\(param)") else {
            throw BiliError.invalidInput
        }

        let json = try await fetchBiliJSON(url: url, referer: "https://www.bilibili.com/bangumi/play/\(kind)\(id)", sessdata: sessdata)
        let code = json["code"] as? Int ?? -1
        guard code == 0, let resObj = json["result"] as? [String: Any] else {
            let message = json["message"] as? String ?? "未找到该番剧"
            throw BiliError.videoNotFound(message)
        }

        let title = resObj["title"] as? String ?? "\(kind)\(id)"
        let coverStr = (resObj["cover"] as? String)?.replacingOccurrences(of: "http://", with: "https://")
        let coverURL = coverStr.flatMap(URL.init(string:))

        var pages: [BiliPage] = []
        var defaultIdx = 0
        var primaryBvid = "\(kind)\(id)"
        var primaryAid = 0

        if let eps = resObj["episodes"] as? [[String: Any]] {
            for (idx, ep) in eps.enumerated() {
                let cid = Self.intVal(ep["cid"])
                guard cid > 0 else { continue }
                let epIdVal = Self.intVal(ep["id"])
                let epId: Int? = epIdVal > 0 ? epIdVal : nil
                let epBvid = ep["bvid"] as? String ?? ""
                let epAid = Self.intVal(ep["aid"])
                let epTitle = ep["title"] as? String ?? "\(idx + 1)"
                let longTitle = ep["long_title"] as? String ?? ""
                let part = longTitle.isEmpty ? epTitle : "\(epTitle) \(longTitle)"
                let durRaw = Self.intVal(ep["duration"])
                let durSec = durRaw > 10000 ? durRaw / 1000 : durRaw

                if idx == 0 {
                    if !epBvid.isEmpty { primaryBvid = epBvid }
                    primaryAid = epAid
                }
                if kind == "ep", epId == id {
                    defaultIdx = idx
                    if !epBvid.isEmpty { primaryBvid = epBvid }
                    primaryAid = epAid
                }

                pages.append(BiliPage(cid: cid, page: idx + 1, part: part, duration: durSec, epId: epId, bvid: epBvid.isEmpty ? nil : epBvid))
            }
        }

        guard !pages.isEmpty else {
            throw BiliError.videoNotFound("该番剧暂无可下载分集")
        }

        return BiliVideoInfo(
            bvid: primaryBvid,
            aid: primaryAid,
            title: title,
            coverURL: coverURL,
            ownerName: "哔哩哔哩番剧",
            duration: pages[defaultIdx].duration,
            pages: pages,
            defaultPageIndex: defaultIdx
        )
    }

    // MARK: - Stream Resolution (Up to 8K qn=127, Dolby Vision, HDR, 4K, 1080P60)

    func fetchQualityOptions(bvid: String, cid: Int, sessdata: String?, epId: Int? = nil) async throws -> [BiliQualityOption] {
        let cookieHeader = await buildCookieHeader(sessdata: sessdata)
        let isGuest = (sessdata == nil || sessdata?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == true)

        if let epId, epId > 0,
           let pgcURL = URL(string: "https://api.bilibili.com/pgc/player/web/playurl?ep_id=\(epId)&cid=\(cid)&qn=127&fnver=0&fnval=4048&fourk=1") {
            if let pgcJSON = try? await fetchBiliJSON(url: pgcURL, referer: "https://www.bilibili.com/bangumi/play/ep\(epId)", sessdata: sessdata),
               let code = pgcJSON["code"] as? Int, code == 0,
               let resultObj = pgcJSON["result"] as? [String: Any] {
                let pgcOptions = parsePlayURLData(resultObj, isGuest: isGuest)
                if !pgcOptions.isEmpty {
                    return pgcOptions
                }
            }
        }

        var rawParams: [String: String] = [
            "bvid": bvid,
            "cid": String(cid),
            "qn": "127",
            "fnver": "0",
            "fnval": "4048",
            "fourk": "1",
            "voice_balance": "1",
            "gaia_source": "pre-load",
            "isGaiaAvoided": "true",
            "web_location": "1315873"
        ]

        if isGuest {
            rawParams["try_look"] = "1"
        }

        let signedParams = await WbiSigner.shared.sign(params: rawParams, cookieHeader: cookieHeader)
        var components = URLComponents(string: "https://api.bilibili.com/x/player/wbi/playurl")!
        components.queryItems = signedParams.keys.sorted().compactMap { key in
            guard let val = signedParams[key] else { return nil }
            return URLQueryItem(name: key, value: val)
        }

        guard let url = components.url else { throw BiliError.streamUnavailable("无法构建视频流请求地址") }

        let json = try await fetchBiliJSON(url: url, referer: "https://www.bilibili.com/video/\(bvid)", sessdata: sessdata)
        guard let code = json["code"] as? Int, code == 0,
              let dataObj = json["data"] as? [String: Any] else {
            let msg = json["message"] as? String ?? "无法获取视频流"
            throw BiliError.streamUnavailable(msg)
        }

        let options = parsePlayURLData(dataObj, isGuest: isGuest)
        if options.isEmpty {
            throw BiliError.streamUnavailable("无可用视频流")
        }

        return options
    }

    private func parsePlayURLData(_ dataObj: [String: Any], isGuest: Bool) -> [BiliQualityOption] {
        var supportedQNs: [Int] = []
        if let supportFormats = dataObj["support_formats"] as? [[String: Any]] {
            for fmt in supportFormats {
                if let q = fmt["quality"] as? Int, !supportedQNs.contains(q) {
                    supportedQNs.append(q)
                }
            }
        } else if let acceptQuality = dataObj["accept_quality"] as? [Int] {
            supportedQNs = acceptQuality
        }

        var options: [BiliQualityOption] = []
        var unlockedQNs = Set<Int>()

        if let dash = dataObj["dash"] as? [String: Any] {
            let bestAudio = parseBestAudioStream(from: dash)

            if let videoArr = dash["video"] as? [[String: Any]] {
                var groupedByQn: [Int: [BiliDashStream]] = [:]
                for v in videoArr {
                    guard let id = v["id"] as? Int,
                          let baseUrlStr = (v["baseUrl"] as? String) ?? (v["base_url"] as? String),
                          let baseURL = URL(string: baseUrlStr) else { continue }
                    let backupStrs = (v["backupUrl"] as? [String]) ?? (v["backup_url"] as? [String]) ?? []
                    let backupURLs = backupStrs.compactMap(URL.init(string:))
                    let codecs = v["codecs"] as? String ?? ""
                    let bandwidth = v["bandwidth"] as? Int ?? 0
                    let codecid = v["codecid"] as? Int ?? 7

                    let stream = BiliDashStream(
                        id: id,
                        baseURL: baseURL,
                        backupURLs: backupURLs,
                        codecs: codecs,
                        bandwidth: bandwidth,
                        codecid: codecid
                    )
                    groupedByQn[id, default: []].append(stream)
                }

                let allQNs = Set(supportedQNs).union(groupedByQn.keys).sorted(by: >)

                for qn in allQNs {
                    let label = qualityLabels[qn] ?? "\(qn)P"
                    if let candidates = groupedByQn[qn], !candidates.isEmpty {
                        let chosen = candidates.sorted { lhs, rhs in
                            let lhsRank = codecPriority(lhs.codecid)
                            let rhsRank = codecPriority(rhs.codecid)
                            if lhsRank != rhsRank { return lhsRank < rhsRank }
                            return lhs.bandwidth > rhs.bandwidth
                        }.first!

                        unlockedQNs.insert(qn)
                        options.append(
                            BiliQualityOption(
                                id: "dash-\(qn)",
                                qn: qn,
                                label: label,
                                videoStream: chosen,
                                audioStream: bestAudio,
                                directMP4URL: nil,
                                isAudioOnly: false,
                                requiresAuth: false
                            )
                        )
                    } else if isGuest {
                        options.append(
                            BiliQualityOption(
                                id: "locked-\(qn)",
                                qn: qn,
                                label: label,
                                videoStream: nil,
                                audioStream: nil,
                                directMP4URL: nil,
                                isAudioOnly: false,
                                requiresAuth: true
                            )
                        )
                    }
                }
            }

            if let bestAudio {
                options.append(
                    BiliQualityOption(
                        id: "audio-only",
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
        }

        if unlockedQNs.isEmpty,
           let durls = dataObj["durl"] as? [[String: Any]],
           let first = durls.first,
           let urlStr = first["url"] as? String,
           let mp4URL = URL(string: urlStr) {
            let qn = dataObj["quality"] as? Int ?? 64
            let label = qualityLabels[qn] ?? "高清"
            options.append(
                BiliQualityOption(
                    id: "mp4-\(qn)",
                    qn: qn,
                    label: label,
                    videoStream: nil,
                    audioStream: nil,
                    directMP4URL: mp4URL,
                    isAudioOnly: false,
                    requiresAuth: false
                )
            )
        }

        return options
    }

    private func codecPriority(_ codecid: Int) -> Int {
        switch codecid {
        case 7: return 0  // AVC / H.264
        case 12: return 1 // HEVC / H.265
        default: return 2 // AV1
        }
    }

    private func parseBestAudioStream(from dash: [String: Any]) -> BiliDashStream? {
        var candidates: [BiliDashStream] = []

        if let dolbyObj = dash["dolby"] as? [String: Any],
           let audioArr = dolbyObj["audio"] as? [[String: Any]] {
            for a in audioArr {
                if let s = parseDashItem(a) { candidates.append(s) }
            }
        }
        if let flacObj = dash["flac"] as? [String: Any],
           let audioObj = flacObj["audio"] as? [String: Any],
           let s = parseDashItem(audioObj) {
            candidates.append(s)
        }
        if let audioArr = dash["audio"] as? [[String: Any]] {
            for a in audioArr {
                if let s = parseDashItem(a) { candidates.append(s) }
            }
        }

        return candidates.sorted { $0.bandwidth > $1.bandwidth }.first
    }

    private func parseDashItem(_ dict: [String: Any]) -> BiliDashStream? {
        guard let id = dict["id"] as? Int,
              let baseUrlStr = (dict["baseUrl"] as? String) ?? (dict["base_url"] as? String),
              let baseURL = URL(string: baseUrlStr) else { return nil }
        let backupStrs = (dict["backupUrl"] as? [String]) ?? (dict["backup_url"] as? [String]) ?? []
        let backupURLs = backupStrs.compactMap(URL.init(string:))
        let codecs = dict["codecs"] as? String ?? ""
        let bandwidth = dict["bandwidth"] as? Int ?? 0
        let codecid = dict["codecid"] as? Int ?? 0
        return BiliDashStream(
            id: id,
            baseURL: baseURL,
            backupURLs: backupURLs,
            codecs: codecs,
            bandwidth: bandwidth,
            codecid: codecid
        )
    }

    // MARK: - Account Verification & QR Code Login

    func checkAccountInfo(sessdata: String?) async -> AccountCheckResult {
        guard let sessdata, !sessdata.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return .loggedOut
        }
        guard let url = URL(string: "https://api.bilibili.com/x/web-interface/nav") else {
            return .networkError
        }

        let cookieHeader = await buildCookieHeader(sessdata: sessdata)
        var request = URLRequest(url: url)
        applyStandardBiliHeaders(to: &request, referer: "https://www.bilibili.com/", cookieHeader: cookieHeader)

        do {
            let (data, response) = try await URLSession.shared.data(for: request)
            if let http = response as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                return .networkError
            }
            guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let dataObj = json["data"] as? [String: Any] else {
                return .networkError
            }
            await WbiSigner.shared.ingestNavJSON(dataObj)
            guard let isLogin = dataObj["isLogin"] as? Bool, isLogin else {
                return .loggedOut
            }
            let uname = dataObj["uname"] as? String ?? "哔哩哔哩用户"
            let vipStatus = (dataObj["vipStatus"] as? Int ?? 0) == 1
            return .loggedIn(BiliAccountInfo(uname: uname, isVIP: vipStatus))
        } catch {
            return .networkError
        }
    }

    func fetchAccountInfo(sessdata: String?) async -> BiliAccountInfo? {
        if case .loggedIn(let info) = await checkAccountInfo(sessdata: sessdata) {
            return info
        }
        return nil
    }

    func generateQRCode() async throws -> QRLoginSession {
        let url = URL(string: "https://passport.bilibili.com/x/passport-login/web/qrcode/generate")!
        var request = URLRequest(url: url)
        applyStandardBiliHeaders(to: &request, referer: "https://passport.bilibili.com/")
        request.setValue("https://passport.bilibili.com", forHTTPHeaderField: "Origin")

        let (data, _) = try await passportSession.data(for: request)
        guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let dataObj = json["data"] as? [String: Any],
              let qrUrl = dataObj["url"] as? String,
              let key = dataObj["qrcode_key"] as? String else {
            throw BiliError.streamUnavailable("获取登录二维码失败")
        }
        return QRLoginSession(url: qrUrl, qrcodeKey: key)
    }

    func pollQRCode(key: String) async throws -> QRPollResult {
        var components = URLComponents(string: "https://passport.bilibili.com/x/passport-login/web/qrcode/poll")!
        components.queryItems = [URLQueryItem(name: "qrcode_key", value: key)]
        var request = URLRequest(url: components.url!)
        applyStandardBiliHeaders(to: &request, referer: "https://passport.bilibili.com/")
        request.setValue("https://passport.bilibili.com", forHTTPHeaderField: "Origin")

        let (data, response) = try await passportSession.data(for: request)
        guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let dataObj = json["data"] as? [String: Any],
              let code = dataObj["code"] as? Int else {
            return .waiting
        }

        switch code {
        case 0:
            await WbiSigner.shared.invalidateCache()

            let keepKeys: Set<String> = ["SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid"]
            var cookieMap: [String: String] = [:]

            // 1. Primary source: canonical Set-Cookie response headers directly from passport.bilibili.com
            if let httpResp = response as? HTTPURLResponse,
               let respURL = httpResp.url,
               let headerFields = httpResp.allHeaderFields as? [String: String] {
                let cookies = HTTPCookie.cookies(withResponseHeaderFields: headerFields, for: respURL)
                for c in cookies where keepKeys.contains(c.name) {
                    cookieMap[c.name] = c.name == "SESSDATA" ? Self.normalizeSessdataValue(c.value) : c.value
                }
            }

            // 2. Fallback / supplement: parse data.url query params with single-level percent decoding
            // (prevents Go url.Values double-encoded %252C from breaking SESSDATA authentication!)
            if let urlStr = dataObj["url"] as? String,
               let qIndex = urlStr.firstIndex(of: "?") {
                let rawQuery = String(urlStr[urlStr.index(after: qIndex)...])
                for pair in rawQuery.components(separatedBy: "&") {
                    let kv = pair.split(separator: "=", maxSplits: 1).map(String.init)
                    if kv.count == 2, keepKeys.contains(kv[0]), cookieMap[kv[0]] == nil {
                        let decoded = kv[1].removingPercentEncoding ?? kv[1]
                        cookieMap[kv[0]] = kv[0] == "SESSDATA" ? Self.normalizeSessdataValue(decoded) : decoded
                    }
                }
            }

            if cookieMap["SESSDATA"] != nil {
                let cookieStr = cookieMap.map { "\($0.key)=\($0.value)" }.joined(separator: "; ")
                return .success(sessdata: cookieStr)
            }
            return .waiting
        case 86090:
            return .scanned
        case 86038:
            return .expired
        default:
            return .waiting
        }
    }
}
