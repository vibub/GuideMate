# 原神地图跟随回放素材

地图跟随基准 v1 包含 B 站「你的影月月」的 31 个分集及「挽昼驱动盘」的两个历史对照分集。329 张独立截图中，312 张来自影月月。另有 179 帧按 100 ms 间隔抽取，用于连续回放。固定清单保存发布者 UID、BV 号、分 P、CID、地区、时间、原始分辨率、正片和 PNG 的 SHA-256。原片、截图和地图缓存保存在本机，Git 只跟踪清单、评分基线、生成工具和测试报告。[清单](../../tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json) · [实测与逐帧归因](../../docs/MAP_CORPUS.md)

分层基准 v2 新增溶水域地下、列车总站、白淞镇、海沫村和沉珑渊的 5 个分集。保留 100 张独立截图、275 个连续采样点、5 组逐步确认用例、12 个传送落点及生成底图抽查所需的固定坐标。[分层清单](../../tests/GuideMate.Vision.Specs/Fixtures/map-layers-v2.json)

[复核清单 v3](../../tests/GuideMate.Vision.Specs/Fixtures/map-validation-v3.json) 从以上 12 个分集各另抽 10 个时刻。它保留首次回放前固定的图层和近似位置，供复测首帧耗时、密集标记及弱纹理地形。从同一分集抽出的新时刻不能用于估计未知路线的识别率。

[扩展回归 v6](../../tests/GuideMate.Vision.Specs/Fixtures/map-holdout-v6.json) 包含 16 段，曾用于排查大地图误报、地表与地下重叠、方向文字遮挡和弱纹理跟踪。[留验 v7](../../tests/GuideMate.Vision.Specs/Fixtures/map-holdout-v7.json) 又从 30 个分集各抽一段，没有用它选择识别参数。两批都从已有原片另取时段，不能代表全新路线或其他作者。

## 基础基准 v1

从仓库根目录使用 PowerShell 7、Python 3.11 以上、.NET 10 和清单末尾所列的 FFmpeg 构建。FFmpeg 或网站转码发生变化时，脚本会指出哈希不同的素材。已有原片可直接放入 `media` 并去掉 `--fetch`。在已有完整样本的机器上，可以直接从回放命令开始。

```powershell
$c = 'samples/genshin/map-corpus-v1'
python scripts/Prepare-MapCorpus.py --media "$c/media" --output $c --fetch
dotnet run -c Release --project tests/GuideMate.Vision.Specs -- --prepare-map-corpus-atlas tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json "$c/profile"
```

准备工具按清单下载并散列校验指定版本的 BetterGI 地图包。本机的 v1 `profile` 保留了旧版 284 图缓存。新建目录会按所用程序版本建立索引，要复现旧缓存需用旧版程序生成。不同地图包的评估应另建清单版本。两路并发计时会受同机负载影响，按顺序运行各项回放。

```powershell
dotnet build tests/GuideMate.Vision.Specs -c Release
dotnet build tests/GuideMate.Window.Specs -c Release
$v = 'tests/GuideMate.Vision.Specs/bin/Release/net10.0/GuideMate.Vision.Specs.exe'
$w = 'tests/GuideMate.Window.Specs/bin/Release/net10.0-windows10.0.17763.0/GuideMate.Window.Specs.exe'
$r = New-Item -ItemType Directory -Path "$c/results" -Force
& $v --map-corpus "$c/frames.json" "$c/profile" single > "$r/replay.jsonl"
& $v --map-corpus "$c/diagnose.json" "$c/profile" diagnose > "$r/diagnose.jsonl"
foreach ($i in 1..3) {
    & $v --map-corpus "$c/dual.json" "$c/profile" dual > "$r/dual-$i.jsonl"
}
& $w --map-sequences "$c/sequences.json" "$c/profile" > "$r/sequence-replay.jsonl"
& $w --map-freshness "$c/freshness.json" "$c/profile" > "$r/freshness-replay.jsonl"
python scripts/Score-MapCorpus.py "$r/replay.jsonl" --dual "$r/dual-1.jsonl" "$r/dual-2.jsonl" "$r/dual-3.jsonl"
```

在 `single` 后单独加 `--without-spatial` 或 `--without-rim`，可对照空间候选和圆弧入口。连续回放末尾加 `--without-history`，只会清除短时地形窗口，仍会使用本路已确认的楼层位置。默认 CI 使用合成样本。增加攻略时按整集划分参考与留出集，保留负例；缺少位置或楼层证据的样本保留空标签。增删评分样本时另建版本，使历次报告可以按原清单复算。

### 比较资源占用

`--map-corpus` 保持逐帧 JSONL 输出。标准错误的最后一行另有一条 JSON 进程统计。比较两版时使用相同清单、缓存和 Release 配置，每轮启动独立进程，新旧交替串行运行。双路测试由同一进程同时处理攻略和模拟游戏侧，两路共享索引。比较识别结果时，还要用上面的独立评分器检查漏帧、负例和时限。下面示例使用 v1 缓存。复现 2026-12-17 或 2026-12-20 至 2026-12-21 的对照时，两版均使用下文准备好的分层缓存 `"$l/profile"`。

