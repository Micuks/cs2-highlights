# CS2 Highlights 使用指南

## 运行条件

- Windows 11 x64，Steam 安装的 CS2，支持 AMD AMF H.264 和视频处理的 Radeon 驱动。NVIDIA 和 Intel 编码器尚未接入。
- 安装 [.NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) 的 **.NET Desktop Runtime** 和 **ASP.NET Core Runtime**，均选 Windows x64。运行 `dotnet --list-runtimes` 应能看到 8.x 的 Microsoft.WindowsDesktop.App、Microsoft.AspNetCore.App 和 Microsoft.NETCore.App。
- Windows 的“视频”文件夹所在磁盘需保留超过 8 GiB 可用空间。程序会跳过空间不足时的新采集或写入，不清理旧片。
- 运行目录须允许当前用户写入。下载包不含 FFmpeg。首次准备需要网络，也可以提供已下载的匹配版本。

## 安装

1. 关闭 CS2。在 [Releases](https://github.com/Micuks/cs2-highlights/releases/latest) 下载 `CS2Highlights-win-x64.zip` 和 `SHA256SUMS`。用 `Get-FileHash .\CS2Highlights-win-x64.zip -Algorithm SHA256` 与校验文件中的 ZIP 摘要比对。
2. 把压缩包内的 `CS2Highlights` 文件夹解压到准备长期保留的地方。在包含 `CsHighlights.exe` 的文件夹中打开 Windows PowerShell。脚本未签名，请先检查来源和内容。若设备限制脚本执行，请遵循本机策略。
3. 用当前游戏账号执行以下命令。每步成功后再执行下一步。

```powershell
.\Get-FFmpeg.ps1
.\Install.ps1 -CheckOnly
.\Install.ps1 -DesktopShortcut
```

- 安装脚本会检查 Steam 游戏库。若无法唯一定位游戏，在检查和安装两条命令上都追加 `-GameRoot`，传入 Steam 中“浏览本地文件”打开的文件夹，该目录应包含 `game\bin\win64\cs2.exe`。例如，在已打开该目录的 PowerShell 中可用 `$game = (Get-Location).Path` 记录路径，切回程序目录后运行 `.\Install.ps1 -GameRoot $game -CheckOnly`。
- 不需要桌面入口时省略 `-DesktopShortcut`。也可以稍后运行 `.\PlayerShortcut.ps1`。
- FFmpeg 下载失败时，从 [GyanD 9.1](https://github.com/GyanD/codexffmpeg/releases/tag/9.1) 选择 `ffmpeg-9.1-essentials_build.zip`。解压后运行 `.\Get-FFmpeg.ps1 -FfmpegPath "解压目录\bin\ffmpeg.exe"`。脚本核验固定的可执行文件 SHA-256。其他构建即使同名也不会被接受。
- 安装会注册当前用户的登录任务 `CS2Highlights`，启动录制器，并在游戏的 `game\csgo\cfg` 中新增独立的 `gamestate_integration_localhighlights.cfg`。已存在的同名文件、任务或被占用的端口会阻止安装。请使用对应旧版本的停用脚本解除冲突，勿直接覆盖。
- 启动 CS2 后进入正式比赛。安装时已经运行的游戏需要正常退出再打开。不要移动已注册的程序目录。

## 日常使用

| 操作 | 方法 |
| --- | --- |
| 查看状态 | 回到游戏前台看顶部中央。绿灯待命，红灯正在编码，黄色等待数据或提示故障，灰色已关闭 |
| 暂停或恢复录制 | Ctrl + Alt + F9，或按 Esc 后将鼠标移到顶部中央，点击右侧开关 |
| 回看 | 在局末播放器中点回合缩略图，或打开桌面入口、`player\HighlightsPlayer.exe` |
| 播放控制 | 空格播放或暂停，左右方向键快退或快进 5 秒，M 静音，F 全屏 |
| 切换页面 | Ctrl + Tab 切换播放和历史，Esc 可关闭弹层、退出全屏或从历史返回 |
| 分享 | 选整局或某个回合，再复制视频文件或选择 Windows 分享。对方无法用你的本机路径访问视频 |
| 调整自动打开 | 点右上角齿轮，可选每局结束后、仅有集锦时、仅手动打开 |

录制开关会记住上次选择。关闭后停止采集并清空未达标缓存，已经达标的片段会尽量保存。程序仍接收当前游戏状态，以便识别新回合和基线。对局结束时若开关仍关闭，播放器不会自动出现。

成片保存在当前用户的 **视频 → CS2 Highlights** 目录。MP4 旁的同名 JSON 保存回合和击杀时间轴，移动时请一起保留。文件名末尾的 `4K_2R` 表示最高四杀、两个达标回合。单回合导出在“片段”子目录。录制器在 `.work` 临时保存已选中的媒体，封装失败时可能留下待恢复的素材。

**公开分享前检查画面和音频。** 正常成片可包含昵称、聊天、队友语音和武器铭牌。播放器静音只影响回放。仓库中的演示视频另行脱敏，软件不会自动遮挡这些信息。

## 如何判断是否正常

- 顶部一直黄色时，先检查游戏是否在安装后重新启动，录制器是否运行，再尝试无边框窗口。用 `Get-ScheduledTask -TaskName CS2Highlights` 查看登录任务。
- 在程序目录运行 `Get-Content .\events.log -Tail 40`。依次查看 `Received GSI`、`Live match`、`Hardware capture ready`、`WASAPI process loopback ready`、`Qualified round`、`Saved round` 和 `Ready`。没有三杀时不会生成视频。若视频静音，检查 WASAPI 相关日志。
- 只有局末确认、持续返回菜单或退出游戏后才尝试自动打开。遇到状态不确定的情况，请从历史页回看。播放器错误见 `player.log`。
- 反馈问题时仅贴必要的脱敏日志片段。不要上传 `install.json`、`route.txt`、游戏 GSI 配置、整个安装目录或未经检查的录像。

## 停用和删除

关闭游戏及播放器，等待视频导出完成。在原安装目录执行以下命令。

```powershell
.\Disable.ps1 -CheckOnly
.\Disable.ps1
```

脚本先检查任务归属和安装时记录的文件哈希，再移除登录任务、本工具的 GSI 文件和安装状态。若提示配置已改动，请先对照自己的修改。停用会保留播放器、开关偏好、快捷方式和录像。需要完全移除时再删除程序目录和快捷方式。恢复使用时重新运行安装命令。

<a id="build"></a>
## 从源码构建和验证

Windows 用户安装 .NET 8 SDK 后，在源码根目录运行 `.\Build.ps1`。默认生成到 `$env:LOCALAPPDATA\CS2Highlights`，可用 `-Destination` 指定新目录，或用 `-FfmpegPath` 指定已下载的可执行文件。构建不会写入游戏配置。进入输出目录后从安装预检那步继续。

Linux 交叉构建使用 .NET 8 SDK、Bash、C 编译器、带 libx264 的 FFmpeg、ffprobe 和 zip。首次还原需要访问 NuGet。

```bash
tests/run.sh
tests/native-player.sh
tools/package.sh
```

第一项使用合成数据测试回合识别、缓存、门控、音频接口与导出。第二项生成测试用播放器和样例。第三项在 `dist` 生成 Windows 压缩包，不包含 FFmpeg、录像、配置或调试符号。

如需验证 Windows 播放器，可将 `.cache/native-sample` 中的 MP4 与 JSON 复制到一次性测试安装的 `player\fixture`，准备好 FFmpeg，退出游戏后在登录用户会话运行 `player\HighlightsPlayer.exe --sample`。该模式会在 fixture 中生成截图，只应传入测试素材。

### 第三方组件

播放器使用 [Microsoft.Windows.SDK.NET.Ref](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref/10.0.19041.31) 提供的 Microsoft.Windows.SDK.NET.dll、WinRT.Runtime.dll，参见 [Windows SDK 条款](https://aka.ms/WinSDKLicenseURL)。录制器通过独立的 [FFmpeg](https://ffmpeg.org/) 进程采集和封装。自动下载时会在本机保留相应构建的 LICENSE 和 README.txt。游戏名称与画面归各自权利人所有，本项目为独立开发的工具。
