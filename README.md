<p align="center">
  <img src="img/icon.png" alt="WallpaperDownloader" width="128">
</p>

<h1 align="center">WallpaperDownloader</h1>

<p align="center">
  面向 Wallpaper Engine 创意工坊（Steam App ID <code>431960</code>）的 Windows 桌面下载工具<br>
  <sub>简体中文 · <a href="README.en.md">English →</a></sub>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet" alt=".NET 10">
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6?style=flat-square&logo=windows" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/license-LGPL--2.1--or--later-blue?style=flat-square" alt="License: LGPL-2.1-or-later">
  <img src="https://img.shields.io/badge/SteamKit2-3.4.0-1B2838?style=flat-square&logo=steam" alt="SteamKit2 3.4.0">
  <img src="https://img.shields.io/badge/UI-WPF--UI%204.3-0078D4?style=flat-square" alt="WPF-UI 4.3">
</p>

---

## 简介

**WallpaperDownloader** 是一款基于 C# / WPF 的开源 Windows 桌面应用，专注解决一个问题：**在不需要安装 Steam 客户端和 SteamCMD 的前提下，从 Wallpaper Engine 创意工坊（Steam App ID `431960`）浏览、搜索、下载并管理壁纸项目**。

应用通过 [SteamKit2](https://github.com/SteamRE/SteamKit) 直接与 Steam 网络通信，支持手机扫码登录、账号许可验证、创意工坊浏览与多维筛选、可恢复下载队列、本地媒体预览以及 Scene 壁纸内嵌资源的提取。整个流程不依赖、也不启动 Steam、SteamCMD 或 Wallpaper Engine 客户端。

## 预览

| 创意工坊搜索与多维筛选 | 设置、账号与下载目录 |
| :---: | :---: |
| ![搜索与筛选](img/筛选.png) | ![设置与账号登录](img/steam扫码登录页面.png) |

> 截图说明：左侧为「发现」页面的关键词搜索与筛选面板；右侧为「设置」页面，包含 Steam 账号状态、下载目录、窗口主题、已下载分页与存储策略。

## 功能特性

- **简体中文 WPF-UI Fluent 界面**：支持系统、浅色和深色主题自适应。
- **创意工坊搜索**：普通与精准短语模式，可组合热门/最新排序、时间、壁纸类型、分辨率、题材、年龄分级筛选；筛选状态自动持久化。
- **Steam 手机扫码登录**：不提供密码输入框，凭据流经 Steam 官方二维码协议。
- **本地令牌加密**：刷新令牌使用 Windows DPAPI `CurrentUser` 加密存储，退出账号时清除。
- **所有权验证**：登录后校验账号是否拥有 Wallpaper Engine；无许可账号仍可浏览，但不能下载。
- **可恢复下载队列**：单任务队列，默认 4 个 Steam CDN 分块并行；支持暂停、继续、取消、失败重试、跨启动续传与更新检查。
- **完整性校验**：分块 Adler32 + 最终文件 SHA-1；校验通过后才替换旧版本；按文件哈希复用未变化文件。
- **本地媒体预览**：图片、GIF 动画和 Windows 可解码视频可直接预览；GIF 缩略图自动播放。
- **Scene 壁纸资源提取**：通过内置 [RePKG](https://github.com/notscuffed/repkg) 提取场景内嵌图片、视频与纹理到项目内 `pkg提取` 文件夹。
- **回收站集成**：「已下载」页面支持将整个项目移入 Windows 回收站，并同步清理任务记录。
- **存储策略**：缩略图缓存默认 512 MB，设置页可调整容量与并行分块数（1–16）。缓存按访问时间定期清理，单张预览最多 32 MB。设置、队列与本地索引使用原子 JSON 写入。

## 0.2.0 操作提示

- **发现**：点击「应用」后筛选才生效。按 Esc 可先关闭筛选面板，再关闭详情并回到原卡片。
- **下载任务**：在「失败」中按原因筛选，用 Ctrl 或 Shift 多选，也可全选当前列表后批量重试。会话不可用时，队列会等待登录和许可验证。移除任务会清理未完成的进度，已完成的壁纸文件会保留。
- **已下载**：按 Ctrl+F 搜索标题或工坊 ID，可按类型筛选、排序和跳页。视频预览支持暂停、拖动进度和静音。
- **设置**：选择下载目录后立即生效。其他改动可先撤销，点击「保存设置」后写入磁盘。

## 快速开始

1. 在 [Releases](../../releases) 页面下载最新的 `WallpaperDownloader-win-x64.zip` 并解压。
2. 双击 `WallpaperDownloader.exe`，首次运行按提示选择下载目录。
3. 在「发现」或「设置」中点击 **Steam 扫码登录**，用 Steam 手机应用扫描二维码并确认。
4. 登录成功后即可浏览、搜索并下载创意工坊内容。
5. 完成内容保存在 `<下载目录>\<壁纸名称>--<PublishedFileId>`。

> 应用数据存储在 `%LOCALAPPDATA%\WallpaperDownloader`；下载与媒体提取的阶段文件保存在下载根目录的隐藏目录 `.wallpaper-downloader` 中。

### 更新与备份

使用「已下载」中的更新按钮会沿用所选项目的目录，即使工坊标题变更或已清空任务历史。更新时，若旧项目含有额外文件（如自行保存的图片或提取结果）、文件大小或修改时间与索引不符，或无法确认原目录归属，将保留旧目录。可在 `<下载目录>\.wallpaper-downloader\<工坊 ID>\backup-*` 找回。取消任务会清理分块暂存目录，保留上述备份。备份不计入缩略图缓存，确认不再需要后可手动清理。

## 安全边界

- 仅请求当前 Steam 账号有权访问的内容，不绕过所有权或可见性限制。
- 拒绝绝对路径、`..` 路径跳转和符号链接清单项。
- 下载的 HTML、脚本和可执行文件**仅保存**，应用不会执行它们。
- PKG 提取前校验条目范围与路径，结果仅保留普通图片与视频；RePKG 组件使用固定版本和 SHA-256 校验。
- 二维码挑战地址、刷新令牌和认证数据不会写入应用日志。
- 本工具不订阅创意工坊项目、不向 Steam 或 Wallpaper Engine 注册文件，也不渲染 Scene / Web / Application 壁纸。

## 开发

**环境要求**：Windows 10 / 11 x64，.NET 10 SDK。

```powershell
# 还原依赖
dotnet restore WallpaperDownloader.sln

# 编译
dotnet build WallpaperDownloader.sln

# 运行测试
dotnet test WallpaperDownloader.sln

# 发布（自包含 win-x64，未裁剪，非单文件）
.\scripts\publish.ps1
```

**项目结构**：

- `src/WallpaperDownloader.Core` — 目录、认证、Steam CDN、下载与持久化。
- `src/WallpaperDownloader.App` — WPF-UI 桌面界面。
- `tests/WallpaperDownloader.Tests` — xUnit 样本解析与下载可靠性测试。

发布产物位于 `artifacts\WallpaperDownloader-win-x64\` 及其同名 ZIP；`SteamKit2.dll` 保持独立动态链接，符合 LGPL-2.1 的「动态链接例外」要求。

发布脚本先校验 RePKG、必需文件和 ZIP 内容，再替换产物，同时生成同名 .zip.sha256 文件。已有产物会移至 artifacts 下的 previous-* 目录。已还原依赖时可使用 -NoRestore。Windows CI 对推送和拉取请求执行还原、编译、测试和打包检查。

## 手工验收

以下步骤必须由拥有 Wallpaper Engine 的真实 Steam 账号完成：

- 扫码登录并确认许可状态正确显示。
- 下载一个小型公开壁纸，核对 `project.json` 与文件清单。
- 下载中强制关闭应用后重启，确认已完成分块不会重复请求。
- 在没有 .NET、Steam 和 SteamCMD 的 Windows 沙盒中运行发布包。
- 在 125% / 150% DPI 及常见分辨率下复查扫码窗口与真实媒体预览。

> Steam 社区浏览页不是稳定 API。页面结构变化时内置搜索可能暂时失效，但粘贴创意工坊链接或 ID 的入口仍然可用。Steam 协议变化后可能需要升级 SteamKit2。

## 许可

本项目以 **GNU Lesser General Public License v2.1 或更新版本（LGPL-2.1-or-later）** 发布，与核心依赖 [SteamKit2](https://github.com/SteamRE/SteamKit) 保持一致。完整许可文本见 [LICENSE](LICENSE)。

```
Copyright (c) 2026 fengmic
```

第三方组件及其许可详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 [licenses/](licenses/) 目录。Wallpaper Engine、Steam 及其商标归各自权利人所有，本项目与 Valve 或 Wallpaper Engine 开发者无隶属关系。

## 致谢

- [SteamKit2](https://github.com/SteamRE/SteamKit) — 强大的 .NET Steam 协议实现。
- [WPF-UI](https://github.com/lepoco/wpfui) — Fluent 风格的 WPF 控件库。
- [AngleSharp](https://github.com/AngleSharp/AngleSharp) · [QRCoder](https://github.com/Shane32/QRCoder) · [WpfAnimatedGif](https://github.com/XamlAnimatedGif/WpfAnimatedGif) · [protobuf-net](https://github.com/protobuf-net/protobuf-net) · [ZstdSharp](https://github.com/oleg-st/ZstdSharp) · [RePKG](https://github.com/notscuffed/repkg) · [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) — 优秀的基础库。

---

<p align="center">
  <sub>如果这个项目对你有帮助，欢迎点个 ⭐ Star 支持一下。</sub>
</p>