```powershell
& $v --map-corpus "$c/dual.json" "$c/profile" dual > "$r/dual.jsonl" 2> "$r/dual.stderr"
if ($LASTEXITCODE) { throw '双路回放失败' }
Get-Content "$r/dual.stderr" -Tail 1 | ConvertFrom-Json
```

- `readyMs` 和 `readyMiB` 记录读取清单、检查缓存并预热后的耗时与工作集。
- `verifiedMs` 记录预热前的准备时间，包含读取输入清单及校验地图文件。`ReadSamplesMs`、`BuildSamplesMs` 是候选数据读取和建树耗时，`ReadMs`、`DecodeMs`、`BuildMs` 是地表关键点读取、描述子图片解码和建树耗时。地表和候选索引并行准备，各段时间不能相加当作启动总时长。
- `IdleLayerBytes` 和 `TerrainBytes` 只统计回放结束时可淘汰的闲置索引和地形明暗图，按字节计。常驻索引、正在使用的资源和分配器开销不在这两项内。
- `replayMs` 为回放经过时间，`replayCpuMs` 为回放期各线程累计的 CPU 时间，均含读图、摘要校验、解码、识别及逐帧输出。两者都排除预热。`processCpuMs` 包括启动与预热。
- `peakMiB` 是进程峰值工作集。`finalMiB`、`finalPrivateMiB`、`threads` 分别是回放结束、释放索引前的工作集、专用内存和线程数。`replayAllocatedMiB` 是回放期间的托管分配总量，含已经回收的对象，不含原生矩阵。
- 测试进程不包括随引主窗口、WebView2、游戏、桌面抓图与浮层绘制。`diagnose` 和 `game` 还可能执行已知选区对照，请保持测试模式一致。

## 分层与传送 v2

沿用上面的 Release 构建和 `$v`、`$w`。新建独立的 `profile`，保留 v1 的旧缓存作对照。现成的原片、截图和索引可以复用。重复计时直接从回放命令开始。每次生成底图抽查需要空的 `terrain` 目录。生成器核对地图包的长度和 SHA-512。

```powershell
$l = 'samples/genshin/map-layers-v2'
$m = 'tests/GuideMate.Vision.Specs/Fixtures/map-layers-v2.json'
$r2 = New-Item -ItemType Directory -Path "$l/results" -Force
python scripts/Prepare-MapCorpus.py --manifest $m --media "$l/media" --output $l --fetch
& $v --prepare-map-corpus-atlas $m "$l/profile"
$pkg = "$l/bettergi.assets.map.1.0.28.nupkg"
Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/bettergi.assets.map/1.0.28/bettergi.assets.map.1.0.28.nupkg' -OutFile $pkg
& $v --prepare-map-layer-probes $m $pkg "$l/terrain"
```

原片和合成底图分开评分。传送用例把原片采样时刻和模拟送帧时刻分别记录，逐步断言待确认层、显示层和隐藏状态。连续回放会额外在每段第 1000 ms 插入一张黑帧。带标签的帧一旦显示错误层就会中止。

