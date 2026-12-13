# Bssist

跨平台极简高清视频下载器（支持 **macOS 13+** 与 **Windows 10/11 / CrossOver**），支持 **哔哩哔哩 (Bilibili)** 与 **YouTube** 最高 **8K / 杜比视界 / HDR / 4K / 2K / 1080P60** 下载与无损混流。

## 核心特性
- **双平台视频解析（哔哩哔哩 & YouTube）**：
  - 哔哩哔哩：支持视频页链接、`BV` 号（含 64 位大 `cid` 新视频）、`av` 号、`b23.tv` / `bili2233.cn` 短链、番剧/电影（`ep` / `ss`）及多 P 分集批量选择。
  - YouTube：内置多客户端 InnerTube（`IOS` + `ANDROID_VR`）并发解析，支持 `watch`、`youtu.be`、`shorts`、`live` 及 `yt-dlp` 自动兜底。
- **Liquid Glass 极简视觉设计**：全简体中文界面，无多余色彩，采用 Shadowrocket 风格分组卡片、毛玻璃高光折射边框与抗锯齿矢量图标。
- **最高 8K 超清画质与内置扫码登录**：内置 WBI 签名、`buvid` 设备指纹与哔哩哔哩客户端扫码登录（支持手动粘贴 `SESSDATA` 凭据）。
- **自适应多路分片并发引擎**：根据体积自动切换 `10~16` 线程 HTTP `Range` 分片并发、优选镜像 CDN、绕过 YouTube `googlevideo.com` 单连接限速，支持无锁随机磁盘直写（macOS `pwrite` / Windows `RandomAccess`）与分片级断点续传。
- **零外部依赖无损 MP4 合成**：
  - **macOS**：原生 `AVFoundation` 直通混流 + 内置纯 Swift ISO-BMFF (`fMP4`) 双轨无损合成器（原生支持 2K/4K/8K `av01` AV1 / HEVC `hev1`→`hvc1` / AVC，无需预装 `ffmpeg`）。
  - **Windows / CrossOver**：内置纯 C# ISO-BMFF (`fMP4`) 双轨无损合成器（支持 AVC / HEVC / AV1），无需预装 `ffmpeg`。

## 安装包说明（Releases）
- **`Bssist.dmg`**：macOS 13+ 原生拖拽安装包（Universal / Apple Silicon）。
- **`Bssist-Setup.exe`**：Windows 10/11（x64）原生 NSIS 向导安装程序（内置完整运行库，同时完美兼容 macOS **CrossOver** 容器）。
- **`Bssist-Portable-x64.exe`**：Windows 单文件免安装便携版。
- **`Bssist-Windows-x64.zip`**：Windows 独立目录免解压版。

## 本地构建

### macOS
```bash
./build_app.sh
open Bssist.app
```

### Windows
```bat
cd Windows
build_windows.bat
```
