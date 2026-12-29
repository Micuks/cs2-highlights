# CS2 Highlights · 精彩时刻

**打完一局，直接回看你的三杀、四杀和五杀。** 游戏中自动记录第一视角，局末把达标回合合成一个 MP4。新对局无需下载 Demo，也不用重放整局。

[**下载 Windows x64 版**](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/CS2Highlights-win-x64.zip)　·　[安装指南](USAGE.md)　·　[五杀原声样片 · 1080p60](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/dust-ii-ace-1080p60-audio.mp4)　·　[版本说明与校验值](https://github.com/Micuks/cs2-highlights/releases/tag/v0.2.0)

[![播放页。左侧按回合选片，时间轴红点标出每次击杀](assets/layout.png)](assets/layout.png)

在左侧点回合，或沿时间轴的红点找击杀。按 **L** 打开选集，按 **Ctrl 或 Alt 加 ← / →** 切换整集，按 **Shift 加 ← / →** 切换同一局的回合。

| [选集与连续播放](assets/episodes.png) | [分享整局或单个回合](assets/share.png) |
| --- | --- |
| [![播放时展开选集](assets/episodes.png)](assets/episodes.png) | [![复制视频、调用 Windows 分享或复制本地路径](assets/share.png)](assets/share.png) |

## 沙二 · AK-47 五杀

[![点击下载带游戏原声的完整五杀视频，动图展示最后两次击杀](assets/demo.webp)](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/dust-ii-ace-1080p60-audio.mp4)

[**下载游戏原声版 MP4** · 17.4 秒 · 1080p60 · 48 kHz 立体声](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/dust-ii-ace-1080p60-audio.mp4)

上方动图无声，点击下载 MP4 可听到这局的 AK 连射、脚步和下包播报。公开样片单独压低了队友语音，遮住了昵称和击杀栏。日常录制保留游戏原声和 HUD，分享前请检查聊天和队友语音。

## 快速开始

需要 **Windows 11 x64**、支持 AMD AMF 硬编的 **Radeon** 显卡，以及 [.NET 8 Desktop Runtime 和 ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 的 x64 版本。当前仅支持 AMD 编码器。

关闭 CS2，解压主程序。在包含 `CsHighlights.exe` 的目录打开 PowerShell，检查脚本后逐条运行。

```powershell
.\Get-FFmpeg.ps1
.\Install.ps1 -CheckOnly
.\Install.ps1 -DesktopShortcut
```

第一条下载并校验 FFmpeg。第二条检查环境，通过后再执行第三条。安装完成后正常启动 CS2，Steam 和完美世界平台均可使用。已有旧版请先看[升级步骤](USAGE.md#从-v010-升级)。

### 进游戏后怎么看录制状态？

看游戏窗口的**顶部正中央**。第一次显示时会短暂展开，通常约 4 秒，随后只留一条细色线。在游戏菜单里把鼠标移到色线上即可展开。切回桌面后自动隐藏。

[![悬浮条的四种状态。每种状态下方是平时实际看到的小色线](assets/notch.png)](assets/notch.png)

绿灯待命，红灯表示正在编码，黄色表示等待数据或异常，灰色表示已关闭。**Ctrl + Alt + F9 会切换录制开关**，查看状态无需按快捷键。独占全屏可能遮挡悬浮条。

### 什么样的击杀会留下来？

只看本人同一回合内的击杀，达到三杀就保留，击杀之间可以相隔很久。每次击杀前留约 5 秒、后留约 3 秒，重叠区间自动合并。文件保存在 Windows 的「视频 → CS2 Highlights」，同名 JSON 记录回合和击杀位置。

## 集锦和原片分开看

安装可选的 [History.zip](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/History.zip) 后，退出游戏、接通电源且负载较低时，后台会保留原片，另做原声精剪和节奏版。节奏版轮换六首原创配乐，按击杀卡点，在转场处加入轻微动态模糊。只做自动剪辑无需 CS Demo Manager。[启用自动剪辑](USAGE.md#可选包)

[![集锦页。按生成时间或对局时间连续浏览，右上角音符表示有节奏版](assets/gallery.png)](assets/gallery.png)

**集锦**按生成时间或对局时间排序，可筛选 3K、4K、5K+。**历史对局**保留原片，支持列表和网格两种视图。点列表中的回合号可以直接跳到那一段。

[![历史对局列表。按地图、时间、最高击杀和回合查找原片](assets/history.png)](assets/history.png)

### 完美老对局还能补吗？

连接自己的完美账号后，历史任务会核对近三个月的战报，尝试下载可用的 Demo。Demo 不可用时，还会查找本人的「完美时刻」。平台有时只保留一局中的一个回合，播放器会标明还缺几回合。

- **有短片**就能用对应回合补集锦，清晰度取决于平台片源。
- **只有 Demo**可以分析击杀和站位。公开版 v0.2.0 不会自动启动 CS2 回放录制。
- **只有战报**可以确认连杀次数，无法还原第一视角画面。集锦数量因此可能少于战报中的达标局数。

在线同步需要完整历史模式和单独的运行环境。自动下载的 Demo 缓存默认保留三个月，未成片的达标对局默认受保护。[配置完美同步与缓存](USAGE.md#可选包)

## 热力图 · 和职业选手对比

[![沙二停留热力图。左侧是个人样本，右侧是 ZywOo 的正式赛样本](assets/heatmap.png)](assets/heatmap.png)

按地图查看击杀、死亡和停留时间，可筛选阵营、回合阶段和楼层。新 Demo 解析完成后，统计会增量更新。

安装 [ProHeat.zip](https://github.com/Micuks/cs2-highlights/releases/download/v0.2.0/ProHeat.zip) 后，可与 ZywOo、donk、m0NESY 等选手并排对比。v0.2.0 的离线包收录了 12 位选手的 326 份正式赛单图统计。年度前五的 FACEIT 天梯战绩单独展示，快照不含位置坐标。[热力图说明与样本范围](docs/heatmaps.md)

## 录制与隐私

- CS2 Game State Integration 只向本机 `127.0.0.1:38573` 发送状态。工具不注入游戏进程，不修改启动参数。断线、状态合并上报或旁观切换可能影响击杀标记。
- Windows Graphics Capture 只采集 CS2 窗口。WASAPI 只采集游戏进程声音，包括游戏内语音。工具不采集整个桌面，不打开麦克风，也不会自动上传视频。
- 游戏中使用内存滚动缓存，目标为 AMD AMF H.264、1080p60、12 Mbit/s。硬编失败会停止采集。帧率开销取决于显卡负载、驱动和窗口模式。
- 播放器使用 WPF 与 Windows 媒体组件，无需 Electron。上图取自 v0.2.0 客户端的离屏演示会话。列表日期已替换，播放区使用同一对局对应时刻的脱敏视频帧，热力图展示本机样本。

[完整使用指南](USAGE.md) · [从源码构建和验证](USAGE.md#build) · [问题反馈](https://github.com/Micuks/cs2-highlights/issues)