```powershell
& $v --map-corpus "$l/frames.json" "$l/profile" single > "$r2/single.jsonl"
& $v --map-corpus "$l/frames.json" "$l/profile" game > "$r2/game-v2.jsonl"
& $v --map-corpus "$c/frames.json" "$l/profile" game > "$r2/game-v1.jsonl"
& $v --map-corpus "$l/frames.json" "$c/profile" single > "$r2/legacy.jsonl"
& $v --map-corpus "$c/frames.json" "$l/profile" single > "$r2/v1-reindexed.jsonl"
foreach ($i in 1..4) {
    & $v --map-corpus "$c/dual.json" "$l/profile" dual > "$r2/dual-$i.jsonl"
}
python scripts/Score-MapCorpus.py "$r2/v1-reindexed.jsonl" --compare "$r/replay.jsonl" --dual "$r2/dual-1.jsonl" "$r2/dual-2.jsonl" "$r2/dual-3.jsonl" "$r2/dual-4.jsonl"
& $w --map-sequences "$l/sequences.json" "$l/profile" > "$r2/routes.jsonl"
& $w --map-freshness "$l/freshness.json" "$l/profile" > "$r2/jumps.jsonl"
& $w --map-sequences "$l/teleports.json" "$l/profile" > "$r2/teleports.jsonl"
& $w --map-sequences "$l/teleports.json" "$l/profile" --game-age > "$r2/teleports-game.jsonl"
python scripts/Score-MapCorpus.py "$r2/single.jsonl" --manifest $m --compare "$r2/legacy.jsonl" --sequences "$r2/routes.jsonl" --teleports "$r2/teleports.jsonl"
python scripts/Score-MapCorpus.py "$r2/single.jsonl" --manifest $m --teleports "$r2/teleports-game.jsonl"
python scripts/Score-MapCorpus.py "$r2/game-v1.jsonl" --compare "$r2/v1-reindexed.jsonl"
python scripts/Score-MapCorpus.py "$r2/game-v2.jsonl" --manifest $m --compare "$r2/single.jsonl"

& $v --map-corpus "$l/terrain/frames.json" "$l/profile" single > "$r2/fixed.jsonl"
& $v --map-corpus "$l/terrain/offsets.json" "$l/profile" single > "$r2/offsets.jsonl"
& $v --map-corpus "$l/terrain/frames.json" "$l/profile" crop > "$r2/crop-fixed.jsonl"
& $v --map-corpus "$l/terrain/offsets.json" "$l/profile" crop > "$r2/crop-offsets.jsonl"
& $v --map-corpus "$l/terrain/switches.json" "$l/profile" insets > "$r2/insets.jsonl"
& $w --map-sequences "$l/terrain/switches.json" "$l/profile" > "$r2/switches.jsonl"
python scripts/Score-MapCorpus.py "$r2/fixed.jsonl" --manifest $m --probes fixed --switches "$r2/switches.jsonl"
python scripts/Score-MapCorpus.py "$r2/offsets.jsonl" --manifest $m --probes offsets
python scripts/Score-MapCorpus.py "$r2/crop-fixed.jsonl" --manifest $m --probes fixed
python scripts/Score-MapCorpus.py "$r2/crop-offsets.jsonl" --manifest $m --probes offsets
python scripts/Score-MapCorpus.py "$r2/insets.jsonl" --manifest $m --probes insets
```

`game` 把同一张原片送入限制左上角范围的游戏侧搜索入口，`diagnose` 用攻略侧入口。`crop` 使用给定选区。`crops` 列出各次裁切的尺寸、缩放、是否增强、原始与遮罩地标数、首批候选数及耗时。`CandidateMs` 记录首批和补查批次中各图的耗时，部分任务并发执行，不能相加作为墙钟时间。比较两路并发速度时使用 `dual`，末尾加 `--without-priority` 可关闭分批提前结束，保留落点复查与原图验证。

底图抽查覆盖 274 张分层。每层生成一个定点和两个偏移点，偏移组同时改变缩放、色调、标记和 JPEG 质量。同坐标切换使用 97 对相邻层，两个方向各跑一遍。起点在第 100 ms 检查，第 1100 ms 切层，第 1400 ms 检查终点。统计时单列起点无法锁定、起点已锁定但终点未确认、任意时刻显示错层的路线。各时刻来自回放时钟。

`insets` 复用同坐标切换的 194 个起点。以原箭心为中心，将 142 像素的正方形选区依次裁成 142、130、118、112、106、100 像素。每次清空历史，检验裁掉通道外圈后是否误认成另一层。评分要求每个方向、每种尺寸恰好出现一次。

另有两组独立定位检查。第一组把同坐标切层的 194 个起点缩到 720p。两个方向可能共用一个文件，必须保留清单顺序和重复项。第二组在同一进程内依次访问 274 层，循环四次，检验闲置索引淘汰后的重新载入。每帧仍从空位置开始。末尾的进程统计可用来检查闲置字节数和峰值工作集。

```powershell
$terrain = (Resolve-Path -LiteralPath "$l/terrain").Path
$starts = Get-Content -LiteralPath "$terrain/switches.json" -Raw | ConvertFrom-Json |
    Where-Object { $_.Ms -eq 0 } | ForEach-Object {
        [ordered]@{ File = Join-Path $terrain $_.File; Group = $_.Bvid; Split = 'switch'
            Sha256 = $_.Sha256; Expected = $_.Expected }
    }
$layers = Get-Content -LiteralPath "$terrain/frames.json" -Raw | ConvertFrom-Json
$cycles = foreach ($cycle in 0..3) {
    foreach ($item in $layers) {
        $copy = $item.PSObject.Copy()
        $copy.File = Join-Path $terrain $item.File
        $copy.Split = "cycle-$cycle"
        $copy
    }
}
if ($starts.Count -ne 194 -or $cycles.Count -ne 1096) { throw '分层样本不完整' }
$starts | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$r2/starts.json" -Encoding utf8NoBOM
$cycles | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$r2/cycles.json" -Encoding utf8NoBOM
& $v --map-corpus "$r2/starts.json" "$l/profile" hud-720 > "$r2/starts.jsonl" 2> "$r2/starts.stderr"
& $v --map-corpus "$r2/cycles.json" "$l/profile" single > "$r2/cycles.jsonl" 2> "$r2/cycles.stderr"
```

