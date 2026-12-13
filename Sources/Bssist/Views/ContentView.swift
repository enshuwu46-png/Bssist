import SwiftUI
import AppKit

struct ContentView: View {
    @StateObject private var downloadManager = DownloadManager.shared
    @State private var urlInput: String = ""
    @State private var sessdata: String = UserDefaults.standard.string(forKey: "Bssist.sessdata") ?? ""
    @State private var accountInfo: BiliAccountInfo?

    @State private var isResolving = false
    @State private var errorMessage: String?

    @State private var currentVideo: BiliVideoInfo?
    @State private var selectedPageIDs: Set<Int> = []
    @State private var qualityOptions: [BiliQualityOption] = []
    @State private var selectedQuality: BiliQualityOption?
    @State private var isLoadingQualities = false

    @State private var showAuthPopover = false
    @State private var showEasterEggPopover = false

    var body: some View {
        ZStack {
            WindowVisualEffectBackdrop()
                .ignoresSafeArea()

            LiquidGlassGroup(spacing: 12) {
                VStack(spacing: 12) {
                    statusHeaderCard
                        .padding(.horizontal, 14)
                        .padding(.top, 12)

                    inputAndNodeGroupCard
                        .padding(.horizontal, 14)

                    taskGroupCard
                        .padding(.horizontal, 14)

                    bottomStatusBar
                        .padding(.horizontal, 16)
                        .padding(.bottom, 10)
                }
            }
        }
        .frame(minWidth: 520, minHeight: 520)
        .onAppear {
            BiliAPIService.shared.prewarm(sessdata: sessdata)
            verifyAccountStatus()
            tryInspectClipboardOnStartup()
        }
        .onChange(of: sessdata) { _ in
            verifyAccountStatus()
            refreshCurrentVideoQualities()
        }
    }

    // MARK: - 1. 顶部状态与总控卡片 (Liquid Glass)

    private var statusHeaderCard: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                ZStack {
                    RoundedRectangle(cornerRadius: 9, style: .continuous)
                        .fill(Color.primary.opacity(0.88))
                        .frame(width: 36, height: 36)

                    BiliTVIcon(size: 20)
                        .foregroundStyle(Color(nsColor: .windowBackgroundColor))
                }

                VStack(alignment: .leading, spacing: 2) {
                    HStack(spacing: 6) {
                        Text("Bssist")
                            .font(.system(size: 13.5, weight: .semibold))
                            .foregroundStyle(.primary)

                        Circle()
                            .fill(Color.primary.opacity(downloadManager.activeCount > 0 ? 0.9 : 0.25))
                            .frame(width: 5.5, height: 5.5)
                    }

                    HStack(spacing: 8) {
                        Text("↓ \(formatSpeed(downloadManager.totalSpeedBps))")
                        if downloadManager.activeCount > 0 || downloadManager.pausedCount > 0 {
                            Text("·")
                            Text("进行中 \(downloadManager.activeCount)/\(downloadManager.tasks.count)")
                        }
                    }
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundStyle(.secondary)
                }

                Spacer()

