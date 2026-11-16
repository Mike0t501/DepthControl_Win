# CAN 文件记录与统计日志验证记录

整理日期：2026-11-16。以下测试和应用验收证据实际生成于 **2026-11-15，Asia/Shanghai（UTC+08:00）**；没有把整理日期作为执行日期。

验证对象为 `codex/logRecord` 上的 Windows 播深控制软件。证据路径均相对工程根目录，`artifacts/` 为本地生成目录。

## 构建、测试与应用验收

| 项目 | 实际结果 | 证据 |
| --- | --- | --- |
| Release 构建 | 成功，0 警告、0 错误 | 本轮 `DepthControl.sln` Release 构建输出 |
| 单元及集成测试 | 154 项执行并全部通过，0 失败、0 未执行 | [logRecord-tests.trx](../artifacts/logRecord-test-results/logRecord-tests.trx)，执行时间 23:10:10–23:10:52 |
| 源码构建 WPF 应用 | `passed=true`，15 项检查通过 | [源码应用 result.json](../artifacts/logRecord-acceptance/result.json)，文件生成于 23:11:29 |
| win-x64 自包含发布 WPF 应用 | `passed=true`，15 项检查通过 | [发布应用 result.json](../artifacts/logRecord-packaged-acceptance/result.json)，文件生成于 23:13:41 |

应用验收调用真实 WPF 事件处理、控件绑定和模拟 CAN 后端，覆盖原有伺服控制/标定/停止回归，以及以下新增行为：

- 连接前开启记录、断线等待、重连继续同一 CSV、超过 2000 条后继续逐帧写入、停止时排空并核对文件帧数。
- 逐条/统计模式切换、完整 CAN ID 筛选、远程帧单独分行、表格排序、清空显示和重置统计独立于文件记录。
- 1100×740 最小窗口下的记录状态栏和统计页面。
- 记录失败后持续显示醒目错误、保留原文件、已连接时重新开始记录，以及正常退出时保存停止和断开阶段报文。

单测进一步覆盖收发顺序、未知/扩展/远程帧、数据复制、发送失败、并发计数、时间间隔和滑动频率、文件完整性、写盘异常及队列溢出。

## 发布应用 CSV 实际核对

以下结果通过读取发布应用生成的 CSV 重新统计，帧数仅计 `Rx` 和 `Tx`，不把会话/连接事件计为报文。

| 文件 | RX | TX | 总帧数 | 成功连接次数 | 含事件的总行数 |
| --- | ---: | ---: | ---: | ---: | ---: |
| [主会话 can-session-c51955eba7bc49c7a390d1839a2c26c7.csv](../artifacts/logRecord-packaged-acceptance/can-session-c51955eba7bc49c7a390d1839a2c26c7.csv) | 8,773 | 2,876 | **11,649** | **2** | 11,655 |
| [退出会话 can-exit-f34a07233e5c40cc9e2e397204413b59.csv](../artifacts/logRecord-packaged-acceptance/can-exit-f34a07233e5c40cc9e2e397204413b59.csv) | 732 | 66 | **798** | 1 | 802 |

两个文件均具有 UTF-8 BOM，`sequence` 从 1 到末行连续无缺号；以 `SessionStart` 开始，最后两条事件均为 **`Disconnected` → `SessionEnd`**。末条说明为“手动停止记录，队列已排空”，表明正常收尾使用了记录器的停止和排空流程。

主会话覆盖 23:13:16.028–23:13:40.753；两次连接的 `connection_sequence` 分别为 1、2，证明重连继续同一记录会话。退出会话覆盖 23:13:41.113–23:13:43.249，软件正常退出后文件已正式完成，尾部保留断开事件。上述时间由 CSV 中的 UTC `host_time` 换算为 UTC+08:00；后端字段为 `Simulation`。

## 界面证据

截图取自自包含发布应用的真实 WPF 视觉树渲染：

| 场景 | 截图 |
| --- | --- |
| 原始逐条报文与正在记录状态 | [log-raw-recording.png](../artifacts/logRecord-packaged-acceptance/log-raw-recording.png) |
| CAN ID 统计与正在记录状态 | [log-statistics-recording.png](../artifacts/logRecord-packaged-acceptance/log-statistics-recording.png) |
| 窗口设为 1100×740 的最小布局 | [log-statistics-minimum.png](../artifacts/logRecord-packaged-acceptance/log-statistics-minimum.png) |
| 记录失败提示 | [recording-error.png](../artifacts/logRecord-packaged-acceptance/recording-error.png) |
| 连接前开启、等待连接 | [recording-waiting.png](../artifacts/logRecord-packaged-acceptance/recording-waiting.png) |
| 正常停止后完成保存 | [recording-completed.png](../artifacts/logRecord-packaged-acceptance/recording-completed.png) |

最小布局截图为窗口内容区域渲染，PNG 尺寸为 1086×703；验收代码设置的完整窗口尺寸为 1100×740。截图不等同于实机触摸操作验收。

## 验证边界

**本轮全新日志功能仅执行模拟 CAN、自动测试及 WPF 应用验收，没有执行真实 CAN 硬件、真实伺服运动或执行机构验收。** 验收结果中的点动、定位、参数写入和停止均发生在模拟后端，不能视作新增日志功能的真机验证。

本轮没有核验实际 GCAN 的硬件时间戳单位、物理到达时间精度、真实总线长期满负荷丢帧率、断电时磁盘尾部保存情况或带载运动安全。CSV 记录的是 SDK 可见报文；实际实验前仍需检查顶部记录状态和真实设备链路。使用方法与字段定义见 [CAN_RECORDING.md](CAN_RECORDING.md)。