另将每层的定点、两个偏移点和同坐标切层序列整体缩到 720p、1080p 和 1440p，按游戏侧时限检查独立定位与切换。临时清单只隐藏预期楼层，保留原图路径、帧序、时间戳和散列。这样旧程序即使在中途判错楼层也能跑完，评分再对照 v2 原始清单。独立起点命中与完成双向切换分别计数。

```powershell
$blind = Get-Content -LiteralPath "$terrain/switches.json" -Raw | ConvertFrom-Json | ForEach-Object {
    [ordered]@{ File = Join-Path $terrain $_.File; Bvid = $_.Bvid; Part = $_.Part
        Ms = $_.Ms; Sha256 = $_.Sha256 }
}
if ($blind.Count -ne 1358) { throw '切换序列不完整' }
$blind | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$r2/blind-switches.json" -Encoding utf8NoBOM
& $w --map-sequences "$r2/blind-switches.json" "$l/profile" --game-age > "$r2/switches-game.jsonl"
python scripts/Score-MapCorpus.py "$r2/single.jsonl" --manifest $m --switches "$r2/switches-game.jsonl"
foreach ($h in 720,1080,1440) {
    & $v --map-corpus "$l/frames.json" "$l/profile" "hud-$h" > "$r2/layers-hud-$h.jsonl"
    & $v --map-corpus "$terrain/frames.json" "$l/profile" "hud-$h" > "$r2/fixed-hud-$h.jsonl"
    & $v --map-corpus "$terrain/offsets.json" "$l/profile" "hud-$h" > "$r2/offsets-hud-$h.jsonl"
    python scripts/Score-MapCorpus.py "$r2/fixed-hud-$h.jsonl" --manifest $m --probes fixed
    python scripts/Score-MapCorpus.py "$r2/offsets-hud-$h.jsonl" --manifest $m --probes offsets
    & $w --map-sequences "$r2/blind-switches.json" "$l/profile" --game-age "hud-$h" > "$r2/switches-hud-$h.jsonl"
    python scripts/Score-MapCorpus.py "$r2/layers-hud-$h.jsonl" --manifest $m --switches "$r2/switches-hud-$h.jsonl"
}
```

`teleports.json` 用 v2 五个分集中每个已知图层按时间排序的中间一张正例，偶数张时取靠后的一张。12 个固定落点分成 66 对，每对往返各一次，送帧时刻与上述同坐标切换一致。只把图片、摘要、路线和回放时间交给识别程序。评分从原清单独立取楼层和近似位置，坐标偏差按底图比例折算后超过 8 个原片小地图像素也计错。这样能发现地表远距离传送后仍沿用旧位置的情况。输出同时记录首张新图就显示目标的次数、错图层和错位置的帧数。

`--game-age` 将预先解码的原片送入游戏侧识别入口。保留每一步的输入，实际搜索较慢时推迟后续采样，最小采样间隔为 80 ms。原清单的 `Ms` 仍标识测试步骤，`sampleMs` 是计入前面各步耗时后的模拟采样时刻，`gameAgeMs` 是这一步的实际处理图龄。评分会拒绝显示超过 500 ms 的位置。另看 `gameTiming` 的 `firstFixes` 和 `firstFixP50Ms`、`firstFixP95Ms`，它们只统计第二步已锁定起点、截至首次正确落点从未出错的路线，从第一张目标图送入开始计时。不包含实际采集、预取、系统调度和绘制。

连续回放中的 `TemporalMatchMs` 只记录地形帧间匹配耗时，整帧视觉耗时见 `visionMs`。`heading` 和 `headingConfidence` 记录本帧箭头方向及其置信度，返回方向不代表已有独立朝向真值。

前面的传送测试会重复使用起点或终点的同一张图片。要核对落地后继续移动的情况，另取每个地点 0、100、200、300、1,000 ms 的五张原片。以下命令只生成这 60 张图及回放清单，无需重建分层索引。

```powershell
$motion = "$l/motion"
python scripts/Prepare-MapCorpus.py --manifest $m --media "$l/media" --output $motion --moving-teleports
& $w --map-sequences "$motion/teleports-moving.json" "$l/profile" > "$r2/moving.jsonl"
& $w --map-sequences "$motion/teleports-moving.json" "$l/profile" --game-age > "$r2/moving-game.jsonl"
python scripts/Score-MapCorpus.py "$r2/single.jsonl" --manifest $m --moving-teleports "$r2/moving.jsonl"
python scripts/Score-MapCorpus.py "$r2/single.jsonl" --manifest $m --moving-teleports "$r2/moving-game.jsonl"
```

评分核对各时刻的原片 SHA-256，并根据独立测得的地形平移修正预期位置。单条路线要在起点 100 ms、落地后 300 ms 和 1,000 ms 均正确，全程无错层、旧坐标或提前显示。两种传送回放的首张目标图即使猜对，也不能算作通过或零延迟定位。`afterOneSecond` 给出一秒后楼层正确的样本数和位置误差，其中 `movedSameLayer` 和 `movedP95Pixels` 只统计相对落地首张图移动超过 8 个小地图像素的样本。

