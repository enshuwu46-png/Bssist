# Bssist

基于 SwiftUI 与 Liquid Glass 视觉设计的 macOS 13+ 原生哔哩哔哩 & YouTube 视频下载器。

## 功能特性
- **双平台支持（哔哩哔哩 & YouTube）**：自动识别 B 站链接 / `BV` / `av` / `b23.tv` 与 YouTube 链接 / Shorts / 视频 ID。
- **Liquid Glass 极简界面**：全简体中文界面，调用原生 `GlassEffectContainer` / `.glassEffect` 液态玻璃卡片与交互按钮，采用 Shadowrocket 分组式布局。
- **最高支持 8K / 杜比视界 / HDR / 4K / 2K / 1080P60**：内置 B 站 WBI 签名与扫码登录，以及 YouTube 多客户端 InnerTube 高清流解析。
- **多路分片并发加速**：10 路 HTTP `Range` 分片并发、绕过 YouTube `googlevideo.com` 单连接限速与 B 站 P2P 限速，配合无锁 POSIX `pwrite` 磁盘直写。
- **分片级断点暂停与恢复**：支持单任务及全局暂停/继续，精确记录已完成的 `2 MB` 分片，恢复时零重复下载。
- **零外部依赖无损混流**：基于 macOS 原生 `AVFoundation` 直通合成 `.mp4`（含 4K/8K HEVC `hev1` 至 `hvc1` 头部修正）。

## 构建与运行

```bash
./build_app.sh
open Bssist.app
```
