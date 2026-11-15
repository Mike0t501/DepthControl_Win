# 验证记录（2026-11-15，Windows 1.0.1）

## 已完成

环境：Windows 10 x64，.NET SDK 10.0.404；发布运行时10.0.15。

| 项目 | 证据与结果 |
| --- | --- |
| Release构建 | `tools/Build.ps1 -Publish`；0错误、0警告 |
| 自动测试 | 87/87通过，0跳过；`artifacts/test-results/all-tests.trx` |
| 应用级流程 | 真实WPF事件处理/绑定 + Core + 模拟CAN，11项检查通过；`artifacts/ui-smoke/result.json` |
| 发布EXE | 直接运行自包含 `DepthControl.exe`，同一11项流程通过；`artifacts/packaged-ui-smoke/result.json` |
| 布局 | 4页WPF视觉树渲染，图像位于 `artifacts/previews/`；连接和标定状态另有模拟图像 |
| 只读板卡 | GCAN双通道识别成功；DLL来源/ABI/哈希见 `GCAN_SDK.md` |
| 只听通道 | CAN1、500 kbit/s，3秒0帧，正常打开/断开；`artifacts/hardware-listen.json` |
| 实机通信与EDS | CAN1、500 kbit/s、Node12，身份817/1/256、Serial567；104个已定义数字对象扫描，95位宽一致、6位宽不符、3静默 |
| 实机控制 | 30 RPM空载，修复后六项控制用例全通过；`artifacts/hardware/live-exercise-fixed-node12` |
| 发布包实机控制 | 发布MotorBench.exe同样六项全通过；`artifacts/hardware/published-exercise-node12` |
| 最终状态 | `published-final-status-node12/status.json`；目标速度0、位置范围1脉冲，原模式/速度/加速度读回恢复 |

11项应用级检查包括：8路在线且连接不动、编辑/开启总开关不动、本路下发及重复目标、8路批量下发、停止后旧批次不续发、快速释放点动、空格点动移焦停止、其他控件松开空格的窗口兜底、标定点变化使拟合作废及重算保存、结束标定并断开、更新映射/备注/启用后保存标定保留最新行身份。

自动测试还覆盖：安卓JSON互迁、Float精度边界、反向限位、Int32边界、配置损坏保护、SDO匹配/Abort、驱动ABI、20ms节拍、冷启动初始化、可抢占停止、15秒定位超时、反馈中断及重连不重放。测试与模拟不能代替机构测量。

## 本轮审计补修证据

- 移焦停止：修复前 `artifacts/audit-ui-baseline/result.json` 在“keyboard focus loss stops jog”超时；修复后实际WPF路由事件流程通过。
- 行身份保护：修复前 `artifacts/audit-ui-identity-baseline/result.json` 在保存标定保留最新行身份断言失败；修复后通过。
- 节点重启：修复前 `artifacts/audit-bootup-baseline/bootup-baseline-confirmed.trx` 3项失败；修复后 `artifacts/audit-bootup-fixed/bootup-fixed.trx` 3项通过，并纳入77项全套测试。覆盖Boot-up关闭总开关/取消旧队列、后续手动定向NMT与初始化、离线恢复不复用旧缓存。
- 真机首次发现旧StopAll仅QuickStop/Shutdown未停车。1.0.1改为Halt、零速和模式读回确认后再清Halt，速度/位置运动中的全部停止及重新开启不续跑均复测通过。新增4项确认失败不清Halt的回归，以及6项反映实测固件行为的模拟器用例。
- 默认定位改为Bit4Edge；旧配置保留原选择。完整回放的两种初态下旧安卓序列均未位移，Bit4沿均到位。完整失败/修复证据见 [真机与EDS报告](YZ_NODE12_HARDWARE_FINDINGS.md)。

## 实际限制

表内0帧是早期未接电机时的历史记录。用户随后接入无执行机构的伺服并授权运行，已完成真实NMT、SDO、定位、双向点动与停车测试。结论限定本台电机、30 RPM空载；合成“深度”只验证软件路径，不代表真实毫米。

Windows Computer Use捕获接口多次返回 `window capture timed out` / `FrameArrived timed out`；改以真实WPF渲染和应用级事件流程验证。没有声称完成鼠标逐项点击或实际触摸屏操作验收。

原安卓Kotlin/Gradle与原EDS未修改，仅补充现场记录第8节，因此没有运行Gradle构建或Android测试。电脑端不依赖Android、ArcGIS或串口桥库。

本次空载伺服控制验证与EDS排查已完成。实际执行机构的机械方向/行程、播深精度、带载或2000 RPM停车效果、反馈/USB中断的设备侧结果及多路长期运行尚未验收，按 `HARDWARE_ACCEPTANCE.md` 单独记录；不以本次空载结果替代。
