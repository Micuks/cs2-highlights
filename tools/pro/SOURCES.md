# CS2 职业选手热力图样本

此包包含 2026 年 3 月至 6 月的 130 场单图比赛，59 个系列赛，12 位选手共 326 份单图统计。不同选手可能在同一张图上交手。覆盖情况由各队实际出场和可校验的 Demo 决定。

- [OpenCS2 Dataset Demo](https://huggingface.co/datasets/blanchon/opencs2_dataset_demo) 由 Julien Blanchon 发布，[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)。使用 IEM Rio 2026、PGL Bucharest 2026 和 Digital Crusade DraculaN Season 6 的 58 张图。
- [CS2 Demos](https://huggingface.co/datasets/cs2povarchive/cs2-demos) 由 cs2povarchive 发布，[Apache 2.0](https://www.apache.org/licenses/LICENSE-2.0)。使用 CS Asia Championships 2026 和 IEM Cologne Major 2026 的 72 张图。附带许可全文。
- 使用 [CS Demo Analyzer 1.16.2](https://github.com/akiver/cs-demo-analyzer/tree/v1.16.2) 提取坐标和时间。此包为二次计算的统计结果。未附赛事录像、完整 Demo、音频、雷达图、原始账号或聊天。

本项目按赛事地图、选手标识摘要、昵称与所属队伍选择样本。只取可独立验证完整比分的单文件，对齐冻结结束、死亡与回合结束。存活时间按 8 Hz 采样间隔积分，按位置、阵营和回合阶段汇总。计时的平面坐标按 8 游戏单位量化，击杀与死亡保留事件坐标。每个选手每张图单独压缩。

sources.json 列出原始数据集、文件路径、大小、SHA-256、HLTV 系列赛编号、地图、比分（低到高）与入选选手。日期只使用月份。catalog.json 的日期统一用当月第一天编码，仅供按月显示。样本 ID 为 SHA-256 对 UTF-8 文本 `pro-v1/<编号>-<地图代号>` 的大写十六进制摘要。

样本截止于上述赛事。对局环境、角色和版本有差异，位置分布重合率只反映当前地图和筛选下的空间分布。

## FACEIT 战绩快照

2026-12-28 采集 [donk666](https://faceitanalyser.com/matches/donk666/cs2)、[ZywOo](https://faceitanalyser.com/matches/ZywOo/cs2)、[m0NESY](https://faceitanalyser.com/matches/m0NESY/cs2)、[ropz](https://faceitanalyser.com/matches/ropz/cs2) 和 [sh1ro](https://faceitanalyser.com/matches/sh1ro/cs2) 各自最近一页的公开战绩。按 Steam 身份核实，选取官方 5v5 和 Challenger Queue，按地图统计胜局、击杀和死亡。共 199 条选手记录，涉及 198 个房间。不同人的活跃程度差别很大，ropz 的 5 场均在 2025 年。包内只含汇总，没有天梯回放坐标，未计入上述 326 份正式赛统计。