`--map-freshness` 用固定 `AgeMs` 检查超时边界，同时输出本机计算耗时 `visionMs`。两者独立，断言通过不能说明实际计算也能在指定的图龄内完成。

上面的命令用同一构建对照两套索引。对照其他构建时，将同一清单与对应缓存送入该构建的测试入口。在计分命令中使用 `--compare <另一个构建的单帧结果>`。v1 不指定 `--compare` 时使用最初冻结的 `f5bddce`，本轮 v2 对照使用 `4d0066d`。两套清单的原片、第三方底图和本机资料均不提交。

## 复核原片 v3

用上面两套原片所在目录，按传入顺序查找并校验视频。已有素材无需再次下载。本机已有 v1 原缓存时，可以用同样的帧清单对照新旧索引。

```powershell
$m3 = 'tests/GuideMate.Vision.Specs/Fixtures/map-validation-v3.json'
$f3 = "$l/validation"
python scripts/Prepare-MapCorpus.py --manifest $m3 --media "$c/media" "$l/media" --output $f3
& $v --map-corpus "$f3/frames.json" "$l/profile" single > "$r2/validation.jsonl"
& $v --map-corpus "$f3/frames.json" "$l/profile" game > "$r2/validation-game.jsonl"
& $v --map-corpus "$f3/frames.json" "$c/profile" single > "$r2/validation-legacy.jsonl"
python scripts/Score-MapCorpus.py "$r2/validation.jsonl" --manifest $m3 --compare "$r2/validation-legacy.jsonl"
python scripts/Score-MapCorpus.py "$r2/validation-game.jsonl" --manifest $m3 --compare "$r2/validation.jsonl"
```

## 原生小地图 v4

[原片清单 v4](../../tests/GuideMate.Vision.Specs/Fixtures/map-native-v4.json) 复用 v1 和 v2 的 19 个分集，选取游戏界面保持原比例的 59 个时刻。直接读取本机原片，不需要再下载视频或安装地图。沿用上面 v1、v2 的变量和独立测试缓存。

```powershell
$m4 = 'tests/GuideMate.Vision.Specs/Fixtures/map-native-v4.json'
$f4 = "$l/native"
python scripts/Prepare-MapCorpus.py --manifest $m4 --media "$c/media" "$l/media" --output $f4
& $v --map-corpus "$f4/frames.json" "$l/profile" single > "$r2/native-guide.jsonl"
& $v --map-corpus "$f4/frames.json" "$l/profile" game > "$r2/native-game.jsonl"
& $w --map-sequences "$f4/sequences.json" "$l/profile" > "$r2/native-route-guide.jsonl"
& $w --map-sequences "$f4/sequences.json" "$l/profile" --game-age > "$r2/native-route-game.jsonl"
& $w --map-sequences "$f4/teleports.json" "$l/profile" --game-age > "$r2/native-teleports.jsonl"
& $w --map-sequences "$f4/zoom.json" "$l/profile" > "$r2/native-zoom.jsonl"
$motion4 = "$l/native-motion"
python scripts/Prepare-MapCorpus.py --manifest $m4 --media "$c/media" "$l/media" --output $motion4 --moving-teleports
& $w --map-sequences "$motion4/teleports-moving.json" "$l/profile" --game-age > "$r2/native-moving.jsonl"
python scripts/Score-MapCorpus.py "$r2/native-guide.jsonl" --manifest $m4 --sequences "$r2/native-route-guide.jsonl" --zoom "$r2/native-zoom.jsonl"
python scripts/Score-MapCorpus.py "$r2/native-game.jsonl" --manifest $m4 --sequences "$r2/native-route-game.jsonl" --teleports "$r2/native-teleports.jsonl" --moving-teleports "$r2/native-moving.jsonl"
```

`nativeHud` 分别列出地图命中、在显示时限内命中、坐标误差不超过 8 个小地图像素，以及同时满足两项条件的数量。单帧计时只有识别阶段。连续回放保留逐帧 PNG 摘要，用 `referencePoses` 中独立测得的底图坐标和比例复算误差。缺少参考的时刻不计入正确数。

固定传送测试使用 10 张不同地图的截图。移动测试另选 11 个地点，每处读取落地后 0、100、200、300 和 1000 ms 的五张原片，按清单中的地形位移核对落点。每个方向从空历史开始，起点锁定后切到目标图。游戏入口只在原片尺寸实际改变时执行窗体重置，记录 `resized`。同尺寸切换不清历史，不能根据文件名或预期楼层判定传送。

缩放测试按 `zoomPairs` 复用 v1 的放大画面和 v4 的原尺寸画面，生成双向切换的攻略回放。使用固定媒体时钟，分别测试直接切换和切换前一帧插黑。评分核对每帧摘要、地图和选区宽度。重新显示的位置必须落在新尺寸的小地图上，切换首帧直接显示也判为错误。传送与缩放均为原片人工拼接。