                if !downloadManager.tasks.isEmpty {
                    let hasRunning = downloadManager.activeCount > 0
                    let hasPaused = downloadManager.pausedCount > 0
                    if hasRunning || hasPaused {
                        Button {
                            if hasRunning {
                                downloadManager.pauseAll()
                            } else {
                                downloadManager.resumeAll()
                            }
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: hasRunning ? "pause.fill" : "play.fill")
                                    .font(.system(size: 10, weight: .medium))
                                Text(hasRunning ? "全部暂停" : "全部继续")
                                    .font(.system(size: 11, weight: .medium))
                            }
                            .foregroundStyle(.primary)
                            .padding(.horizontal, 10)
                            .frame(height: 28)
                            .liquidGlassPill(cornerRadius: 8)
                        }
                        .buttonStyle(.plain)
                    }
                }

                Button {
                    downloadManager.selectDownloadDirectory()
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "folder")
                            .font(.system(size: 11, weight: .medium))
                        Text("目录")
                            .font(.system(size: 11, weight: .medium))
                    }
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 10)
                    .frame(height: 28)
                    .liquidGlassPill(cornerRadius: 8)
                }
                .buttonStyle(.plain)
                .help("保存位置：\(downloadManager.downloadDirectory.path)")

                Button {
                    showAuthPopover.toggle()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: sessdata.isEmpty ? "qrcode" : "person.fill")
                            .font(.system(size: 11, weight: .medium))

                        Text(accountInfo?.uname ?? "账号")
                            .font(.system(size: 11, weight: .medium))
                            .lineLimit(1)
                            .frame(maxWidth: 72)
                    }
                    .foregroundStyle(sessdata.isEmpty ? .secondary : .primary)
                    .padding(.horizontal, 10)
                    .frame(height: 28)
                    .liquidGlassPill(cornerRadius: 8)
                }
                .buttonStyle(.plain)
                .popover(isPresented: $showAuthPopover, arrowEdge: .bottom) {
                    AuthPopoverView(sessdata: $sessdata, accountInfo: accountInfo)
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 10)

            // 未登录提示栏
            if sessdata.isEmpty {
                Divider().opacity(0.35)

                Button {
                    showAuthPopover = true
                } label: {
                    HStack(spacing: 8) {
                        Image(systemName: "person.badge.key")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(.primary)
                            .frame(width: 16)

                        Text("登录哔哩哔哩账号以解锁 1080P60 / 4K / 8K 高清画质")
                            .font(.system(size: 11.5))
                            .foregroundStyle(.secondary)
                            .lineLimit(1)

                        Spacer()

                        HStack(spacing: 4) {
                            Image(systemName: "qrcode")
                                .font(.system(size: 9.5, weight: .semibold))
                            Text("扫码登录")
                                .font(.system(size: 10.5, weight: .semibold))
                        }
                        .foregroundStyle(Color(nsColor: .windowBackgroundColor))
                        .padding(.horizontal, 9)
                        .padding(.vertical, 4)
                        .liquidGlassPill(cornerRadius: 6, isProminent: true)
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 8)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .liquidGlassSection(cornerRadius: 14)
    }

    // MARK: - 2. 链接解析与节点选择栏目 (Liquid Glass)

    private var inputAndNodeGroupCard: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "link")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(.tertiary)
                    .frame(width: 16)

                TextField("输入或粘贴哔哩哔哩 / YouTube 视频链接", text: $urlInput)
                    .textFieldStyle(.plain)
                    .font(.system(size: 12.5))
                    .onSubmit {
                        resolveInput()
                    }

                if !urlInput.isEmpty {
                    Button {
                        urlInput = ""
                        withAnimation(.easeOut(duration: 0.15)) {
                            currentVideo = nil
                            errorMessage = nil
                        }
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 11.5))
                            .foregroundStyle(.tertiary)
                    }
                    .buttonStyle(.plain)
                    .help("清空输入")
                }

                Button {
                    if let pasted = NSPasteboard.general.string(forType: .string) {
                        urlInput = BiliAPIService.sanitizeRawInput(pasted)
                        resolveInput()
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "doc.on.clipboard")
                            .font(.system(size: 10, weight: .medium))
                        Text("粘贴")
                            .font(.system(size: 11, weight: .medium))
                    }
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 8)
                    .frame(height: 24)
                    .liquidGlassPill(cornerRadius: 6)
                }
                .buttonStyle(.plain)
                .help("粘贴剪贴板链接并立即解析")

                Button {
                    resolveInput()
                } label: {
                    Group {
                        if isResolving {
                            ProgressView().controlSize(.mini)
                        } else {
                            Text("解析")
                                .font(.system(size: 11, weight: .semibold))
                                .foregroundStyle(Color(nsColor: .windowBackgroundColor))
                        }
                    }
                    .padding(.horizontal, 10)
                    .frame(height: 24)
                    .liquidGlassPill(cornerRadius: 6, isProminent: !isResolving)
                }
                .buttonStyle(.plain)
                .disabled(urlInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || isResolving)
            }
            .padding(.horizontal, 12)
            .frame(height: 40)

            if let error = errorMessage {
                Divider().opacity(0.35)
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.circle")
                        .font(.system(size: 11))
                    Text(error)
                        .font(.system(size: 11))
                        .lineLimit(1)
                    Spacer()
                    Button {
                        errorMessage = nil
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 9.5))
                    }
                    .buttonStyle(.plain)
                }
                .foregroundStyle(.secondary)
                .padding(.horizontal, 12)
                .padding(.vertical, 8)
            }

            if let video = currentVideo {
                Divider().opacity(0.35)
                resolvedVideoSection(for: video)
            }
        }
        .liquidGlassSection(cornerRadius: 14)
    }

    private func resolvedVideoSection(for video: BiliVideoInfo) -> some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                AsyncImage(url: video.coverURL) { phase in
                    switch phase {
                    case .success(let image):
                        image
                            .resizable()
                            .scaledToFill()
                            .saturation(0.12)
                    default:
                        Rectangle()
                            .fill(Color.primary.opacity(0.06))
                    }
                }
                .frame(width: 64, height: 40)
                .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))

                VStack(alignment: .leading, spacing: 4) {
                    Text(video.title)
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(.primary)
                        .lineLimit(1)

                    HStack(spacing: 6) {
                        Text(video.platform.badgeText)
                            .font(.system(size: 9.5, weight: .semibold))
                            .padding(.horizontal, 5)
                            .padding(.vertical, 1.5)
                            .liquidGlassPill(cornerRadius: 4)

                        if !video.ownerName.isEmpty {
                            Text(video.ownerName).lineLimit(1)
                            Text("·")
                        }
                        Text("时长 \(formatDuration(video.duration))")
                    }
                    .font(.system(size: 10.5))
                    .foregroundStyle(.secondary)
                }

                Spacer(minLength: 8)

                Button {
                    triggerDownload(for: video)
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "arrow.down")
                            .font(.system(size: 11, weight: .semibold))
                        Text(selectedPageIDs.count > 1 ? "下载 (\(selectedPageIDs.count))" : "下载")
                            .font(.system(size: 11.5, weight: .semibold))
                    }
                    .foregroundStyle(Color(nsColor: .windowBackgroundColor))
                    .padding(.horizontal, 12)
                    .frame(height: 30)
                    .liquidGlassPill(cornerRadius: 8, isProminent: true)
                }
                .buttonStyle(.plain)
                .disabled(selectedQuality == nil || selectedPageIDs.isEmpty)
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 10)

            Divider().opacity(0.35)

            // 画质选择行
            HStack(spacing: 8) {
                Text("画质")
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(.tertiary)
                    .frame(width: 26, alignment: .leading)

                if isLoadingQualities {
                    ProgressView().controlSize(.mini)
                    Spacer()
                } else {
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 6) {
                            ForEach(qualityOptions) { option in
                                let isSelected = selectedQuality == option
                                Button {
                                    if option.requiresAuth {
                                        showAuthPopover = true
                                    } else {
                                        selectedQuality = option
                                    }
                                } label: {
                                    HStack(spacing: 4) {
                                        if option.requiresAuth {
                                            Image(systemName: "lock.fill")
                                                .font(.system(size: 8))
                                                .foregroundStyle(.tertiary)
                                        } else {
                                            Circle()
                                                .fill(isSelected ? Color(nsColor: .windowBackgroundColor) : Color.primary.opacity(0.3))
                                                .frame(width: 5, height: 5)
                                        }

                                        Text(option.label)
                                            .font(.system(size: 10.5, weight: isSelected ? .semibold : .regular))
                                            .foregroundStyle(
                                                isSelected
                                                    ? Color(nsColor: .windowBackgroundColor)
                                                    : (option.requiresAuth ? .secondary : .primary)
                                            )
                                    }
                                    .padding(.horizontal, 9)
                                    .padding(.vertical, 4.5)
                                    .liquidGlassPill(cornerRadius: 6, isSelected: isSelected)
                                }
                                .buttonStyle(.plain)
                                .help(option.detailTooltip)
                            }
                        }
                    }
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)

            // 多分集选择行
            if video.pages.count > 1 {
                Divider().opacity(0.35)
                HStack(spacing: 8) {
                    Button {
                        if selectedPageIDs.count == video.pages.count {
                            if let first = video.pages.first {
                                selectedPageIDs = [first.cid]
                            }
                        } else {
                            selectedPageIDs = Set(video.pages.map(\.cid))
                        }
                    } label: {
                        Text(selectedPageIDs.count == video.pages.count ? "单选" : "全选")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(.secondary)
                            .frame(width: 26, alignment: .leading)
                    }
                    .buttonStyle(.plain)
                    .help("点击全选或恢复单集选择")

                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 6) {
                            ForEach(video.pages) { page in
                                let isSelected = selectedPageIDs.contains(page.cid)
                                Button {
                                    handlePageSelection(page, in: video)
                                } label: {
                                    Text("第\(page.page)集")
                                        .font(.system(size: 10, weight: isSelected ? .semibold : .regular))
                                        .foregroundStyle(isSelected ? Color(nsColor: .windowBackgroundColor) : .secondary)
                                        .padding(.horizontal, 8)
                                        .padding(.vertical, 4)
                                        .liquidGlassPill(cornerRadius: 6, isSelected: isSelected)
                                }
                                .buttonStyle(.plain)
                                .help(page.part)
                            }
                        }
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 8)
            }
        }
    }

    // MARK: - 3. 下载队列栏目 (Liquid Glass)

    private var taskGroupCard: some View {
        ZStack {
            if downloadManager.tasks.isEmpty {
                VStack(spacing: 8) {
                    BiliTVIcon(size: 28)
                        .foregroundStyle(.quaternary)
                    Text("暂无下载任务")
                        .font(.system(size: 11))
                        .foregroundStyle(.quaternary)
                }
            } else {
                ScrollView {
                    LazyVStack(spacing: 0) {
                        ForEach(Array(downloadManager.tasks.enumerated()), id: \.element.id) { index, item in
                            TaskRowView(
                                item: item,
                                onTogglePause: { downloadManager.togglePauseResume(item) },
                                onRetry: { downloadManager.retry(item) },
                                onRemove: { downloadManager.remove(item) }
                            )
                            if index < downloadManager.tasks.count - 1 {
                                Divider()
                                    .padding(.leading, 30)
                                    .opacity(0.3)
                            }
                        }
                    }
                }
                .clipShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .liquidGlassSection(cornerRadius: 14)
    }

    // MARK: - 4. 底部状态栏

    private var bottomStatusBar: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(Color.primary.opacity(sessdata.isEmpty ? 0.3 : 0.85))
                .frame(width: 5, height: 5)

            if let info = accountInfo {
                Text(info.isVIP ? "已登录：\(info.uname)（大会员）" : "已登录：\(info.uname)")
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(.secondary)
            } else {
                Button {
                    showAuthPopover = true
                } label: {
                    Text("未登录（点击扫码）")
                        .font(.system(size: 10, weight: .medium))
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
            }

            Text("·")
                .foregroundStyle(.quaternary)

            Text("保存至：\(downloadManager.downloadDirectory.lastPathComponent)")
                .font(.system(size: 10))
                .foregroundStyle(.tertiary)
                .lineLimit(1)

            Spacer()

            if downloadManager.tasks.contains(where: {
                if case .completed = $0.status { return true }
                return false
            }) {
                Button {
                    downloadManager.clearCompleted()
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "trash")
                            .font(.system(size: 9.5))
                        Text("清理已完成")
                            .font(.system(size: 10))
                    }
                    .foregroundStyle(.secondary)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .liquidGlassPill(cornerRadius: 5)
                }
                .buttonStyle(.plain)
            }

            Button {
                showEasterEggPopover.toggle()
            } label: {
                Circle()
                    .fill(Color.primary.opacity(0.85))
                    .frame(width: 6, height: 6)
                    .padding(4)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .popover(isPresented: $showEasterEggPopover, arrowEdge: .top) {
                VStack(alignment: .leading, spacing: 6) {
                    Text("作者：Eric_Wu")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(.primary)
                    Text("Eric与Eva认识\(friendshipDays)天，我们是永远的最好的朋友！")
                        .font(.system(size: 12))
                        .foregroundStyle(.secondary)
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 12)
            }
        }
    }

    private var friendshipDays: Int {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone.current
        let startComponents = DateComponents(year: 2024, month: 1, day: 30)
        guard let startDate = calendar.date(from: startComponents) else { return 1012 }
        let todayStart = calendar.startOfDay(for: Date())
        return max(0, calendar.dateComponents([.day], from: startDate, to: todayStart).day ?? 1012)
    }

    // MARK: - Actions

    private func tryInspectClipboardOnStartup() {
        guard urlInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              let raw = NSPasteboard.general.string(forType: .string) else { return }
        let clip = BiliAPIService.sanitizeRawInput(raw)
        guard !clip.isEmpty else { return }

        let lower = clip.lowercased()
        let isBili = lower.contains("bilibili.com/")
            || lower.contains("b23.tv/")
            || lower.contains("bili2233.cn/")
            || BiliAPIService.shared.extractBVID(from: clip) != nil
        let isYT = YouTubeAPIService.shared.isYouTubeInput(clip)
            && (lower.contains("youtube.com") || lower.contains("youtu.be"))

        if isBili || isYT {
            urlInput = clip
            resolveInput()
        }
    }

    private func applyQualityOptions(_ options: [BiliQualityOption]) {
        qualityOptions = options
        if let prev = selectedQuality,
           let matched = options.first(where: { !$0.requiresAuth && $0.qn == prev.qn && $0.isAudioOnly == prev.isAudioOnly }) {
            selectedQuality = matched
            return
        }
        selectedQuality = options.first(where: { !$0.isAudioOnly && !$0.requiresAuth })
            ?? options.first(where: { !$0.requiresAuth })
            ?? options.first
    }

    private func handlePageSelection(_ page: BiliPage, in video: BiliVideoInfo) {
        if selectedPageIDs.contains(page.cid) {
            if selectedPageIDs.count > 1 {
                selectedPageIDs.remove(page.cid)
            }
        } else {
            selectedPageIDs.insert(page.cid)
        }

        if selectedPageIDs.count == 1,
           video.platform == .bilibili,
           let activeCid = selectedPageIDs.first,
           let activePage = video.pages.first(where: { $0.cid == activeCid }) {
            isLoadingQualities = true
            Task {
                if let opts = try? await BiliAPIService.shared.fetchQualityOptions(
                    bvid: activePage.bvid ?? video.bvid,
                    cid: activePage.cid,
                    sessdata: sessdata,
                    epId: activePage.epId
                ) {
                    await MainActor.run {
                        self.applyQualityOptions(opts)
                        self.isLoadingQualities = false
                    }
                } else {
                    await MainActor.run {
                        self.isLoadingQualities = false
                    }
                }
            }
        }
    }

    private func verifyAccountStatus() {
        let currentCookie = sessdata.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !currentCookie.isEmpty else {
            accountInfo = nil
            return
        }

        Task {
            switch await BiliAPIService.shared.checkAccountInfo(sessdata: currentCookie) {
            case .loggedIn(let verified):
                await MainActor.run {
                    self.accountInfo = verified
                }
            case .loggedOut:
                await MainActor.run {
                    self.accountInfo = nil
                    self.sessdata = ""
                    UserDefaults.standard.removeObject(forKey: "Bssist.sessdata")
                }
            case .networkError:
                // Keep saved sessdata on transient network errors
                break
            }
        }
    }

    private func resolveInput() {
        let query = urlInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !query.isEmpty else { return }

        isResolving = true
        errorMessage = nil

        Task {
            do {
                if YouTubeAPIService.shared.isYouTubeInput(query) {
                    let (info, options) = try await YouTubeAPIService.shared.resolveVideoAndQualities(from: query)
                    let defaultPage = info.pages[info.defaultPageIndex]
                    await MainActor.run {
                        withAnimation(.easeOut(duration: 0.15)) {
                            self.currentVideo = info
                            self.selectedPageIDs = [defaultPage.cid]
                            self.qualityOptions = options
                            self.selectedQuality = options.first(where: { !$0.isAudioOnly }) ?? options.first
                            self.isResolving = false
                            self.isLoadingQualities = false
                        }
                    }
                    return
                }

                let info = try await BiliAPIService.shared.resolveVideoInfo(from: query, sessdata: sessdata)
                let defaultPage = info.pages[info.defaultPageIndex]
                await MainActor.run {
                    withAnimation(.easeOut(duration: 0.15)) {
                        self.currentVideo = info
                        self.selectedPageIDs = [defaultPage.cid]
                        self.isResolving = false
                        self.isLoadingQualities = true
                    }
                }

                let options = try await BiliAPIService.shared.fetchQualityOptions(
                    bvid: defaultPage.bvid ?? info.bvid,
                    cid: defaultPage.cid,
                    sessdata: sessdata,
                    epId: defaultPage.epId
                )

                await MainActor.run {
                    self.applyQualityOptions(options)
                    self.isLoadingQualities = false
                }
            } catch {
                await MainActor.run {
                    self.isResolving = false
                    self.isLoadingQualities = false
                    self.errorMessage = error.localizedDescription
                }
            }
        }
    }

    private func refreshCurrentVideoQualities() {
        guard let info = currentVideo, info.platform == .bilibili else { return }
        let activeCid = selectedPageIDs.first
        let targetPage = info.pages.first(where: { $0.cid == activeCid }) ?? info.pages[info.defaultPageIndex]
        isLoadingQualities = true
        Task {
            if let options = try? await BiliAPIService.shared.fetchQualityOptions(
                bvid: targetPage.bvid ?? info.bvid,
                cid: targetPage.cid,
                sessdata: sessdata,
                epId: targetPage.epId
            ) {
                await MainActor.run {
                    self.applyQualityOptions(options)
                    self.isLoadingQualities = false
                }
            } else {
                await MainActor.run {
                    self.isLoadingQualities = false
                }
            }
        }
    }

    private func triggerDownload(for video: BiliVideoInfo) {
        guard let baseQuality = selectedQuality, !baseQuality.requiresAuth else { return }
        let pagesToDownload = video.pages.filter { selectedPageIDs.contains($0.cid) }
        guard !pagesToDownload.isEmpty else { return }

        let singleReadyCid: Int? = pagesToDownload.count == 1 ? pagesToDownload.first?.cid : video.pages[video.defaultPageIndex].cid

        Task {
            for page in pagesToDownload {
                if video.platform == .youtube || page.cid == singleReadyCid {
                    await MainActor.run {
                        downloadManager.enqueue(info: video, page: page, quality: baseQuality)
                    }
                } else {
                    if let pageOptions = try? await BiliAPIService.shared.fetchQualityOptions(
                        bvid: page.bvid ?? video.bvid,
                        cid: page.cid,
                        sessdata: sessdata,
                        epId: page.epId
                    ) {
                        let matched = pageOptions.first(where: { !$0.requiresAuth && $0.id == baseQuality.id })
                            ?? pageOptions.first(where: { !$0.requiresAuth && $0.isAudioOnly == baseQuality.isAudioOnly && $0.qn == baseQuality.qn })
                            ?? pageOptions.first(where: { !$0.requiresAuth && $0.isAudioOnly == baseQuality.isAudioOnly })
                            ?? pageOptions.first(where: { !$0.requiresAuth })
                        if let matched {
                            await MainActor.run {
                                downloadManager.enqueue(info: video, page: page, quality: matched)
                            }
                        }
                    } else {
                        await MainActor.run {
                            downloadManager.enqueue(info: video, page: page, quality: baseQuality)
                        }
                    }
                }
            }

            await MainActor.run {
                withAnimation(.easeOut(duration: 0.15)) {
                    self.currentVideo = nil
                    self.urlInput = ""
                }
            }
        }
    }

    private func formatDuration(_ seconds: Int) -> String {
        let mins = seconds / 60
        let secs = seconds % 60
        if mins >= 60 {
            return String(format: "%d:%02d:%02d", mins / 60, mins % 60, secs)
        }
        return String(format: "%02d:%02d", mins, secs)
    }

    private func formatSpeed(_ bps: Double) -> String {
        guard bps > 0 else { return "0.0 MB/s" }
        let mb = bps / (1024 * 1024)
        if mb >= 1.0 {
            return String(format: "%.1f MB/s", mb)
        }
        return String(format: "%.0f KB/s", bps / 1024)
    }
}
