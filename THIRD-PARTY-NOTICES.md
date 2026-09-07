# Third-Party Notices

Wallpaper Downloader 使用以下第三方组件。发布包保留组件原始 DLL，不对 SteamKit2 进行静态合并或裁剪。

| Component | Version | License |
|---|---:|---|
| SteamKit2 | 3.4.0 | LGPL-2.1-or-later |
| AngleSharp | 1.7.1 | MIT |
| WPF-UI | 4.3.0 | MIT |
| CommunityToolkit.Mvvm | 8.4.2 | MIT |
| QRCoder | 1.8.0 | MIT |
| WpfAnimatedGif | 2.0.2 | Apache-2.0 |
| System.Security.Cryptography.ProtectedData | 10.0.1 | MIT |
| protobuf-net / protobuf-net.Core | 3.2.56 | Apache-2.0 |
| ZstdSharp.Port | 0.8.7 | MIT |
| System.IO.Hashing | 10.0.1 | MIT |
| RePKG | 0.4.0 | MIT |

WPF-UI 自身包含或派生自 VirtualizingWrapPanel、Microsoft Fluent UI System Icons、.NET WPF、Microsoft UI XAML 和 Segoe Fluent Icons Font。完整声明随附于 `licenses/WPF-UI-ThirdPartyNotices.txt`。

组件源码和许可：

- SteamKit2: <https://github.com/SteamRE/SteamKit>
- AngleSharp: <https://github.com/AngleSharp/AngleSharp>
- WPF-UI: <https://github.com/lepoco/wpfui>
- .NET Community Toolkit: <https://github.com/CommunityToolkit/dotnet>
- QRCoder: <https://github.com/Shane32/QRCoder>
- WpfAnimatedGif: <https://github.com/XamlAnimatedGif/WpfAnimatedGif>
- protobuf-net: <https://github.com/protobuf-net/protobuf-net>
- ZstdSharp: <https://github.com/oleg-st/ZstdSharp>
- RePKG: <https://github.com/notscuffed/repkg>

组件原始许可和第三方声明随附在 `licenses` 目录。RePKG 作为独立工具保存在 `tools/RePKG.exe`，应用仅以隐藏子进程方式调用，不进行静态合并。Apache License 2.0 文本见 <https://www.apache.org/licenses/LICENSE-2.0>，GNU LGPL 2.1 文本见 <https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html>。
