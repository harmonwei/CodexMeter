# CodexMeter

[English](README.md) · [简体中文](README.zh-CN.md)

从 [v1.1.0 Release](https://github.com/harmonwei/CodexMeter/releases/tag/v1.1.0) 下载 [CodexMeter.exe](https://github.com/harmonwei/CodexMeter/releases/download/v1.1.0/CodexMeter.exe)，双击运行。

## 截图

| 近 24 小时浮窗 | 近 30 天详情 |
| --- | --- |
| ![近 24 小时浮窗](docs/images/compact.png) | ![近 30 天详情和 Token 构成](docs/images/details.png) |


在 Windows x64 上查看 Codex Desktop 的本机用量。运行 `artifacts\win-x64\CodexMeter.exe`，无需安装 .NET、打开编辑器或填写凭据。

## 操作

- 点击顶部时间选择器切换近 24 小时、当天、近 7 天、近 14 天、近 30 天。默认近 24 小时，重启后恢复上次选择。托盘提示、浮窗和详情共用同一范围。
- 单击浮窗展开或收起详情。悬停柱子查看分时次数，悬停 Token 数查看完整数值。拖动浮窗上半部移到任意屏幕。
- 勾选“将自动审查计入浮窗汇总”可同步更新调用数、Token、趋势图、峰值和输入缓存占比。三行来源明细始终可见。
- 右击浮窗或托盘图标可刷新、置顶、开关登录自启、重置位置或退出。默认置顶，自启默认关闭。自启只写当前用户的 Run 项，移动程序前请先取消。
- Esc 先收起详情，再隐藏浮窗。Alt+F4 隐藏到托盘。单击托盘图标切换显隐，再次启动程序会唤回已有窗口。隐藏期间继续统计。
- 自动记忆显示器、位置、置顶和审查开关。屏幕断开后回到主屏，必要时选择“重置位置”。

## 统计口径

按事件时间统计，包含起点、不含终点，画面显示本地时间。“当天”从本地零点统计到现在，跨午夜自动重置。“近 24 小时”从当前时刻往前滚动，两者每根柱子代表一小时，当天最后一根只计到当前时刻。“近 7/14/30 天”分别往前滚动 168/336/720 小时，每根柱子代表 24 小时，可悬停查看起止时间。

日志追加后刷新，约每秒检查过期，约每 30 秒补扫。首次启动或从 1.0 升级时会重建本地用量索引。扫描包含 JSONL 和 Zstandard 压缩的 .jsonl.zst 文件，按事件时间保留最近 30 天记录。后续启动接续读取，切换范围无需重扫。

只读 `%CODEX_HOME%\sessions` 和 `archived_sessions` 中的日志。未设置 CODEX_HOME 时使用 `%USERPROFILE%\.codex`。按本机新版日志格式筛选 `originator = Codex Desktop`。数据未覆盖未同步的云端会话、其他电脑和仅写旧版累计快照的会话。

- 一次调用指一条有独立用量的模型响应。按 `response_id` 跨日志去重，累计 `token_usage_record.payload.usage`。自动审查还会读取带 guardian 标识的 `raw_response_completed` 补齐漏项，优先采用原始记录。
- 默认合计主对话和子代理，单列自动审查。用户发一条消息可能引起多次调用。不统计没有用量记录的失败重试。总量不代表套餐扣费。
- 缓存输入已计入输入，推理输出已计入输出。缓存占比为缓存输入除以全部输入。程序不重复累加 `token_count` 和上下文压缩快照。
- 本地缓存位置为 `%LOCALAPPDATA%\CodexMeter`。settings.json 保存设置，usage.sqlite 保存日志文件路径、读取进度、响应 ID、时间、来源和用量。不会保存对话正文或读取 auth.json。运行时无需网络。
- 遇到未写完的行会等待下次追加。目标用量或元数据记录损坏时会提示统计不完整。需要重建索引时，从托盘退出，把 usage.sqlite 及同名 -wal、-shm 文件一起移到备份目录再启动。

## 开发

Windows，.NET 10 SDK，WPF 和 Windows 自带 SQLite。执行 `.\build.ps1` 构建、运行回归测试并发布独立 x64 单文件。脚本优先使用项目中的 `.dotnet\dotnet.exe`，也可以使用系统 SDK。重新发布前先从托盘退出正在运行的发布版。首次构建需要 NuGet 网络访问。

- `App` 包含窗口、托盘、目录监听和设置。
- `Core` 负责用量解析、SQLite 索引和聚合。
- `Tests` 使用临时合成日志验证五档范围、午夜边界、历史回填、压缩和归档去重、审查开关、截断、半行与重启。