## 新时刻复核 v5

[复核清单 v5](../../tests/GuideMate.Vision.Specs/Fixtures/map-transfer-v5.json) 复用 37 个分集，在前四版采样时刻和连续区间以外另取 145 张原片。首次运行识别前已固定 116 张带地图和坐标参考的正例、8 张负例和 21 张未评分画面。后续利用其中两张修正了箭心，因此复测结果只表示这些画面的回归表现。

```powershell
$m5 = 'tests/GuideMate.Vision.Specs/Fixtures/map-transfer-v5.json'
$f5 = "$l/transfer"
python scripts/Prepare-MapCorpus.py --manifest $m5 --media "$c/media" "$l/media" --output $f5
foreach ($mode in 'single','game') {
    & $v --map-corpus "$f5/frames.json" "$l/profile" $mode > "$r2/transfer-$mode.jsonl"
    python scripts/Score-MapCorpus.py "$r2/transfer-$mode.jsonl" --manifest $m5
}
```

`transfer` 按地图和楼层统计，`transferHud` 另列位置误差与图龄。地图正确但位置偏离超过 8 个小地图像素的画面列入 `outliers`。未评分画面即使输出位置也不计入正确数，输出数量见 `unscoredOutputs`。复核前后版本时传入 `--compare`，两份日志使用相同的原图和入口。

## 高清原片扩展回归 v6 与留验 v7

每段保留原生 720p 或 1080p 画面，间隔 100 毫秒取 21 帧。从同一段每 500 毫秒取一帧做独立定位，每次清空历史。两组有重合，不能相加算作独立样本。视频沿用 v1 与 v2，清单保留视频和 PNG 的 SHA-256。

| 清单 | 连续帧 | 独立定位 | 正例 | 负例 | 未评分 | 参考位置 | 参考朝向 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| [v6](../../tests/GuideMate.Vision.Specs/Fixtures/map-holdout-v6.json) | 336 | 80 | 66 | 14 | 0 | 61 | 60 |
| [v7](../../tests/GuideMate.Vision.Specs/Fixtures/map-holdout-v7.json) | 630 | 150 | 118 | 20 | 12 | 118 | 112 |

- v6 的空之神殿只核对地图。连续回放有一帧转场没有标注。v6 初测发现大地图缩放滑块抵达端点时会漏判双轨，以及天火之冠的小窗图层冲突。这批片段用于修正，列作回归。
- v7 包含 24 段 720p 和 6 段 1080p。它们在 v1～v6 的相同分集中避开已使用时刻，覆盖密集标记、冰壁、相似楼层、过场及箭头缩小。古月风暴研究所冰壁、月之暗面的小地图、秋分山西侧的重叠层等证据不足，保留空标签。连续回放有 494 帧正例、79 帧负例和 57 帧未评分。
- 参考坐标来自独立配准。指定地区与候选楼层，按多个尺度对原片提取 SIFT 特征，用暴力近邻和相似变换核对地标分布、投影及画面通道明暗。至少两个不同尺度的落点一致时，把坐标换算到原片箭心，取中位数。朝向以正北为 0°、顺时针为正。按青色箭身轮廓估计箭尾中点到箭尖的角度，人工核对方向，再要求至少两组色带估计相差不超过 5°。只有地图正确且输出可信方向的帧参与角度误差统计，同时列出标注总数、有效方向数及不超过 15° 的数量。

以下命令复用上文的 `$c`、`$l`、`$r2`、`$v`、`$w`。为让旧版本在错误帧后也能完成回放，另存一份不含期望楼层的连续输入。两版都用同一份输入，评分时从正式清单读取真值，复核逐帧摘要、时序、过期与错层。要在发生首个错误时中止，可直接传入原始 `sequences.json`。

```powershell
foreach ($n in 6,7) {
    $manifest = "tests/GuideMate.Vision.Specs/Fixtures/map-holdout-v$n.json"
    $folder = "$l/holdout-v$n"
    python scripts/Prepare-MapCorpus.py --manifest $manifest --media "$c/media" "$l/media" --output $folder
    if ($LASTEXITCODE) { throw '未能校验原片或截图' }
    $blind = "$folder/sequences-blind.json"
    Get-Content -LiteralPath "$folder/sequences.json" -Raw | ConvertFrom-Json |
        Select-Object -Property * -ExcludeProperty expected | ConvertTo-Json -Depth 8 |
        Set-Content -LiteralPath $blind -Encoding utf8NoBOM
    & $w --map-sequences $blind "$l/profile" > "$r2/sequence-v$n.jsonl"
    foreach ($mode in 'single','hud-720','hud-1080','hud-1440') {
        $label = "$r2/$mode-v$n"
        & $v --map-corpus "$folder/frames.json" "$l/profile" $mode > "$label.jsonl" 2> "$label.stderr"
        $extra = @(if ($mode -ne 'single') { $mode })
        & $w --map-sequences $blind "$l/profile" --game-age @extra > "$label-track.jsonl"
        python scripts/Score-MapCorpus.py "$label.jsonl" --manifest $manifest --sequences "$label-track.jsonl"
    }
    python scripts/Score-MapCorpus.py "$r2/single-v$n.jsonl" --manifest $manifest --sequences "$r2/sequence-v$n.jsonl"
}
```

