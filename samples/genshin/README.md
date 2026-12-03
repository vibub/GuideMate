# 原神地图跟随回放素材

地图跟随基准 v1 包含 B 站「你的影月月」的 31 个分集及「挽昼驱动盘」的两个历史对照分集。329 张独立截图中，312 张来自影月月。另有 179 帧按 100 ms 间隔抽取，用于连续回放。固定清单保存发布者 UID、BV 号、分 P、CID、地区、时间、原始分辨率、正片和 PNG 的 SHA-256。原片、截图和地图缓存保存在本机，Git 只跟踪清单、评分基线、生成工具和测试报告。[清单](../../tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json) · [实测与逐帧归因](../../docs/MAP_CORPUS.md)

## 复现

从仓库根目录使用 PowerShell 7、Python 3.11 以上、.NET 10 和清单末尾所列的 FFmpeg 构建。FFmpeg 或网站转码发生变化时，脚本会指出哈希不同的素材。已有原片可直接放入 `media` 并去掉 `--fetch`。在已有完整样本的机器上，可以直接从回放命令开始。

```powershell
$c = 'samples/genshin/map-corpus-v1'
python scripts/Prepare-MapCorpus.py --media "$c/media" --output $c --fetch
dotnet run -c Release --project tests/GuideMate.Vision.Specs -- --prepare-map-corpus-atlas tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json "$c/profile"
```

准备工具只下载并散列校验指定版本的 BetterGI 地图包。当前机器在 `profile` 中保留了用于新旧版对照的同一份 284 图缓存。不同地图包的评估应另建清单版本。两路并发计时会受同机负载影响，按顺序运行各项回放。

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

在 `single` 后单独加 `--without-spatial` 或 `--without-rim`，可对照空间候选和圆弧入口。连续回放末尾加 `--without-history`，可测量清除短时地形窗口的效果。默认 CI 使用合成样本。增加攻略时按整集划分参考与留出集，保留负例；缺少位置或楼层证据的样本保留空标签。增删评分样本时另建版本，使历次报告可以按原清单复算。

实机验收使用独立资料、同一游戏路线、窗口模式、分辨率与对应攻略。记录采集方式、从截图到浮层更新的耗时、每分钟非预期隐藏次数和最长中断。个人录像保留必要 HUD，隐去 UID、账号和聊天信息。
