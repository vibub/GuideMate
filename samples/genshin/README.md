# 原神地图跟随回放素材

地图跟随基准 v1 包含 B 站「你的影月月」的 31 个分集及「挽昼驱动盘」的两个历史对照分集。329 张独立截图中，312 张来自影月月。另有 179 帧按 100 ms 间隔抽取，用于连续回放。固定清单保存发布者 UID、BV 号、分 P、CID、地区、时间、原始分辨率、正片和 PNG 的 SHA-256。原片、截图和地图缓存保存在本机，Git 只跟踪清单、评分基线、生成工具和测试报告。[清单](../../tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json) · [实测与逐帧归因](../../docs/MAP_CORPUS.md)

分层基准 v2 新增溶水域地下、列车总站、白淞镇、海沫村和沉珑渊的 5 个分集。保留 100 张独立截图、275 个连续采样点、5 组逐步确认用例、12 个传送落点及生成底图抽查所需的固定坐标。[分层清单](../../tests/GuideMate.Vision.Specs/Fixtures/map-layers-v2.json)

[复核清单 v3](../../tests/GuideMate.Vision.Specs/Fixtures/map-validation-v3.json) 从以上 12 个分集各另抽 10 个时刻。它保留首次回放前固定的图层和近似位置，供复测首帧耗时、密集标记及弱纹理地形。从同一分集抽出的新时刻不能用于估计未知路线的识别率。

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

`teleports.json` 用 v2 五个分集中每个已知图层按时间排序的中间一张正例，偶数张时取靠后的一张。12 个固定落点分成 66 对，每对往返各一次，送帧时刻与上述同坐标切换一致。只把图片、摘要、路线和回放时间交给识别程序。评分从原清单独立取楼层和近似位置，坐标偏差按底图比例折算后超过 8 个原片小地图像素也计错。这样能发现地表远距离传送后仍沿用旧位置的情况。输出同时记录首张新图就显示目标的次数、错图层和错位置的帧数。

`--game-age` 将预先解码的原片送入游戏侧识别入口。保留每一步的输入，实际搜索较慢时推迟后续采样，最小采样间隔为 80 ms。原清单的 `Ms` 仍标识测试步骤，`sampleMs` 是计入前面各步耗时后的模拟采样时刻，`gameAgeMs` 是这一步的实际处理图龄。评分会拒绝显示超过 500 ms 的位置。另看 `gameTiming` 的 `firstFixes` 和 `firstFixP50Ms`、`firstFixP95Ms`，它们只统计第二步已锁定起点、截至首次正确落点从未出错的路线，从第一张目标图送入开始计时。不包含实际采集、预取、系统调度和绘制。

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