新旧两版各跑同一组输入，评分时用 `--compare` 指向旧版同一模式的结果。`regressions` 列出旧版定位成功、新版丢失或出错的正例。`positionRegressions` 检查原先在 8 像素内的参考点，`freshPositionRegressions` 再加入显示时限。`headingError.regressions` 比较方向达标样本。`changedUnscoredOutputs` 单列未标注画面上的地图输出变化，不计入正确率。

连续序列按原片像素报告 `positions`。缩窗另列 `hudPositions`，换算比例与独立定位相同。`firstFix` 从每段首张有正例标注的游戏帧送入开始，计到首个正确位置交付，包含两帧确认。未定位的分集单列在 `missing`。`tracking` 只统计已有正例标注、地图正确且通过地形位移跟踪的帧，不混入首次定位和全图重搜耗时。

`continuity` 按片源顺序区分首次确认和跟踪中断。新片段、切层、插黑、负例或空标签后重新开始统计。`waitingFrames` 是这一段首次正确交付前未能正确显示的正例帧数，整段都未确认时也计入。首次正确交付后，同层正例上连续一次或多次没有正确位置算作一个缺口。`gaps`、`lostFrames`、`longestFrames` 分别给出缺口次数、缺失帧数和最长连续缺失帧数。原片按 100 毫秒采样，单个片段结束时尚未恢复的缺口只算到最后一帧。实机显示时长还受采集和调度影响。

## 模拟窗口尺寸和双路耗时

双路测试分两组。用 `--dual` 核对 36 对固定样本，用 `--dual-all` 核对完整的 329 对输入。两组都会校验两路文件名、顺序和游戏窗口尺寸。多轮日志中的 `roundP95Ms` 按命令行传入的顺序列出每轮 P95，报告取三轮的中位数。`p95Ms` 仍是所有输入的合并分位数。

用 v1 至 v5 的原片复测窗口缩放，v6 与 v7 的同尺寸复测见上一节。将完整视频帧等比缩到模拟窗口宽高的 40%，放在灰底左上角。720p 时左、上偏移分别是 42 和 16 像素，其他高度按比例变化。识别程序自行寻找箭心和圆周。部分原来就很小的 HUD 会缩到约 55 像素。v4 原片保留录制时的游戏界面比例。原片与三档缩窗分别计分。

```powershell
foreach ($h in 720,1080,1440) {
    & $v --map-corpus "$c/frames.json" "$l/profile" "hud-$h" > "$r2/hud-${h}-v1.jsonl"
    & $v --map-corpus "$l/frames.json" "$l/profile" "hud-$h" > "$r2/hud-${h}-v2.jsonl"
    & $v --map-corpus "$f3/frames.json" "$l/profile" "hud-$h" > "$r2/hud-${h}-v3.jsonl"
    & $v --map-corpus "$f4/frames.json" "$l/profile" "hud-$h" > "$r2/hud-${h}-v4.jsonl"
    & $v --map-corpus "$f5/frames.json" "$l/profile" "hud-$h" > "$r2/hud-${h}-v5.jsonl"
    foreach ($i in 1..3) {
        & $v --map-corpus "$c/dual.json" "$l/profile" "dual-hud-$h" > "$r2/dual-${h}-$i.jsonl"
        & $v --map-corpus "$c/frames.json" "$l/profile" "dual-hud-$h" > "$r2/full-dual-${h}-$i.jsonl"
    }
    & $w --map-sequences "$motion/teleports-moving.json" "$l/profile" --game-age "hud-$h" > "$r2/moving-$h.jsonl"
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v1.jsonl" --dual "$r2/dual-${h}-1.jsonl" "$r2/dual-${h}-2.jsonl" "$r2/dual-${h}-3.jsonl"
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v1.jsonl" --dual-all "$r2/full-dual-${h}-1.jsonl" "$r2/full-dual-${h}-2.jsonl" "$r2/full-dual-${h}-3.jsonl"
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v2.jsonl" --manifest $m --moving-teleports "$r2/moving-$h.jsonl"
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v3.jsonl" --manifest $m3
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v4.jsonl" --manifest $m4
    python scripts/Score-MapCorpus.py "$r2/hud-${h}-v5.jsonl" --manifest $m5
}
```

