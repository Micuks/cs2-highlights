# 职业选手热力图私有服务

在 Linux 服务器上处理公开赛事回放。游戏电脑的历史任务从一个配对的 HTTPS 地址拉取目录和缺少的 Brotli 统计层。未提供配对文件时保持离线使用。播放器本身只读本地文件。

## 数据与边界

- 名次取自 [HLTV 年度榜](https://www.hltv.org/players/top20)。等第 1 至 5 名全部公布才换榜。保留过去入选选手的统计。已知选手须匹配账号摘要与昵称。新上榜选手需要在两个独立系列赛中匹配同一个公开账号、昵称和 HLTV 选手资料。
- 样本取自 [Snowbo 赛事回放](https://snowbo.cn/matches)和相应的 HLTV 单图技术统计。服务器只做匿名读取。遇到拒绝或限流会停止请求。这个服务用于个人分析。请遵守数据来源的使用条件，勿公开转发原始回放。
- 以 HLTV 系列赛编号、地图和选手去重。核对双方分数、阵营、10 人名单、回合时序和常规 K/D。每次死亡只算一次。使用观察到死亡的回放帧定位击杀者与受害者，停留按接近 8 Hz 采样并积分。旧版回放的起始阵营还要与 HLTV 半场信息对齐。原始回放的时间精度和缺失会影响收录量。
- 服务器每 7 天检查一次，复查最近 120 天中已公开的比赛，保留此前统计。上游没有可用坐标、最后一帧缺少击杀或某选手的数据无法核实，都可能造成缺口。服务器不生成推测点位。没有内容变化就不会创建新版本。
- 新增数据走同一套 `BuildReferences` 编码和读回校验。目录是追加式快照，包含年榜、版本号、发布日期、比赛信息及每层摘要。各层只含统计点、阵营、回合阶段和权重。服务器临时下载保存在专用目录，客户端不下载职业 Demo。个人录像、战报、身份信息和个人热力图均留在本机。

## 服务器

以下命令从仓库根目录运行。需要 Python 3.11、.NET 8 SDK、OpenSSL 和 Tailscale。选择仅当前用户可写的独立数据目录。命令中的地址由部署者填入，两个地址均须为各自设备的 Tailscale IPv4。路径模板适用于不含空格或特殊字符的路径。

```bash
set -euo pipefail
umask 077
export ROOT="$HOME/.local/share/cs2-pro-feed"
export BIND="$(tailscale ip -4)"
export PEER="<游戏电脑的 Tailscale IPv4>"
mkdir -p "$ROOT"/{app,builder,cache,ssl,state,static,tmp}
python3 -m venv "$ROOT/venv"
"$ROOT/venv/bin/python" -m pip install -r tools/pro/feed/requirements.txt
cp tools/pro/feed/*.py "$ROOT/app/"
cp tools/pro/actors.json "$ROOT/state/actors.json"
dotnet publish tools/pro/BuildReferences.csproj -c Release --self-contained false -o "$ROOT/builder"
"$ROOT/venv/bin/python" -B tests/test_pro_feed.py
```

首次安装时从已验证的 [ProHeat 离线包](../../../docs/heatmaps.md#离线样本包)复制目录及各层。服务运行后应保留现有 `static` 和 `state`，避免覆盖已累积的比赛。

```bash
test ! -e "$ROOT/static/catalog.json"
unzip -j dist/ProHeat.zip 'pro-heat-v1/catalog.json' 'pro-heat-v1/*.br' -d "$ROOT/static"
dotnet "$ROOT/builder/BuildReferences.dll" --verify "$ROOT/static"
"$ROOT/venv/bin/python" -B "$ROOT/app/publish.py" "$ROOT"
```

使用单独的服务证书，私钥留在服务器。下面的脚本把证书 SHA-256 指纹和私网地址写成客户端配置。更换地址或证书时同时更新该配置。请在证书到期前轮换。

```bash
test ! -e "$ROOT/ssl/key.pem"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -sha256 -nodes -days 1825 \
  -keyout "$ROOT/ssl/key.pem" -out "$ROOT/ssl/cert.pem" -subj /CN=private-cs2-pro \
  -addext "subjectAltName=IP:$BIND" -addext "extendedKeyUsage=serverAuth"
"$ROOT/venv/bin/python" - <<'PY'
import hashlib, ipaddress, json, os, pathlib, ssl
root = pathlib.Path(os.environ["ROOT"])
bind, peer = (ipaddress.IPv4Address(os.environ[k]) for k in ["BIND","PEER"])
net = ipaddress.IPv4Network("100.64.0.0/10")
assert bind in net and peer in net and bind != peer
cert = ssl.PEM_cert_to_DER_cert((root/"ssl/cert.pem").read_text())
pin = hashlib.sha256(cert).hexdigest().upper()
server = dict(bind=str(bind), peer=str(peer), port=43852)
client = dict(version=1, endpoint=f"https://{bind}:43852/v1/", certSha256=pin)
(root/"state/peer.json").write_text(json.dumps(server))
(root/"state/pro-feed.json").write_text(json.dumps(client))
PY
```

运行 `"$ROOT/venv/bin/python" -B "$ROOT/app/serve.py" "$ROOT"`。也可将 [systemd 用户服务模板](cs2-pro-feed.service)中的 `@ROOT@` 替换成绝对数据目录，交给用户服务管理器常驻运行。首次启动前检查服务进程可用的 `dotnet` 路径。服务只绑定专用网络地址，并只接受配对设备的请求。版本复查由运行中的服务维护，无需另设定时任务。

## 游戏电脑

通过可信通道把服务器的 `state/pro-feed.json` 放到 `%LOCALAPPDATA%\CS2Highlights\history\pro-feed.json`。仅复制这一份配置。保持现有历史任务启用。任务在空闲检查通过、个人任务完成后复查版本，正常间隔为 6 小时，连接失败后 30 分钟重试。已有层按文件摘要复用，首次或换版校验全部统计，每周再审计一次。单轮有限额，未完成的下载在之后的空闲轮次继续。全部文件通过校验后原子替换 `pro-heat-v1\catalog.json`。

- 客户端 `history\pro-status.json` 记录最近检查、成功时间、下次检查时间、版本及本轮统计层个数和字节数。字节数不含目录、协议头和 TLS 开销。
- 服务器 `state/refresh.json` 记录最近采集。 `state/ledger.json` 记录来源和未收录原因。选手身份校验用的摘要留在本机。禁止将上述文件、缓存、证书和私钥提交到仓库。
- 移走客户端的配对配置即可停止同步，已收录数据仍可使用。停用服务不会干扰个人对局分析。

## FACEIT 天梯

独立的 `cs2-faceit.timer` 每四小时取一位选手的公开 CS2 最近对局，优先检查年度前五里检查时间最早的一位。按 Steam 账号摘要核对，使用 FACEIT 5v5 和 Challenger Queue 白名单并检查比分，排除杯赛、私服、FPL 和训练赛。每人从已发现的记录保留最近 50 场，网站首页范围有限，跨更新间隔可能漏局。只同步按图聚合的战绩及校验后的坐标层。房间 ID 仅留在服务器私有台账。两类统计独立，整场战绩不会转成坐标。

在服务器安装 zstd，执行 `bash tools/heat/build.sh reference` 并把生成的 `.cache/pro/parse-reference` 安装到 `$ROOT/builder/`。更新构建器与 app 脚本后，用 `@ROOT@` 替换规则安装同目录的 service、timer 模板，启用 `cs2-faceit.timer`。查看 `state/faceit-status.json` 确认覆盖、错误和导入结果。与正式赛共用发布锁和原子目录更新。

本机授权的回放可由外部同步任务写入 `faceit-inbox/<房间号>.dem` 或 `.dem.gz`，也接受文件名带 `-1-1` 的原档。导入时核对来源、Steam 身份、地图、比分、回合、击杀和死亡。可选的 `state/faceit-access.json` 仅供已拥有 [Data API](https://docs.faceit.com/api/data/) 和 [Downloads API](https://docs.faceit.com/getting-started/Guides/download-api/) 授权的服务器使用。字段 `data`、`downloads` 分别保存两类令牌，权限设为 0600，严禁提交。未配置时只处理本地回放和公开战绩。
