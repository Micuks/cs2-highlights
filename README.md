# CS2 Highlights · 精彩时刻

![CS2 Highlights · Auto Clips · 3K+ · 1080p60](assets/banner.png)

**打完一局，三杀、四杀、五杀已经剪好。** 在自己的第一视角里回看整场高光，挑一回合发给朋友。无需下载、导入或回放 Demo。

[下载 Windows x64 版](https://github.com/Micuks/cs2-highlights/releases/latest/download/CS2Highlights-win-x64.zip) · [安装与使用](USAGE.md) · [观看三杀样片](https://github.com/Micuks/cs2-highlights/releases/download/v0.1.0/dust-ii-3k.mp4) · [版本说明与校验值](https://github.com/Micuks/cs2-highlights/releases/latest)

Local CS2 highlights for Windows 11 and AMD Radeon. Saves your 3K+ rounds to one MP4 per match, with a native Windows player and per-round export.

## v0.2.0

- **选集**　按 Ctrl 或 Alt 加 ← / → 切换整集。按 L 浏览缩略图，开启连续播放。Shift 加 ← / → 切换同一局里的回合。
- **[自动剪辑](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/History.zip)**　可选空闲任务保留原片，另做原声精剪与节奏版。六首原创配乐轮换，按击杀卡点。集锦连续滚动，历史支持列表和网格。
- **[热力图](docs/heatmaps.md)**　按地图比较击杀、死亡和停留。可选 [ProHeat.zip](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/ProHeat.zip) 收录 12 位选手的 326 份正式赛单图统计，另外提供年度前五的 FACEIT 战绩。天梯快照没有坐标。

[升级和可选包安装](USAGE.md#可选包) · [发布说明](https://github.com/Micuks/cs2-highlights/releases/tag/v0.2.0)

## 沙二 · 三杀

[![Dust II 实战三杀，点击下载 60 fps MP4](assets/demo.webp)](https://github.com/Micuks/cs2-highlights/releases/download/v0.1.0/dust-ii-3k.mp4)

[下载 8.35 秒的 60 fps MP4](https://github.com/Micuks/cs2-highlights/releases/download/v0.1.0/dust-ii-3k.mp4)。公开样片取自真实对局，另做了裁切、精剪和静音，右下角计数用于演示。日常录制保留 1080p 游戏画面和游戏声音。

## 快速开始

支持 **Windows 11 x64** 和可使用 AMD AMF 硬编的 Radeon 显卡。当前版本只接入 AMD 编码器。需安装 [.NET 8 的 Desktop Runtime 和 ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)，均选 Windows x64。

关闭 CS2。下载并解压 Windows 版，在解压后的 `CS2Highlights` 文件夹中打开 PowerShell，确认脚本内容后运行以下命令。

```powershell
.\Get-FFmpeg.ps1
.\Install.ps1 -CheckOnly
.\Install.ps1 -DesktopShortcut
```

第一条命令会下载并核验指定版本的 FFmpeg。第二条只检查环境。检查通过后再执行第三条。安装后正常开游戏，Steam 和完美世界平台均通过 CS2 本身的游戏状态接口识别。详见 [Usage](USAGE.md)，包含手动选择游戏目录、离线安装和停用步骤。

## 对局中

![顶部悬浮条的待命、录制、等待数据、关闭四种状态](assets/notch.png)

顶部正中的小色条显示录制状态。绿色待命，红色代表编码器正在出帧，黄色提示等待或异常，灰色表示已关闭。按 **Ctrl + Alt + F9** 快速开关，或按 Esc 放出鼠标，移到窗口正上方点击开关。

- 只认本人同一回合的三杀及以上。回合内的三次击杀相隔较远也算。
- 每次击杀前留约 5 秒，后留约 3 秒。合并重叠窗口，同一局的多个达标回合合成一个 MP4。
- 游戏中使用内存滚动缓存。只采集 CS2 窗口和进程播放的声音，包括游戏内语音。不会录入整个桌面或打开麦克风。视频保存在本机，工具不会自动上传。

## 局末回看

![原生集锦播放器](assets/layout.png)

**集锦播放** 按回合跳转，时间轴上的红点对应击杀。点击「打开文件位置」定位原片，也可以只导出当前回合。点「分享」可复制视频文件、本地路径，或调用 Windows 分享面板。

**历史对局** 按时间倒序显示每局最高击杀、回合、时长和大小。切到历史页会暂停视频，按 Esc 可回到原来的位置。新对局开始时播放器会自动退出。

| 历史对局 | 分享单回合或整局 |
| --- | --- |
| [![历史对局](assets/history.png)](assets/history.png) | [![分享面板](assets/share.png)](assets/share.png) |

以上为 v0.1.0 原生播放器截图，使用脱敏样片和测试数据生成。日期和历史列表仅作演示。

## 工作原理与边界

CS2 Game State Integration → 本机回合判定 → Windows Graphics Capture + WASAPI → AMD AMF H.264 → FFmpeg 封装 MP4 → WPF 播放器。

- 本机 GSI 接收端只监听 `127.0.0.1:38573`。工具不注入游戏进程、不更改启动参数。悬浮条为独立窗口，独占全屏下可能被遮挡。
- 击杀标记依赖游戏状态更新。断线、合并上报、旁观切换和录制中断可能导致标记重合或缺失。实时录制只依赖游戏状态。
- 硬编目标 1080p60、12 Mbit/s。硬编失败时停止采集，不回退 CPU 软编码。实际帧率开销取决于显卡负载、驱动和窗口模式。
- 播放器使用 WPF 与系统媒体组件。没有 Electron、WebView 或云端推理依赖。

[从源码构建和验证](USAGE.md#build) · [问题反馈](https://github.com/Micuks/cs2-highlights/issues)