双路并行时攻略侧读取原片，游戏侧读取模拟窗口。单帧 `hud` 将坐标偏差换算成模拟窗口中的小地图像素。传送测试沿用更严格的原片像素门槛，方便跨尺寸比较。日志中 `UsedChroma` 表示该轮用色差和去图标后的明暗共同检索。评分器按清单重算命中，混用窗口高度、漏行或重复帧会导致校验失败。独立定位超时计为失效，游戏连续回放交付超过 500 毫秒的结果会导致校验失败。对照其他构建时保留相同的回放入口、清单与分层索引，在对应评分命令后追加 `--compare` 和同一尺寸的单帧日志路径。

### 缩窗后的连续跟踪与传送

复用上面的独立定位日志和 `$motion`、`$motion4`。v1、v2、v4 的连续清单去掉期望值，只给回放程序原图路径、散列、视频、分集与时间。回放检查 PNG，评分器再按原清单核对帧序和标签。v1 的连续画面没有逐帧楼层真值，只能检查时序和插黑。v2、v4 另测固定和移动落点。每轮两版按相同顺序读取各自的输入，轮次之间交换先后。

```powershell
$folders = @{ 1 = $c; 2 = $l; 4 = $f4 }
$manifests = @{ 1 = 'tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json'; 2 = $m; 4 = $m4 }
foreach ($n in 1,2,4) {
    $folder = (Resolve-Path -LiteralPath $folders[$n]).Path
    $blind = "$r2/blind-v$n.json"
    Get-Content -LiteralPath "$folder/sequences.json" -Raw | ConvertFrom-Json | ForEach-Object {
        [ordered]@{ file = (Resolve-Path -LiteralPath (Join-Path $folder $_.file)).Path
            sha256 = $_.sha256; bvid = $_.bvid; part = $_.part; ms = $_.ms }
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $blind -Encoding utf8NoBOM
    foreach ($h in 720,1080,1440) {
        $label = "$r2/hud-${h}-v$n"
        & $w --map-sequences $blind "$l/profile" --game-age "hud-$h" > "$label-track.jsonl"
        $more = @()
        if ($n -ne 1) {
            & $w --map-sequences "$folder/teleports.json" "$l/profile" --game-age "hud-$h" > "$label-teleports.jsonl"
            $moving = "$r2/moving-$h.jsonl"
            if ($n -eq 4) {
                $moving = "$label-moving.jsonl"
                & $w --map-sequences "$motion4/teleports-moving.json" "$l/profile" --game-age "hud-$h" > $moving
            }
            $more = @('--teleports', "$label-teleports.jsonl", '--moving-teleports', $moving)
        }
        python scripts/Score-MapCorpus.py "$label.jsonl" --manifest $manifests[$n] --sequences "$label-track.jsonl" @more
    }
}
```

## 缺底图时的相对位置

已有早期 v1 素材时，先用本地原片生成 `overlap.json`。两套原片均放在各自清单旁边的 `media` 目录中。以下步骤不接触正式用户资料。

```powershell
python scripts/Prepare-MapCorpus.py --media "$c/media" --output $c
& $v --map-corpus "$c/frames.json" "$l/profile" overlap > "$r2/overlap-v1.jsonl"
& $v --map-corpus "$l/frames.json" "$l/profile" overlap > "$r2/overlap-v2.jsonl"
& $v --map-overlap-switches "$l/terrain/switches.json"
foreach ($i in 1..3) {
    & $w --map-overlap-replay "$c/overlap.json" "$l/profile" > "$r2/paired-$i.jsonl"
}
python scripts/Score-MapCorpus.py "$r2/v1-reindexed.jsonl" --overlap "$r2/overlap-v1.jsonl" --overlap-replay "$r2/paired-1.jsonl" "$r2/paired-2.jsonl" "$r2/paired-3.jsonl"
```

`overlap` 对未定位的地形分别测试已知裁切和重新寻找游戏 HUD，按 v1 清单中 17 组固定参考计算位移误差。清单保存延时 600 毫秒的图像摘要及独立图块匹配的位移，缺少结果仍计入分母。`--map-overlap-switches` 绕过绝对底图保护，单独测试相似楼层会不会发生误投影。

`--map-overlap-replay` 让两个识别线程并行处理预先解码的画面。第 0、1 步两端同一时刻，第 2、3 步用延时 600 毫秒的画面模拟游戏端，第 4 步将模拟游戏端换成黑屏。工作线程按实际图龄运行，`visible` 表示模拟确认结果。`firstVisibleStep` 统计每个样本首次显示的步骤，`hidden` 表示全程没有确认。耗时不包含浏览器解码、游戏截图或浮层绘制。两张图来自同一分集，不能当作真实玩家与攻略跨设备匹配的成功率。

实机验收使用独立资料、同一游戏路线、窗口模式、分辨率与对应攻略。记录采集方式、从截图到浮层更新的耗时、每分钟非预期隐藏次数和最长中断。个人录像保留必要 HUD，隐去 UID、账号和聊天信息。
